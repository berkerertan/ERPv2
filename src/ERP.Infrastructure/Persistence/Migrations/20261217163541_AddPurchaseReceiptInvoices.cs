using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPurchaseReceiptInvoices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Invoices_TenantAccountId_PurchaseOrderId",
                table: "Invoices");

            migrationBuilder.AddColumn<Guid>(
                name: "PurchaseReceiptId",
                table: "Invoices",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_TenantAccountId_PurchaseOrderId",
                table: "Invoices",
                columns: new[] { "TenantAccountId", "PurchaseOrderId" },
                unique: true,
                filter: "[PurchaseOrderId] IS NOT NULL AND [PurchaseReceiptId] IS NULL AND [IsDeleted] = 0 AND [Status] <> 5");

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_TenantAccountId_PurchaseReceiptId",
                table: "Invoices",
                columns: new[] { "TenantAccountId", "PurchaseReceiptId" },
                unique: true,
                filter: "[PurchaseReceiptId] IS NOT NULL AND [IsDeleted] = 0 AND [Status] <> 5");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Invoices_TenantAccountId_PurchaseOrderId",
                table: "Invoices");

            migrationBuilder.DropIndex(
                name: "IX_Invoices_TenantAccountId_PurchaseReceiptId",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "PurchaseReceiptId",
                table: "Invoices");

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_TenantAccountId_PurchaseOrderId",
                table: "Invoices",
                columns: new[] { "TenantAccountId", "PurchaseOrderId" },
                unique: true,
                filter: "[PurchaseOrderId] IS NOT NULL AND [IsDeleted] = 0");
        }
    }
}
