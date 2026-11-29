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
`internal/feed` reads the `ticks` topic with **no consumer group** (every instance needs every tick) and starts at the end of the topic, so history is never replayed to browsers. Each record is decoded strictly as Tick v1 (`internal/feed/decode.go`: a float, a quoted number, an unknown field or a bad price is skipped and counted, never fatal); the price stays the 8-decimal string. `/healthz` is the process (always 200: a Kafka outage is not cured by a restart), `/readyz` is the prices: 503 when the broker has given no sign of life for two minutes, with the feed's counters (ticks, skipped records, records too old, the time of the last tick) as JSON. A record larger than 16 KB or older than 30 s when read (a backlog after an outage) is dropped.

`internal/hub` routes by symbol and **conflates (E5.4)**. Each connection has its own slots, at most one pending tick per symbol it follows (the newest). `Publish` never blocks and never writes to a socket: it overwrites the slot of the tick's symbol under that client's own small lock, and counts the tick it replaced as conflated (`DroppedTicks`). The SSE handler is the one writer: on its own ticker (`sse.PriceFlushInterval`, 250 ms, from the injected clock, made only for a connection that has symbols) it takes the slots and writes one `event: price` per symbol (`{"symbol","price","tsUs","seq"}`, in symbol order). So a symbol sends at most 4 events a second per connection, a tick that arrives after a flush waits for the next one, and a quiet symbol sends nothing. For one symbol a connection does not receive a tick it has already seen or a pending newer one (a `seq` less than 1,000 behind its newest of the same dataset: a redelivery); a tick from another dataset or far behind means the replay started again and is accepted, so a long-lived connection is never silenced by a restart. A connection without `symbols` gets heartbeats only. Cost of one `Publish` to 1,000 subscribers of one symbol: about 65 microseconds (`go test -bench . ./internal/hub/`).

## Slow consumers (E5.4, was E5.5)
| Rule | Value |
|---|---|
| Buffer per connection | bounded by construction: one slot per subscribed symbol (at most 20), however many ticks are published |
| Write deadline | 5 s on every write (`sse.DefaultWriteTimeout`; the `WriteTimeout` option is for tests), set again before each write |
| A client that stops reading | its socket fills, a write misses the deadline, only that connection ends: its hub entry and its connection slot (E5.2) are released, `SlowDisconnects` goes up (for a connection with or without prices) and the log says `outcome=slow-consumer` (never the ticket or the user). **No `stream-error` event is sent** for it (the peer is not reading); the contract's `slow-consumer` code is therefore unused for now |
| A client that reads just enough | not dropped: the deadline is per write, so a peer that takes a few bytes every few seconds keeps its connection (and its slots, bounded) |
| Cadence | one flush per 250 ms tick; after a delayed write the next tick can come right behind, so a second can briefly hold 5 events of a symbol, but never more than 4 a second on average |
| Everybody else | unaffected: `Publish` never waits for a client, and the writers are independent |

## Settings (environment)
| Name | Meaning |
|---|---|
| `STREAM_ALLOWED_ORIGIN` | the dashboard's origin, such as `http://localhost:8088` (required; no path, query or wildcard) |
| `VALKEY_ADDR` | `host:port` of the store that holds the tickets (required) |
| `KAFKA_BROKERS` | seed brokers of the `ticks` topic, comma-separated (required) |
| `STREAM_ADDR` | where to listen, default `:8090` |

A bad or missing value stops the start; the message names the variable and never its value.

## Commands
`make test` (`go test -race ./...`), `make test-integration` (against a real Valkey: `VALKEY_ADDR`, or a throwaway container started with the Docker CLI), `make lint`, `make image` (`docker build -t pp/stream-gateway:dev .`; the image runs as an unprivileged user and its `HEALTHCHECK` is `stream-gateway healthcheck`, which asks the process's own `/healthz`).
