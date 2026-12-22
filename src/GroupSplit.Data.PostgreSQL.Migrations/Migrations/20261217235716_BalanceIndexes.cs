using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GroupSplit.Data.PostgreSQL.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class BalanceIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TransactionSplit_UserId",
                table: "TransactionSplit");

            migrationBuilder.DropIndex(
                name: "IX_Transaction_Name",
                table: "Transaction");

            migrationBuilder.DropIndex(
                name: "IX_Transaction_UserId",
                table: "Transaction");

            migrationBuilder.DropIndex(
                name: "IX_ReceiptItem_NormalizedName",
                table: "ReceiptItem");

            migrationBuilder.DropIndex(
                name: "IX_Group_Name",
                table: "Group");

            migrationBuilder.CreateIndex(
                name: "IX_TransactionSplit_UserId",
                table: "TransactionSplit",
                column: "UserId")
                .Annotation("Npgsql:IndexInclude", new[] { "TransactionId", "Amount" });

            migrationBuilder.CreateIndex(
                name: "IX_Transaction_GroupId_UserId",
                table: "Transaction",
                columns: new[] { "GroupId", "UserId" })
                .Annotation("Npgsql:IndexInclude", new[] { "Amount", "DateTime", "Discriminator", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_Transaction_UserId_DateTime",
                table: "Transaction",
                columns: new[] { "UserId", "DateTime" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TransactionSplit_UserId",
                table: "TransactionSplit");

            migrationBuilder.DropIndex(
                name: "IX_Transaction_GroupId_UserId",
                table: "Transaction");

            migrationBuilder.DropIndex(
                name: "IX_Transaction_UserId_DateTime",
                table: "Transaction");

            migrationBuilder.CreateIndex(
                name: "IX_TransactionSplit_UserId",
                table: "TransactionSplit",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_Transaction_Name",
                table: "Transaction",
                column: "Name");

            migrationBuilder.CreateIndex(
                name: "IX_Transaction_UserId",
                table: "Transaction",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_ReceiptItem_NormalizedName",
                table: "ReceiptItem",
                column: "NormalizedName");

            migrationBuilder.CreateIndex(
                name: "IX_Group_Name",
                table: "Group",
                column: "Name");
        }
    }
}
