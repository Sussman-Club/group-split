using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GroupSplit.Data.PostgreSQL.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class RecurringAmountMinorUnits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<decimal>(
                name: "PreviousAmount",
                table: "RecurringExpense",
                type: "numeric(19,3)",
                precision: 19,
                scale: 3,
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)",
                oldPrecision: 18,
                oldScale: 2,
                oldNullable: true);

            // A repeating expense that never said its currency was in its group's, which can
            // be changed from now on without changing what the rent is in.
            migrationBuilder.Sql("""
                UPDATE "RecurringExpense" AS r
                SET "Template" = jsonb_set(r."Template", '{currency}', to_jsonb(g."Currency"::text))
                FROM "Group" AS g
                WHERE g."Id" = r."GroupId" AND r."Template" ->> 'currency' IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<decimal>(
                name: "PreviousAmount",
                table: "RecurringExpense",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(19,3)",
                oldPrecision: 19,
                oldScale: 3,
                oldNullable: true);
        }
    }
}
