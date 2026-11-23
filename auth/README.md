# identity-edge/auth

.NET identity service: users, JWT, refresh rotation, stream tickets.

Scope, strategy, work packages and the gate are in [AGENTS.md](AGENTS.md). Project-wide rules: [constitution](../../docs/CONSTITUTION.md).

## Database and admin seed (E1.1)
EF Core migrations in `src/Auth.Api/Infrastructure/Persistence/Migrations`; tables `users`, `user_roles`, `refresh_tokens`. Run `dotnet run --project src/Auth.Api -- migrate` with `AUTH_DB_CONNECTION` (an Npgsql connection string), and, while no admin exists, `ADMIN_EMAIL` and `ADMIN_PASSWORD` (at least 10 characters). It applies the migrations, then creates the admin with the roles `trader` and `admin` (ADR-016). Running it again changes nothing, and an existing admin is never touched or its password reset. Exit codes: 0 done, 1 failed, 2 missing or weak configuration. Nothing it prints contains the password, its hash or the connection string. Passwords are hashed with argon2id (`Domain/PasswordHasher`, OWASP minimum parameters, a PHC string); refresh tokens are stored only as a SHA-256 digest. `make test` needs Docker (Testcontainers). To add a migration: `dotnet ef migrations add <Name> --project src/Auth.Api --output-dir Infrastructure/Persistence/Migrations`.

## Keys, token checks and `/me` (E1.4)
- **Signing key:** `AUTH_JWT_PRIVATE_KEY_PEM` (RSA, at least 2048 bits; `dotnet run --project src/Auth.Api -- genkey` prints one). The `kid` of a token is the RFC 7638 thumbprint of the public key.
- **Key set:** `GET /.well-known/jwks.json` (public, cached 300 s, rate limited by `AUTH_JWKS_RATE_PER_MINUTE`, default 60 per address) lists the public key and, when `AUTH_JWT_PREVIOUS_PUBLIC_KEY_PEM` holds a public key PEM, the previous one. To rotate: put the old public key in `AUTH_JWT_PREVIOUS_PUBLIC_KEY_PEM`, set the new private key, restart; remove the previous key after 15 minutes (the life of an access token). A private key in the previous-key variable stops the service at start.
- **Checking a token** (`Infrastructure/TokenValidator`): RS256 only, only the two configured keys (a `kid` is never used to look anything up), issuer `pptrade-auth`, audience `pptrade`, at most 30 s of clock skew, a GUID `sub`. A bad token is always the same 401 with `WWW-Authenticate: Bearer`, whatever was wrong.
- **Permissions, not roles:** `RequirePermission(name)` reads the token's `perms` claim; role names are never checked (ADR-016). A valid token without the permission is a 403. **A role change reaches a token only at its next sign-in or refresh (at most 15 minutes)**; `GET /me` always shows the current roles and permissions, and a banned or deleted user gets a 401 there at once.
- **Deny by default:** every endpoint is marked `AllowPublic()` or `RequireAuthenticated()`/`RequirePermission()`; a test fails for an unmarked one. Public today: `/healthz`, `/register`, `/login`, `/.well-known/jwks.json`.
