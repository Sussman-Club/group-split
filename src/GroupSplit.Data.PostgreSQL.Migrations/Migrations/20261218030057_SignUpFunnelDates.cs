using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GroupSplit.Data.PostgreSQL.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class SignUpFunnelDates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CreatedAt",
                table: "User",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "CURRENT_TIMESTAMP");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EnteredAt",
                table: "Transaction",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "CURRENT_TIMESTAMP");

            // Every row present at this moment predates both columns, so each gets the best
            // date it has. An account signed up no later than the first group it joined (its
            // personal group, for anybody since #306); a stand-in was named when it was added
            // as a guest. Anything with neither gets the day the columns were added.
            migrationBuilder.Sql("""
                UPDATE "User" AS u SET "CreatedAt" = COALESCE(
                    LEAST(
                        (SELECT MIN(m."JoinedAt") FROM "GroupUser" AS m WHERE m."UsersId" = u."Id"),
                        (SELECT MIN(g."AddedAt") FROM "GroupGuest" AS g WHERE g."ParticipantUserId" = u."Id")),
                    TIMESTAMPTZ '2026-12-18 00:00:00+00');
                """);

            // An expense's own date is the nearest thing to when it was entered: most are
            // recorded on the day or soon after. None is dated after today.
            migrationBuilder.Sql("""
                UPDATE "Transaction" SET "EnteredAt" = LEAST("DateTime", TIMESTAMPTZ '2026-12-18 00:00:00+00');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CreatedAt",
                table: "User");

            migrationBuilder.DropColumn(
                name: "EnteredAt",
                table: "Transaction");
        }
    }
}
