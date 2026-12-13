# identity-edge/stream-gateway

Go SSE gateway that fans out prices and order events.

Scope, strategy, work packages and the gate are in [AGENTS.md](AGENTS.md). Project-wide rules: [constitution](../../docs/CONSTITUTION.md).

## The endpoint (E5.1)
`GET /stream?ticket=<ticket>[&symbols=BTCUSDT,ETHUSDT]`, contract: [stream.yaml](../../contracts/openapi/stream.yaml). The browser gets a one-time ticket from `POST /api/auth/stream-ticket` and opens `new EventSource(url)`; the access token never appears in a URL.

The checks run in this order, and each refuses with the contract's problem body before the next one happens:

1. **Origin.** The `Origin` header must be exactly `STREAM_ALLOWED_ORIGIN` (the dashboard's origin). Missing, `null`, another case, a trailing slash or a look-alike is a 403 `forbidden-origin`. This is before the ticket is touched, so a refused request cannot use up a ticket. The allowed origin is echoed in `Access-Control-Allow-Origin` (never `*`), and a preflight is answered for it only.
2. **Parameters.** Exactly one `ticket` matching `^tk_[A-Za-z0-9]{32}$` as a whole string (else 401 `ticket-invalid`); `symbols` at most once, each `^[A-Z0-9]{2,20}$`, no empty entries (else 400). Other parameters (`access_token`, `token`, ...) and the `Authorization` header are ignored: only a ticket authenticates.
3. **The ticket.** `GETDEL stream-ticket:<ticket>` in Valkey ([key contract](../../contracts/redis/README.md)): once, atomically. Missing (unknown, expired, used) is 401 `ticket-invalid`; a value that is not a lowercase GUID is refused the same way; a store that cannot answer is a 500 and **no stream** (fail closed). The value is the user id of the connection; nothing a client sends can replace it.
4. **The stream.** `200 text/event-stream`, a `: connected` comment first, `event: heartbeat` every 20 s, and after one hour `event: stream-error` with `session-expired` and the connection closes.

Other things to know:
- **A browser sends `Origin` on a cross-origin `EventSource` only.** If the dashboard were served from the gateway's own origin the browser would send none, and every connection would be a 403: serve the dashboard from another origin, or let the proxy in front set `Origin`.
- Every write has a 5 s deadline, and an idle keep-alive connection is closed after 60 s. When the server shuts down, open streams get a `stream-error` event and end.
- `symbols=` with an empty value means "no symbols".
- If Valkey needs a password set `VALKEY_PASSWORD` (optional, never logged).

The ticket, the key and the query string are never logged: a log line names the outcome (`forbidden-origin`, `ticket-invalid`, `store-error`) and a request id.

## Limits (E5.2)
At most 20 distinct symbols per connection (duplicates count once): more is a 400 `too-many-symbols` **before** the ticket is taken, so the user keeps it. At most 3 open connections per user (the user of the ticket): the 4th is a 429 `too-many-connections` with `Retry-After: 5`; a refused request never holds a slot and a slot comes back when the stream ends for any reason. The count is per process: with several gateway instances each one counts for itself.

## Prices (E5.3)
`internal/feed` reads the `ticks` topic with **no consumer group** (every instance needs every tick) and starts at the end of the topic, so history is never replayed to browsers. Each record is decoded strictly as Tick v1 (`internal/feed/decode.go`: a float, a quoted number, an unknown field or a bad price is skipped and counted, never fatal); the price stays the 8-decimal string. `/healthz` is the process (always 200: a Kafka outage is not cured by a restart), `/readyz` is the prices and the order events: 503 when either consumer has had no sign of life from the broker for two minutes, with the feed's counters (ticks, skipped records, records too old, the time of the last tick) as JSON, and the order channel's under `orders` (see Order events). A record larger than 16 KB or older than 30 s when read (a backlog after an outage) is dropped.

`internal/hub` routes by symbol and **conflates (E5.4)**. Each connection has its own slots, at most one pending tick per symbol it follows (the newest). `Publish` never blocks and never writes to a socket: it overwrites the slot of the tick's symbol under that client's own small lock, and counts the tick it replaced as conflated (`DroppedTicks`). The SSE handler is the one writer: on its own ticker (`sse.PriceFlushInterval`, 250 ms, from the injected clock, made only for a connection that has symbols) it takes the slots and writes one `event: price` per symbol (`{"symbol","price","tsUs","seq"}`, in symbol order). So a symbol sends at most 4 events a second per connection, a tick that arrives after a flush waits for the next one, and a quiet symbol sends nothing. For one symbol a connection does not receive a tick it has already seen or a pending newer one (a `seq` less than 1,000 behind its newest of the same dataset: a redelivery); a tick from another dataset or far behind means the replay started again and is accepted, so a long-lived connection is never silenced by a restart. A connection without `symbols` gets heartbeats only. Cost of one `Publish` to 1,000 subscribers of one symbol: about 65 microseconds (`go test -bench . ./internal/hub/`).

## Slow consumers (E5.4, was E5.5)
| Rule | Value |
|---|---|
| Buffer per connection | bounded by construction: one slot per subscribed symbol (at most 20), however many ticks are published |
| Write deadline | 5 s on every write (`sse.DefaultWriteTimeout`; the `WriteTimeout` option is for tests), set again before each write |
| A client that stops reading | its socket fills, a write misses the deadline, only that connection ends: its hub entry and its connection slot (E5.2) are released, `SlowDisconnects` goes up (for a connection with or without prices) and the log says `outcome=slow-consumer` (never the ticket or the user). **No `stream-error` event is sent** for a write that timed out (the peer is not reading). The contract's `slow-consumer` code is sent for the other way a connection falls behind: its order-event buffer filling up (see Order events below) |
| A client that reads just enough | not dropped: the deadline is per write, so a peer that takes a few bytes every few seconds keeps its connection (and its slots, bounded) |
| Cadence | one flush per 250 ms tick; after a delayed write the next tick can come right behind, so a second can briefly hold 5 events of a symbol, but never more than 4 a second on average |
| Everybody else | unaffected: `Publish` never waits for a client, and the writers are independent |

## Order events (E5.6)
Each user's order events (`OrderOpened`, `OrderFilled`, `OrderCancelled`, `OrderRejected`, published by the ledger's outbox relay to `order-events`, key = account id = user id) are sent to **that user's open connections and to nobody else**, as `event: order` with `id: <sequence>`:

