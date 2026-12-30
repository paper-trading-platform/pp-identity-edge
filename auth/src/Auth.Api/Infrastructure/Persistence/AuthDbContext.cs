using Microsoft.EntityFrameworkCore;

namespace Auth.Api.Infrastructure.Persistence;

// The auth schema (E1.1). The unique index on lower(email) cannot be written in the EF model; the migration adds it
// by hand. Refresh tokens are stored as a SHA-256 digest only: the token itself is never a column (E1.3, E1.5).
public sealed class AuthDbContext(DbContextOptions<AuthDbContext> options) : DbContext(options)
{
    public DbSet<UserRow> Users => Set<UserRow>();
    public DbSet<UserRoleRow> UserRoles => Set<UserRoleRow>();
    public DbSet<RefreshTokenRow> RefreshTokens => Set<RefreshTokenRow>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<UserRow>(e =>
        {
            e.ToTable("users", t =>
            {
                // no spaces, tabs, newlines or other control characters anywhere: "a@x.io\n" is not a second account
                t.HasCheckConstraint("ck_users_email_shape",
                    "char_length(email) BETWEEN 3 AND 254 AND email !~ '[[:space:][:cntrl:]]'");
                // only a hash can be stored here: a plain password never fits this shape
                t.HasCheckConstraint("ck_users_password_hash_argon2id", "password_hash LIKE '$argon2id$%'");
                t.HasCheckConstraint("ck_users_status", "status IN ('active','banned')");
                // a user is banned exactly when it has a ban time (E17.2)
                t.HasCheckConstraint("ck_users_banned_at_matches_status", "(status = 'banned') = (banned_at IS NOT NULL)");
                t.HasCheckConstraint("ck_users_display_name_length", "display_name IS NULL OR char_length(display_name) BETWEEN 1 AND 50");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Email).HasColumnName("email");
            e.Property(x => x.PasswordHash).HasColumnName("password_hash");
            e.Property(x => x.DisplayName).HasColumnName("display_name");
            e.Property(x => x.Status).HasColumnName("status").HasDefaultValue("active");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
            e.Property(x => x.BannedAt).HasColumnName("banned_at");
        });

        b.Entity<UserRoleRow>(e =>
        {
            e.ToTable("user_roles", t => t.HasCheckConstraint("ck_user_roles_role", "role IN ('trader','admin')"));
            e.HasKey(x => new { x.UserId, x.Role });
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.Role).HasColumnName("role");
            e.HasOne<UserRow>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<RefreshTokenRow>(e =>
        {
            e.ToTable("refresh_tokens", t =>
            {
                t.HasCheckConstraint("ck_refresh_tokens_hash_is_sha256", "octet_length(token_hash) = 32");
                t.HasCheckConstraint("ck_refresh_tokens_expiry_after_issue", "expires_at > issued_at");
                // a token is replaced only after it was consumed, never by itself, and nothing happens before it was issued
                t.HasCheckConstraint("ck_refresh_tokens_replaced_only_when_consumed", "replaced_by IS NULL OR consumed_at IS NOT NULL");
                t.HasCheckConstraint("ck_refresh_tokens_not_replaced_by_itself", "replaced_by IS NULL OR replaced_by <> id");
                t.HasCheckConstraint("ck_refresh_tokens_consumed_after_issue", "consumed_at IS NULL OR consumed_at >= issued_at");
                t.HasCheckConstraint("ck_refresh_tokens_revoked_after_issue", "revoked_at IS NULL OR revoked_at >= issued_at");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.TokenHash).HasColumnName("token_hash");
            e.Property(x => x.FamilyId).HasColumnName("family_id"); // all tokens of one login, for reuse detection (E1.5)
            e.Property(x => x.IssuedAt).HasColumnName("issued_at");
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.ConsumedAt).HasColumnName("consumed_at");
            e.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            e.Property(x => x.ReplacedBy).HasColumnName("replaced_by");
            e.HasOne<UserRow>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<RefreshTokenRow>().WithMany().HasForeignKey(x => x.ReplacedBy).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.TokenHash).IsUnique().HasDatabaseName("ux_refresh_tokens_hash");
            e.HasIndex(x => x.UserId).HasDatabaseName("ix_refresh_tokens_user");
            e.HasIndex(x => x.FamilyId).HasDatabaseName("ix_refresh_tokens_family");
        });
    }
}

public sealed class UserRow
{
    public Guid Id { get; set; }
    public string Email { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string? DisplayName { get; set; }
    public string Status { get; set; } = "active";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? BannedAt { get; set; }
}

public sealed class UserRoleRow
{
    public Guid UserId { get; set; }
    public string Role { get; set; } = "";
}

public sealed class RefreshTokenRow
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public byte[] TokenHash { get; set; } = [];
    public Guid FamilyId { get; set; }
    public DateTimeOffset IssuedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? ReplacedBy { get; set; }
}
