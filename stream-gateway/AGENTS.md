# identity-edge/stream-gateway/: SSE fan-out to browsers

A Go service that accepts SSE connections (after consuming a one-time stream ticket) and fans out prices from `ticks` and the owner's order events from `order-events`. Epic E5, Layer 2, plus E9.6 and E16.2 (Extended). Fan-out is where scaling really bites. The root [AGENTS.md](../../AGENTS.md), the [constitution](../../docs/CONSTITUTION.md) and the [Go conventions](../../docs/agent/conventions/go.md) apply. **Ticket consumption is in the critical area "identity and tokens"** ([critical.md](../../docs/agent/critical.md)).

## Goal
Thousands of clients get fresh prices at most 4 times a second per symbol. One slow client never hurts the others, and order events are never dropped.

## Strategy
- **Secure handshake (E5.1).** `GETDEL` the ticket atomically, check `Origin`, heartbeat every 20 s, and end the session at 1 h.
- **A hub with per-client slots (E5.3, E5.4).** One consumer feeds a hub, the hub routes by symbol, and each client has its own newest-tick slot per symbol and one writer.
- **Conflation (E5.4).** Per client, keep the newest price per symbol and flush every 250 ms (a ticker per connection). Tested with a fake clock.
- **Drop the slow, protect the rest (E5.4, E5.5 folded in).** A write deadline plus a buffer bounded by construction; a stalled client is disconnected, nobody else is affected.
- **Order events are different (E5.6).** They are never conflated or dropped, are routed to the owner's connections only, and carry a rising sequence id (later used for `Last-Event-ID` resume, E16.2).

## Planned layout
`cmd/stream-gateway`, then `internal/{sse, ticket, hub, conflate, orders, limits, metrics, platform}`.

## Work packages
| WP | Title | Needs |
|---|---|---|
| E5.1 | SSE endpoint | E1.6 |
| E5.2 | Subscription limits (20 symbols, 3 connections) | E5.1 |
| E5.3 ★ | Price hub | E5.1, E0.3 |
| E5.4 ★ | Conflation and slow-consumer rules (E5.5 folded in) | E5.3 |
| E5.6 | Order event channel | E5.1, E6.6 |
| E9.6 | Anomaly push (Extended) | E5.3, E9.3 |
| E16.2 | Resume after reconnect (Extended) | E5.6 |
| E13.2a | Prometheus metrics on an internal listener | E5.6 |

Details: [build roadmap, E5](../../docs/roadmap/build-roadmap.md#e5-stream-gateway).

## Folder rules
- Never accept a JWT in the URL. Tickets only, consumed exactly once.
- No shared lock on the hot path that a slow writer could hold.
- Every client goroutine is owned and stopped on disconnect. Leak tests use `goleak` (MIT) or an equivalent.

## Gate
`make test`: `go test -race ./...`. A stub today.

## Pitfalls
- Broadcasting under one mutex while writing to sockets: one stalled client blocks everyone.
- Conflating order events (they must never be conflated).
- `GET` then `DEL` instead of `GETDEL`: two connections can use one ticket.
- The 21st symbol or the 4th connection needs a clear error event, not a silent drop.