```
event: order
id: 52212
data: {"sequence":52212,"type":"OrderFilled","payload":{...exactly the producer's payload...}}
```
`data` is the contract's `OrderStreamEvent` (`sequence` = `payload.sequence`). A connection needs no symbols to get them.

- **Consumer (`internal/orders`).** franz-go, **no consumer group** (every instance must reach its own connections) and **starts at the end** of the topic: history is the REST API's job. Records over 64 KiB are skipped. A record is decoded only as far as needed: `eventId`, `type` (one of the four), the payload's `accountId` (a lowercase UUID) and `sequence` (digits, at least 1); the payload stays raw JSON and is sent byte for byte (a payload with a line break between tokens, such as a pretty-printed one, is compacted first, because a line break would end the SSE `data:` line; nothing else about it changes).
- **Routing by `payload.accountId`, and the Kafka key must be the same.** A record that is not JSON, has an unknown type, a bad account id or sequence, or whose key differs from `accountId` is **skipped, counted and never routed by either value**. Skips are logged at most once a minute, with the count and the reasons (`malformed`, `unknown-type`, `bad-account`, `bad-sequence`, `key-mismatch`, `too-big`) and never a payload, a key or an id.
- **The router** (`orders.Router`) maps a user id to that user's connections. `Route` only puts the event into each owner connection's own FIFO under that connection's small lock and wakes its loop: it never writes to a socket and never waits for a connection, so a stalled connection cannot hold up the consumer or another user. A connection registers **before** its first byte is written and deregisters in the `defer` that ends it, so nothing published after the client sees the stream open is missed.
- **Never conflated, never silently dropped.** The FIFO holds `ORDER_EVENTS_BUFFER` events (default 256). When it is full the connection is **ended** with `event: stream-error` `{"code":"slow-consumer","message":"Order events backed up. ..."}` (the contract's name and code; the queued events are not written first), counted as a slow disconnect and as an order overflow; the client reconnects with a new ticket and reloads its orders over REST (E11.5). No event is dropped while the connection stays open.
- **De-duplication.** Per connection, an event whose `sequence` is not above the last one taken in is not sent again (the relay can publish a row twice). Events of one account are in one partition and in order, so this is exact **as long as the ledger takes each outbox row's id while it holds that account's row lock** (E6.5 does: the lock comes first, then `nextval`), so an account's ids commit in id order. A ledger writer that took the id outside the lock could commit 11 before 10, and 10 would then be dropped here as a repeat; the money path's invariants say so ([critical.md](../../docs/agent/critical.md)).
- **Writing.** In the connection's own loop, one event per turn so that heartbeats and prices are not starved, with the same 5 s write deadline.
- **Guarantees.** To an open connection: every event of its user published after the connection opened and after the consumer caught up, in order, at most once, unless the connection is ended by overflow. **Not** across reconnects (`Last-Event-ID` resume is E16.2) and not for events published while the gateway was down (the REST re-fetch after a reconnect covers them).
- **Health and counters.** `/readyz` has an `orders` object: `healthy` (false after two minutes without a sign of life from the broker; while fetches of `order-events` fail, for example a missing topic or an ACL, a good ping does not count), `events` (accepted records), `skipped`, `lastEventAt`, `connections` (registered now), `routed` (events put into a connection's buffer), `deduplicated`, `overflows`. Counts and times only.

## Metrics (E13.2a)
`GET /metrics` (Prometheus text format, its own registry) is served on a **separate, internal** listener, `METRICS_LISTEN_ADDR` (default `127.0.0.1:9103`). It starts and stops with the stream listener. The browser-facing listener (`STREAM_ADDR`) does **not** serve `/metrics`: it is 404 there, so a browser can never read the counters. `/healthz` and `/readyz` are unchanged.

| Name | Type | Labels | Meaning |
|---|---|---|---|
| `streamgw_connections` | gauge | – | SSE connections open now |
| `streamgw_connections_opened_total` | counter | – | connections accepted (after the ticket check) |
| `streamgw_connections_rejected_total` | counter | `reason`: `origin`, `ticket`, `limit`, `symbols`, `validation`, `store`, `internal` | connections refused before streaming |
| `streamgw_events_sent_total` | counter | `event`: `price`, `order` | events written to a client |
| `streamgw_slow_consumer_disconnects_total` | counter | `channel`: `price`, `order` | connections ended because the client fell behind (a write missed its deadline, or an order buffer filled up) |
| `streamgw_order_events_consumed_total` | counter | – | order records accepted (read from the order consumer at scrape) |
| `streamgw_order_events_skipped_total` | counter | – | order records skipped as bad (read at scrape) |
| `streamgw_order_events_deduplicated_total` | counter | – | redelivered order events not sent again (read from the router at scrape) |
| `streamgw_ticks_consumed_total` | counter | – | ticks read from the feed (read at scrape) |

- **Labels are fixed sets only.** No user id, ticket, symbol or payload value is ever a label or a log field (cardinality and privacy).
- `reason` says why the request was refused: `origin` (a wrong or missing `Origin`), `ticket` (malformed, unknown, used or expired), `limit` (the 4th connection of a user), `symbols` (more than 20), `validation` (other bad parameters), `store` (the ticket store could not answer), `internal` (the writer cannot flush).
- A write that misses its deadline is counted on the channel of the write that failed; a heartbeat counts on `price`, where the hub's own slow count is.

## Settings (environment)
| Name | Meaning |
|---|---|
| `STREAM_ALLOWED_ORIGIN` | the dashboard's origin, such as `http://localhost:8088` (required; no path, query or wildcard) |
| `VALKEY_ADDR` | `host:port` of the store that holds the tickets (required) |
| `KAFKA_BROKERS` | seed brokers of the `ticks` topic, comma-separated (required) |
| `STREAM_ADDR` | where to listen, default `:8090` |
| `KAFKA_TOPIC_ORDER_EVENTS` | the order events topic, default `order-events` (optional) |
| `ORDER_EVENTS_BUFFER` | pending order events one connection may hold before it is ended, 1 to 10000, default `256` (optional) |
| `METRICS_LISTEN_ADDR` | where the internal `/metrics` listens, `host:port`, default `127.0.0.1:9103` (optional; never the browser-facing address) |

A bad or missing value stops the start; the message names the variable and never its value.

## Commands
`make test` (`go test -race ./...`), `make test-integration` (against a real Valkey: `VALKEY_ADDR`, and a real Kafka: `KAFKA_BROKERS`, or throwaway containers started with the Docker CLI; `go test -race -tags integration ./internal/orders/...` runs the order channel's test alone), `make lint`, `make image` (`docker build -t pp/stream-gateway:dev .`; the image runs as an unprivileged user and its `HEALTHCHECK` is `stream-gateway healthcheck`, which asks the process's own `/healthz`).
