# identity-edge/gateway

.NET (YARP) API gateway.

Scope, strategy, work packages and the gate are in [AGENTS.md](AGENTS.md). Project-wide rules: [constitution](../../docs/CONSTITUTION.md).

## Routes and health (E12.1)
- An **allow-list**, one route per contract path and method, never a catch-all on a prefix: `/api/auth/*` (register, login, refresh, logout, me, stream-ticket) to auth; `/api/market/*` to market-data-api; `/api/ledger/*` (account, orders, orders/{id}, orders/{id}/cancel, positions, pnl/realized, history) to the ledger; `/api/admin/replay/*` (status, start, pause, resume, stop, speed) to the ingestion control API. The prefix is removed (the backends serve root-relative paths); the admin user and instrument routes remove only `/api`, because auth and market-data-api serve them under `/admin/…` (E17.3). Anything else, including the ledger's `/internal/**`, a backend's `/healthz` or `/metrics`, `/.well-known/jwks.json` and `/stream`, is a 404 that no backend sees. A test compares the route table with the contract files (the four above, plus the two admin ones of E17.3) in both directions.
- A path with a dot segment, an encoded slash or a backslash is a 400 (`RequestPathGuard`).
- Backend addresses: `ReverseProxy:Clusters:<auth|market-data|ledger|ingestion>:Destinations:d1:Address`, defaults are the compose service names; any can be set by an environment variable, for example `ReverseProxy__Clusters__auth__Destinations__d1__Address`.
- `GET /healthz`: the gateway is alive. `GET /health`: every backend asked at once with a 2 s timeout on `/healthz`, without a token; `{"status":"ok"|"degraded","backends":{"auth":"up",...}}`, 200 or 503, never an address or an error text. A cluster's `Metadata:HealthAddress` names another address for this check only (missing or blank: the proxied address); ingestion has one, `http://ingestion:9101`, because every route of its control API needs a token (E2.7, E12.6). So ingestion is `up` when it answers there and reaches Kafka.
- A backend that is down or too slow gives a plain 502 or 504 problem (`urn:pptrade:problem:bad-gateway`).
- `make test` and `make lint` (`dotnet test`, `dotnet format --verify-no-changes`).

## CORS and request id (E12.3)
- `Cors:DashboardOrigin` (environment variable `Cors__DashboardOrigin`): the one origin allowed to call the gateway from a browser, compared as a whole string with credentials allowed (the refresh cookie). Anything else, `null` and an unset value get no CORS headers. A bad value (a wildcard, a path, a list, another scheme) stops the start. A preflight is answered by the gateway (204) and never forwarded.
- `X-Request-Id`: a good caller value (8 to 64 of `A-Za-z0-9._-`) is kept, anything else is replaced by a new random id. It goes to the backend, comes back on every answer (errors and preflights too) and is in the log scope.
- Middleware order: request id, exception handler, CORS, path guard, then the proxy.

