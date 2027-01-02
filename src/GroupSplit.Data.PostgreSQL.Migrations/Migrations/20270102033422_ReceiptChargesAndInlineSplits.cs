using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GroupSplit.Data.PostgreSQL.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class ReceiptChargesAndInlineSplits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Inline",
                table: "SplitRule",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "ReceiptCharge",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ReceiptId = table.Column<Guid>(type: "uuid", nullable: false),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Basis = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Rate = table.Column<decimal>(type: "numeric(9,4)", precision: 9, scale: 4, nullable: true),
                    TaxAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    TaxRate = table.Column<decimal>(type: "numeric(9,4)", precision: 9, scale: 4, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReceiptCharge", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReceiptCharge_Receipt_ReceiptId",
                        column: x => x.ReceiptId,
                        principalTable: "Receipt",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReceiptCharge_ReceiptId",
                table: "ReceiptCharge",
                column: "ReceiptId");

            // Every tip becomes one tip spread over the item prices, which is how it was divided.
            migrationBuilder.Sql("""
                INSERT INTO "ReceiptCharge" ("Id", "ReceiptId", "Position", "Name", "Kind", "Basis", "Amount", "Rate", "TaxAmount", "TaxRate")
                SELECT gen_random_uuid(), "Id", 0, NULL, 'Tip', 'Items', "Tip", NULL, 0, NULL
                FROM "Receipt"
                WHERE "Tip" <> 0;
                """);

            migrationBuilder.DropColumn(
                name: "Tip",
                table: "Receipt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "Tip",
                table: "Receipt",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            // Fees have nowhere to go but the tip, which keeps every bill adding up. Their tax
            // is already in the bill's tax.
            migrationBuilder.Sql("""
                UPDATE "Receipt"
                SET "Tip" = COALESCE((SELECT SUM(charge."Amount")
                                      FROM "ReceiptCharge" AS charge
                                      WHERE charge."ReceiptId" = "Receipt"."Id"), 0);
                """);

            migrationBuilder.DropTable(
                name: "ReceiptCharge");

            migrationBuilder.DropColumn(
                name: "Inline",
                table: "SplitRule");
        }
    }
}
