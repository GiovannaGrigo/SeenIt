using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SeenIt.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddEmailActivation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "EmailVerificationState",
                table: "Users",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "EmailVerifiedAtUtc",
                table: "Users",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastConfirmationAttemptAtUtc",
                table: "Users",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "EmailConfirmations",
                columns: table => new
                {
                    Hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EmailConfirmations", x => x.Hash);
                    table.ForeignKey(
                        name: "FK_EmailConfirmations_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_Users_EmailVerificationState",
                table: "Users",
                sql: "(\"EmailVerificationState\" = 0 AND \"EmailVerifiedAtUtc\" IS NULL) OR\n(\"EmailVerificationState\" = 1 AND \"EmailVerifiedAtUtc\" IS NULL AND \"PasswordHash\" = '') OR\n(\"EmailVerificationState\" = 2 AND \"EmailVerifiedAtUtc\" IS NOT NULL AND \"PasswordHash\" <> '')");

            migrationBuilder.CreateIndex(
                name: "IX_EmailConfirmations_UserId",
                table: "EmailConfirmations",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "Users" WHERE "EmailVerificationState" = 1) THEN
                        RAISE EXCEPTION 'Resolve pending account activations before reverting the migration.';
                    END IF;
                END
                $$;
                """);

            migrationBuilder.DropTable(
                name: "EmailConfirmations");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Users_EmailVerificationState",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "EmailVerificationState",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "EmailVerifiedAtUtc",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "LastConfirmationAttemptAtUtc",
                table: "Users");
        }
    }
}
