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

            migrationBuilder.AddColumn<string>(
                name: "Charges",
                table: "Receipt",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'[]'::jsonb");

            // Every tip becomes one tip spread over the item prices, which is how it was divided.
            migrationBuilder.Sql("""
                UPDATE "Receipt"
                SET "Charges" = jsonb_build_array(jsonb_build_object(
                    'Name', NULL, 'Kind', 'Tip', 'Basis', 'Items', 'Amount', "Tip",
                    'Rate', NULL, 'TaxAmount', 0, 'TaxRate', NULL))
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
                SET "Tip" = COALESCE((SELECT SUM((charge->>'Amount')::numeric)
                                      FROM jsonb_array_elements("Charges") AS charge), 0);
                """);

            migrationBuilder.DropColumn(
                name: "Charges",
                table: "Receipt");

            migrationBuilder.DropColumn(
                name: "Inline",
                table: "SplitRule");
        }
    }
}
