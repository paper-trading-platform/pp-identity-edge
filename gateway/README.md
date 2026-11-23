# identity-edge/gateway

.NET (YARP) API gateway.

Scope, strategy, work packages and the gate are in [AGENTS.md](AGENTS.md). Project-wide rules: [constitution](../../docs/CONSTITUTION.md).

## Routes and health (E12.1)
**The gateway is open until E12.2 (token and permission checks) is merged: do not expose it before that.**

- An **allow-list**, one route per contract path and method, never a catch-all on a prefix: `/api/auth/*` (register, login, refresh, logout, me, stream-ticket) to auth; `/api/market/*` to market-data-api; `/api/ledger/*` (account, orders, orders/{id}, orders/{id}/cancel, positions, pnl/realized, history) to the ledger; `/api/admin/replay/*` (status, start, pause, resume, stop, speed) to the ingestion control API. The prefix is removed (the backends serve root-relative paths). Anything else, including the ledger's `/internal/**`, a backend's `/healthz` or `/metrics`, `/.well-known/jwks.json` and `/stream`, is a 404 that no backend sees. A test compares the route table with the four contract files in both directions.
- A path with a dot segment, an encoded slash or a backslash is a 400 (`RequestPathGuard`).
- Backend addresses: `ReverseProxy:Clusters:<auth|market-data|ledger|ingestion>:Destinations:d1:Address`, defaults are the compose service names; any can be set by an environment variable, for example `ReverseProxy__Clusters__auth__Destinations__d1__Address`.
- `GET /healthz`: the gateway is alive. `GET /health`: every backend asked at once with a 2 s timeout (`/healthz`, or `/status` for the ingestion cluster); `{"status":"ok"|"degraded","backends":{"auth":"up",...}}`, 200 or 503, never an address or an error text.
- A backend that is down or too slow gives a plain 502 or 504 problem (`urn:pptrade:problem:bad-gateway`).
- `make test` and `make lint` (`dotnet test`, `dotnet format --verify-no-changes`).

## CORS and request id (E12.3)
- `Cors:DashboardOrigin` (environment variable `Cors__DashboardOrigin`): the one origin allowed to call the gateway from a browser, compared as a whole string with credentials allowed (the refresh cookie). Anything else, `null` and an unset value get no CORS headers. A bad value (a wildcard, a path, a list, another scheme) stops the start. A preflight is answered by the gateway (204) and never forwarded.
- `X-Request-Id`: a good caller value (8 to 64 of `A-Za-z0-9._-`) is kept, anything else is replaced by a new random id. It goes to the backend, comes back on every answer (errors and preflights too) and is in the log scope.
- Middleware order: request id, exception handler, CORS, path guard, then the proxy.