## Token and permission checks (E12.2)
- Every YARP route names its policy in `AuthorizationPolicy`: `anonymous` (register, login, refresh, logout, instrument and price reads), `authenticated` (`/me`, `/stream-ticket`, watchlists, ledger reads), `perm:orders:write` (`POST /orders`, `POST /orders/{id}/cancel`), `perm:replay:control` (all of `/api/admin/replay`), `perm:users:manage` or `perm:instruments:manage` (the admin routes below, E17.3). A test compares each route with the `security` of its contract operation. **A route with no policy is refused** (the fallback policy denies), and a path no route matches is a plain 404.
- A token is accepted only if it is RS256, signed by a key auth published, issuer `pptrade-auth`, audience `pptrade`, unexpired (30 s skew) and with a GUID `sub`. Permissions come from `perms` (only an array of strings counts); `roles` is never read (ADR-016). Every refusal is the same 401 (`WWW-Authenticate: Bearer`) or 403 with a fixed body. The `Authorization` header goes on unchanged: the owning service checks again.
- Keys: `Auth:JwksUrl` (default `http://auth:8080/.well-known/jwks.json`) is the only place keys come from, matched by `kid`. They are cached `Auth:JwksCacheSeconds` (default 300) and an unknown `kid` makes the gateway look again, at most once per `Auth:JwksMinRefreshSeconds` (default 30). If auth cannot be reached the old keys serve for one more cache lifetime (5 minutes by default) at most, then every token is refused. The fetch has its own timeout (`Auth:JwksFetchTimeoutSeconds`, default 5, over headers and body), does not follow redirects, is not cancelled when a client leaves, and requests that arrive while it runs wait for it. A public route never waits for it. The gateway never passes on `X-User-*`, `X-Auth-*`, `X-Internal-Token` or `Forwarded` from a client, and writes `X-Forwarded-*` itself. **Rotation:** publish the new key in auth (E1.4 keeps the old one as the previous key for 15 minutes); the gateway picks it up on the first token with the new `kid`, or within 5 minutes.
- Order of middleware: request id, exception handler, CORS, path guard, authentication, authorization, proxy.
- Known limits: a fixed-window rate limit is not at the gateway (auth limits itself; the gateway must be told `AUTH_TRUSTED_PROXIES`' counterpart: auth must list the gateway there so its limits see real client addresses); user ownership is checked by the services, not here.

## Admin routes for users and instruments (E17.3)
- Six exact routes, one per operation of `admin-users.yaml` and `admin-instruments.yaml`; nothing else under `/api/admin/` opens (only `/api/admin/replay/*` besides these), and there is no catch-all:
  | Gateway path | Method | Backend | Backend sees | Permission |
  |---|---|---|---|---|
  | `/api/admin/users` | GET | auth | `/admin/users` | `users:manage` |
  | `/api/admin/users/{userId}` | GET | auth | `/admin/users/{userId}` | `users:manage` |
  | `/api/admin/users/{userId}/ban` | POST | auth | `/admin/users/{userId}/ban` | `users:manage` |
  | `/api/admin/users/{userId}/unban` | POST | auth | `/admin/users/{userId}/unban` | `users:manage` |
  | `/api/admin/instruments/{symbol}/disable` | POST | market-data-api | `/admin/instruments/{symbol}/disable` | `instruments:manage` |
  | `/api/admin/instruments/{symbol}/enable` | POST | market-data-api | `/admin/instruments/{symbol}/enable` | `instruments:manage` |
- Only `/api` is removed from the path (unlike the other routes, which lose their whole API prefix): auth and market-data-api serve `/admin/...` themselves. The query string passes through unchanged. The gateway does not check that `userId` is a UUID or that `symbol` is well formed: the backend answers 400.
- The policies are `perm:users:manage` and `perm:instruments:manage`; a token with one does not open the other's routes, and neither does `perm:replay:control`. No role name is read (ADR-016). A trailing slash is the same route and the same check.
- The instrument routes are configured before market-data-api serves them (E17.4): until then it answers 404 and the gateway passes that on. No rate limit is added here (auth's own limits apply to login); CORS is the same dashboard-only policy as for every route.
- Tests: `AdminRoutesTests` (every operation from the contracts: 401, 403 for a trader, for `replay:control` only, for the other admin permission, for role names only, for `perms` as a string; the right permission reaches exactly one backend with the path and query above; unknown paths and methods are refused even for a token with every permission), plus the contract-driven `RoutingTests` and `SecurityTests`, which now read both contracts.

## Container image (E12.4)
- `docker build -t pp/gateway:dev .` in this folder (context `identity-edge/gateway/`): the aspnet image, user 1654, port 8080, `HEALTHCHECK` through `Gateway.Api healthcheck`, which asks the process's own `/healthz` (**not** `/health`: a backend that is down must not make the gateway unhealthy) and prints nothing. No secret, key or backend address is in the image.
- Environment (names only): `ReverseProxy__Clusters__<auth|market-data|ledger|ingestion>__Destinations__d1__Address`, `ReverseProxy__Clusters__<name>__Metadata__HealthAddress`, `Auth__JwksUrl`, `Auth__JwksCacheSeconds`, `Auth__JwksMinRefreshSeconds`, `Auth__JwksFetchTimeoutSeconds`, `Cors__DashboardOrigin`.
- Checked by running it with no backends: healthy within 30 s, `/health` answers 503 with every backend `down`, and a protected route without a token is 401.

## The client address (E12.5)
The backends are told who the client is in **one** `X-Forwarded-For` address, never a chain and never the client's own header (auth's rate limits key on it).
- **`Gateway__TrustedProxies`** (`Gateway:TrustedProxies`): comma-separated IP addresses and CIDR networks, empty by default. A bad value stops the start (exit code 2) and the message names the setting, never the value.
- **A connection that is not in the list** is the client itself, whatever its headers say. **A connection that is** (the dashboard's nginx, an ingress) may say who its client is in `X-Forwarded-For`: the list is read from the right, trusted proxies are skipped, and the first other address is the client (if all are trusted, the leftmost). A forged start of the list is never reached. A header that is empty, longer than 20 entries or has an entry that is not an IP address (a port, a name, shorthand such as `1`) is ignored as a whole and the connection's address is used. IPv4-mapped IPv6 addresses count as IPv4.
- **Deployment:** set it to the proxies in front of the gateway (in compose the `edge` network, `EDGE_SUBNET`; behind an ingress the ingress's network) and leave it empty when clients reach the gateway directly. With it set, **auth must still trust the gateway** (`AUTH_TRUSTED_PROXIES`, as in E0.19), or its rate limits see the gateway's address for everybody.
- `X-Forwarded-Proto`, `-Host` and `-Prefix` are the proxy's own; `Forwarded` and the identity headers are still removed.
