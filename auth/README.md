# identity-edge/auth

.NET identity service: users, JWT, refresh rotation, stream tickets.

Scope, strategy, work packages and the gate are in [AGENTS.md](AGENTS.md). Project-wide rules: [constitution](../../docs/CONSTITUTION.md).

## Database and admin seed (E1.1)
EF Core migrations in `src/Auth.Api/Infrastructure/Persistence/Migrations`; tables `users`, `user_roles`, `refresh_tokens`. Run `dotnet run --project src/Auth.Api -- migrate` with `AUTH_DB_CONNECTION` (an Npgsql connection string), and, while no admin exists, `ADMIN_EMAIL` and `ADMIN_PASSWORD` (at least 10 characters). It applies the migrations, then creates the admin with the roles `trader` and `admin` (ADR-016). Running it again changes nothing, and an existing admin is never touched or its password reset. Exit codes: 0 done, 1 failed, 2 missing or weak configuration. Nothing it prints contains the password, its hash or the connection string. Passwords are hashed with argon2id (`Domain/PasswordHasher`, OWASP minimum parameters, a PHC string); refresh tokens are stored only as a SHA-256 digest. `make test` needs Docker (Testcontainers). To add a migration: `dotnet ef migrations add <Name> --project src/Auth.Api --output-dir Infrastructure/Persistence/Migrations`.
