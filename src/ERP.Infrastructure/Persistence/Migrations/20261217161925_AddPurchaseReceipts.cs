using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPurchaseReceipts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PurchaseOrderItemId",
                table: "StockMovements",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PurchaseReceiptId",
                table: "StockMovements",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ReceiveSeparately",
                table: "PurchaseOrders",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "ReceivedQuantity",
                table: "PurchaseOrderItems",
                type: "decimal(18,3)",
                precision: 18,
                scale: 3,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_PurchaseOrderItemId",
                table: "StockMovements",
                column: "PurchaseOrderItemId");

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_TenantAccountId_PurchaseReceiptId_PurchaseOrderItemId",
                table: "StockMovements",
                columns: new[] { "TenantAccountId", "PurchaseReceiptId", "PurchaseOrderItemId" },
                unique: true,
                filter: "[PurchaseReceiptId] IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_StockMovements_PurchaseOrderItems_PurchaseOrderItemId",
                table: "StockMovements",
                column: "PurchaseOrderItemId",
                principalTable: "PurchaseOrderItems",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_StockMovements_PurchaseOrderItems_PurchaseOrderItemId",
                table: "StockMovements");

            migrationBuilder.DropIndex(
                name: "IX_StockMovements_PurchaseOrderItemId",
                table: "StockMovements");

            migrationBuilder.DropIndex(
                name: "IX_StockMovements_TenantAccountId_PurchaseReceiptId_PurchaseOrderItemId",
                table: "StockMovements");

            migrationBuilder.DropColumn(
                name: "PurchaseOrderItemId",
                table: "StockMovements");

            migrationBuilder.DropColumn(
                name: "PurchaseReceiptId",
                table: "StockMovements");

            migrationBuilder.DropColumn(
                name: "ReceiveSeparately",
                table: "PurchaseOrders");

            migrationBuilder.DropColumn(
                name: "ReceivedQuantity",
                table: "PurchaseOrderItems");
        }
    }
}
