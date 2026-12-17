using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GroupSplit.Data.PostgreSQL.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class PaidOperationCaps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PaidOperationStop",
                columns: table => new
                {
                    Operation = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    StoppedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StoppedById = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaidOperationStop", x => x.Operation);
                    table.ForeignKey(
                        name: "FK_PaidOperationStop_User_StoppedById",
                        column: x => x.StoppedById,
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "PaidUsage",
                columns: table => new
                {
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    Operation = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaidUsage", x => new { x.Day, x.Operation });
                });

            migrationBuilder.CreateIndex(
                name: "IX_PaidOperationStop_StoppedById",
                table: "PaidOperationStop",
                column: "StoppedById");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PaidOperationStop");

            migrationBuilder.DropTable(
                name: "PaidUsage");
        }
    }
}
