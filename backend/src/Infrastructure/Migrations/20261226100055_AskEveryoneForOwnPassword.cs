using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HRNexus.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AskEveryoneForOwnPassword : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Nobody could choose a password before StaffMustChangePassword, so whoever set one knows it. Ask everyone who has not
            // chosen since, and sign them out so that no open page starts being refused.
            migrationBuilder.Sql("""
                UPDATE "Staff" s
                SET "MustChangePassword" = TRUE, "RefreshToken" = NULL, "RefreshTokenExpiry" = NULL
                WHERE NOT EXISTS (
                    SELECT 1 FROM "AuditLogs" a
                    WHERE a."EntityType" = 'Staff' AND a."EntityId" = s."Id"::text AND a."Action" = 'PasswordChanged');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing to undo: who was asked is not worth restoring, and the sessions are gone.
        }
    }
}
