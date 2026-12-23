using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CariOpenItems : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CariOpenItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CariAccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SettlementType = table.Column<int>(type: "int", nullable: false),
                    DocumentNo = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    DocumentDate = table.Column<DateOnly>(type: "date", nullable: false),
                    DueDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Currency = table.Column<string>(type: "nvarchar(3)", maxLength: 3, nullable: false),
                    OriginalAmount = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    ExchangeRate = table.Column<decimal>(type: "decimal(18,8)", precision: 18, scale: 8, nullable: false),
                    TryAmount = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    SettledAmount = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    DeletedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    TenantAccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CariOpenItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CariOpenItems_CariAccounts_CariAccountId",
                        column: x => x.CariAccountId,
                        principalTable: "CariAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CariOpenItems_TenantAccounts_TenantAccountId",
                        column: x => x.TenantAccountId,
                        principalTable: "TenantAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CariOpenItemSettlements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OpenItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FinanceMovementId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    BookedTryAmount = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    SettlementTryAmount = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    DeletedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    TenantAccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CariOpenItemSettlements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CariOpenItemSettlements_CariOpenItems_OpenItemId",
                        column: x => x.OpenItemId,
                        principalTable: "CariOpenItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CariOpenItemSettlements_FinanceMovements_FinanceMovementId",
                        column: x => x.FinanceMovementId,
                        principalTable: "FinanceMovements",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CariOpenItemSettlements_TenantAccounts_TenantAccountId",
                        column: x => x.TenantAccountId,
                        principalTable: "TenantAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CariOpenItems_CariAccountId",
                table: "CariOpenItems",
                column: "CariAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_CariOpenItems_TenantAccountId",
                table: "CariOpenItems",
                column: "TenantAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_CariOpenItems_TenantAccountId_CariAccountId_DueDate",
                table: "CariOpenItems",
                columns: new[] { "TenantAccountId", "CariAccountId", "DueDate" });

            migrationBuilder.CreateIndex(
                name: "IX_CariOpenItemSettlements_FinanceMovementId",
                table: "CariOpenItemSettlements",
                column: "FinanceMovementId");

            migrationBuilder.CreateIndex(
                name: "IX_CariOpenItemSettlements_OpenItemId",
                table: "CariOpenItemSettlements",
                column: "OpenItemId");

            migrationBuilder.CreateIndex(
                name: "IX_CariOpenItemSettlements_TenantAccountId",
                table: "CariOpenItemSettlements",
                column: "TenantAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_CariOpenItemSettlements_TenantAccountId_OpenItemId",
                table: "CariOpenItemSettlements",
                columns: new[] { "TenantAccountId", "OpenItemId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CariOpenItemSettlements");

            migrationBuilder.DropTable(
                name: "CariOpenItems");
        }
    }
}
