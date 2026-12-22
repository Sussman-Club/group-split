using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GroupSplit.Data.PostgreSQL.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AccountPlans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PlanEndsAt",
                table: "User",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PlanKind",
                table: "User",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Free");

            migrationBuilder.AddColumn<string>(
                name: "PlanReason",
                table: "User",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            // Everybody signed in before plans existed already had bank sync and receipt
            // reading, so they keep both, as a complimentary plan with no end. Staff can
            // revoke it account by account. Guests and deleted accounts stay on Free.
            migrationBuilder.Sql("""
                UPDATE "User" AS u SET "PlanKind" = 'Connected', "PlanReason" = 'Had an account before plans'
                WHERE u."Kind" = 'Account'
                  AND EXISTS (SELECT 1 FROM "UserIdentity" AS i WHERE i."UserId" = u."Id");
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PlanEndsAt",
                table: "User");

            migrationBuilder.DropColumn(
                name: "PlanKind",
                table: "User");

            migrationBuilder.DropColumn(
                name: "PlanReason",
                table: "User");
        }
    }
}
