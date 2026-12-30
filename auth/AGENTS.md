# identity-edge/auth/: identity and tokens

A .NET service for users, passwords, JWT access tokens, rotating refresh tokens, roles mapped to permissions (the `perms` claim, [ADR-016](../../docs/agent/decisions/ADR-016-roles-mapped-to-permissions.md); this service holds the only role-to-permission mapping), public keys for local token verification, and one-time stream tickets. Epic E1, Layer 2, plus E10.2 (Extended). The root [AGENTS.md](../../AGENTS.md), the [constitution](../../docs/CONSTITUTION.md) and the [.NET conventions](../../docs/agent/conventions/dotnet.md) (vertical slices) apply. **The whole folder is the critical area "identity and tokens"** ([critical.md](../../docs/agent/critical.md)).

## Goal
Only the right person gets in. Stolen or reused refresh tokens are caught. No secret ever reaches a log.

## Strategy
- **Vertical slices:** Features/Accounts/Register, Features/Tokens/Login, Features/Tokens/Refresh, Features/Tokens/Logout, Features/Keys/GetPublicKeys, Features/Stream/CreateTicket, Features/Admin/Users/{ListUsers,GetUser,BanUser,UnbanUser} (E17.2). Shared rules (password policy, token issuing) live in the service's Domain folder; hashing, keys and Redis in Infrastructure.
- **Proven primitives only.** argon2id through a maintained, permissively licensed library. JWTs signed with an asymmetric key, and the public keys published (E1.4) so the gateway and other services verify locally.
- **Rotation with reuse detection (E1.5).** Refresh tokens are stored hashed. Each refresh atomically consumes the old token and issues a new one. A reused old token is rejected. Two concurrent refreshes with one token give exactly one success, enforced by a conditional update on the token row.
- **No user enumeration (E1.3).** A wrong password and an unknown email give an identical response and similar timing.
- **Test first, negative tests everywhere,** break-it check on every guarding test.

## Work packages
| WP | Title | Needs |
|---|---|---|
| E1.1 | Auth database (admin seeded from env) | E0.4 |
| E1.2 | Register | E0.5, E1.1 |
| E1.3 | Login and access token | E1.2 |
| E1.4 | Roles, the permissions they grant in `perms`, and public keys | E1.3 |
| E1.5 ★ | Refresh rotation and logout | E1.3 |
| E1.6 | Stream ticket (Redis, 30 s, one-time) | E1.3, E0.4 |
| E10.2 | Display name (Extended) | E1.3 |
| E17.2 | Ban, unban and the admin user list: `users:manage`, `banned_at`, caller-active rule, ban/refresh race ([spec](../../docs/wp/E17.2.md)) | E1.5, E17.1 |

Details: [build roadmap, E1](../../docs/roadmap/build-roadmap.md#e1-identity).

## Folder rules
- Never log passwords, tokens, refresh tokens, tickets or hashes. A test asserts that logs contain none of them.
- Signing keys and the admin seed come from the environment and are validated at startup.
- Every new endpoint has a negative test.

## Gate
`make test`: `dotnet test` (Testcontainers Postgres and Redis). A stub today.

## Pitfalls
- Comparing token hashes with a plain `==`: use a fixed-time comparison.
- Rotation implemented as "read, then update" without a condition: two refreshes both succeed.
- Rate limiting on tickets (E1.6) keyed by IP instead of by user.
- **A ban that revokes tokens inside its own transaction, or a login/refresh that stores a token without reading the status `FOR SHARE`** (E17.2): either leaves a live refresh token behind, or deadlocks with a refresh. Keep the order in the README ("the race rule").
- **An admin operation that trusts the token's `perms` alone:** a banned admin keeps a valid token for 15 minutes. Admin operations on other users add `RequireActiveCaller()` after `RequirePermission(...)`.
