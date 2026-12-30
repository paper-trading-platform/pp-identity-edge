using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Auth.Api.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddUserBannedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "banned_at",
                table: "users",
                type: "timestamp with time zone",
                nullable: true);

            // users banned before this column existed get the time of their last change as the ban time, so the check below can hold
            migrationBuilder.Sql("UPDATE users SET banned_at = updated_at WHERE status = 'banned' AND banned_at IS NULL;");

            migrationBuilder.AddCheckConstraint(
                name: "ck_users_banned_at_matches_status",
                table: "users",
                sql: "(status = 'banned') = (banned_at IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_users_banned_at_matches_status",
                table: "users");

            migrationBuilder.DropColumn(
                name: "banned_at",
                table: "users");
        }
    }
}
