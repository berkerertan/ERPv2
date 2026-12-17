using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AllowPurchaseReceiptReversal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StockMovements_TenantAccountId_PurchaseReceiptId_PurchaseOrderItemId",
                table: "StockMovements");

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_TenantAccountId_PurchaseReceiptId_PurchaseOrderItemId_Type",
                table: "StockMovements",
                columns: new[] { "TenantAccountId", "PurchaseReceiptId", "PurchaseOrderItemId", "Type" },
                unique: true,
                filter: "[PurchaseReceiptId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StockMovements_TenantAccountId_PurchaseReceiptId_PurchaseOrderItemId_Type",
                table: "StockMovements");

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_TenantAccountId_PurchaseReceiptId_PurchaseOrderItemId",
                table: "StockMovements",
                columns: new[] { "TenantAccountId", "PurchaseReceiptId", "PurchaseOrderItemId" },
                unique: true,
                filter: "[PurchaseReceiptId] IS NOT NULL");
        }
    }
}
