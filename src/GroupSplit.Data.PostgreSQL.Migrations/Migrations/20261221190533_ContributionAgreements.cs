using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GroupSplit.Data.PostgreSQL.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class ContributionAgreements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "Discriminator",
                table: "Transaction",
                type: "character varying(34)",
                maxLength: 34,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(13)",
                oldMaxLength: 13);

            migrationBuilder.AddColumn<Guid>(
                name: "AgreementId",
                table: "Transaction",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "Month",
                table: "Transaction",
                type: "date",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ContributionAgreement",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContributorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "character(3)", fixedLength: true, maxLength: 3, nullable: false),
                    StartMonth = table.Column<DateOnly>(type: "date", nullable: false),
                    EndMonth = table.Column<DateOnly>(type: "date", nullable: true),
                    CreatedById = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContributionAgreement", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ContributionAgreement_Group_GroupId",
                        column: x => x.GroupId,
                        principalTable: "Group",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ContributionAgreement_User_ContributorId",
                        column: x => x.ContributorId,
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ContributionAgreement_User_CreatedById",
                        column: x => x.CreatedById,
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ContributionAgreementCategory",
                columns: table => new
                {
                    AgreementId = table.Column<Guid>(type: "uuid", nullable: false),
                    CategoryId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContributionAgreementCategory", x => new { x.AgreementId, x.CategoryId });
                    table.ForeignKey(
                        name: "FK_ContributionAgreementCategory_Category_CategoryId",
                        column: x => x.CategoryId,
                        principalTable: "Category",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ContributionAgreementCategory_ContributionAgreement_Agreeme~",
                        column: x => x.AgreementId,
                        principalTable: "ContributionAgreement",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ContributionAgreementParticipant",
                columns: table => new
                {
                    AgreementId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContributionAgreementParticipant", x => new { x.AgreementId, x.UserId });
                    table.ForeignKey(
                        name: "FK_ContributionAgreementParticipant_ContributionAgreement_Agre~",
                        column: x => x.AgreementId,
                        principalTable: "ContributionAgreement",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ContributionAgreementParticipant_User_UserId",
                        column: x => x.UserId,
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Transaction_AgreementId_Month_UserId",
                table: "Transaction",
                columns: new[] { "AgreementId", "Month", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ContributionAgreement_ContributorId",
                table: "ContributionAgreement",
                column: "ContributorId");

            migrationBuilder.CreateIndex(
                name: "IX_ContributionAgreement_CreatedById",
                table: "ContributionAgreement",
                column: "CreatedById");

            migrationBuilder.CreateIndex(
                name: "IX_ContributionAgreement_GroupId",
                table: "ContributionAgreement",
                column: "GroupId");

            migrationBuilder.CreateIndex(
                name: "IX_ContributionAgreementCategory_CategoryId",
                table: "ContributionAgreementCategory",
                column: "CategoryId");

            migrationBuilder.CreateIndex(
                name: "IX_ContributionAgreementParticipant_UserId",
                table: "ContributionAgreementParticipant",
                column: "UserId");

            migrationBuilder.AddForeignKey(
                name: "FK_Transaction_ContributionAgreement_AgreementId",
                table: "Transaction",
                column: "AgreementId",
                principalTable: "ContributionAgreement",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Transaction_ContributionAgreement_AgreementId",
                table: "Transaction");

            migrationBuilder.DropTable(
                name: "ContributionAgreementCategory");

            migrationBuilder.DropTable(
                name: "ContributionAgreementParticipant");

            migrationBuilder.DropTable(
                name: "ContributionAgreement");

            migrationBuilder.DropIndex(
                name: "IX_Transaction_AgreementId_Month_UserId",
                table: "Transaction");

            migrationBuilder.DropColumn(
                name: "AgreementId",
                table: "Transaction");

            migrationBuilder.DropColumn(
                name: "Month",
                table: "Transaction");

            migrationBuilder.AlterColumn<string>(
                name: "Discriminator",
                table: "Transaction",
                type: "character varying(13)",
                maxLength: 13,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(34)",
                oldMaxLength: 34);
        }
    }
}
