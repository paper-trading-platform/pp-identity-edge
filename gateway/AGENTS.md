# identity-edge/gateway/: the API gateway

A .NET reverse proxy (YARP) in front of auth, market-data-api, ledger and the ingestion admin API. It verifies JWTs locally, enforces the admin role, limits CORS to the dashboard, and adds a request id. Epic E12, Layer 2. The root [AGENTS.md](../../AGENTS.md), the [constitution](../../docs/CONSTITUTION.md) and the [.NET conventions](../../docs/agent/conventions/dotnet.md) apply. **Token and role checks are in the critical area "identity and tokens"** ([critical.md](../../docs/agent/critical.md)).

## Goal
One front door. Nothing reaches a backend without the right checks, and nothing internal is reachable at all.

## Strategy
- **Mostly configuration (E12.1).** YARP routes and clusters, an unknown path returns 404, and one aggregated health endpoint reports every backend.
- **Verify locally (E12.2).** Fetch and cache auth's public keys (E1.4) and validate the signature, expiry, issuer and audience. Admin routes need the `admin` role. An invalid or expired token gets 401.
- **Cross-cutting middleware (E12.3).** CORS for the dashboard origin only, and an `X-Request-Id` created when missing and passed to every backend.
- **Vertical slices apply lightly:** Features/Health, Features/Routing (route config and policies). The proxy itself is YARP, not hand-written handlers.

## Work packages
| WP | Title | Needs |
|---|---|---|
| E12.1 | Routes | E0.5 |
| E12.2 | Token check and role policy | E1.4, E12.1 |
| E12.3 | CORS and request id | E12.1 |

Details: [build roadmap, E12](../../docs/roadmap/build-roadmap.md#e12-api-gateway).

## Folder rules
- Internal endpoints (the ledger's fill and open-orders snapshot for the order engine) are never routed.
- The stream gateway is reached directly by the browser with a ticket, not through YARP, unless an ADR says otherwise.
- The route table is tested: each public route maps to its backend, and each admin route rejects a trader token.

## Gate
`make test`: `dotnet test`. A stub today.

## Pitfalls
- Caching public keys forever: key rotation then breaks every request.
- CORS `AllowAnyOrigin` combined with credentials.
- Catch-all routes that accidentally expose internal paths.
