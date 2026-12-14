using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InvoiceFromShipment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Invoices_TenantAccountId_SalesOrderId",
                table: "Invoices");

            migrationBuilder.AddColumn<Guid>(
                name: "WaybillId",
                table: "Invoices",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_TenantAccountId_SalesOrderId",
                table: "Invoices",
                columns: new[] { "TenantAccountId", "SalesOrderId" },
                unique: true,
                filter: "[SalesOrderId] IS NOT NULL AND [WaybillId] IS NULL AND [IsDeleted] = 0 AND [Status] <> 5");

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_TenantAccountId_WaybillId",
                table: "Invoices",
                columns: new[] { "TenantAccountId", "WaybillId" },
                unique: true,
                filter: "[WaybillId] IS NOT NULL AND [IsDeleted] = 0 AND [Status] <> 5");

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_WaybillId",
                table: "Invoices",
                column: "WaybillId");

            migrationBuilder.AddForeignKey(
                name: "FK_Invoices_Waybills_WaybillId",
                table: "Invoices",
                column: "WaybillId",
                principalTable: "Waybills",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Invoices_Waybills_WaybillId",
                table: "Invoices");

            migrationBuilder.DropIndex(
                name: "IX_Invoices_TenantAccountId_SalesOrderId",
                table: "Invoices");

            migrationBuilder.DropIndex(
                name: "IX_Invoices_TenantAccountId_WaybillId",
                table: "Invoices");

            migrationBuilder.DropIndex(
                name: "IX_Invoices_WaybillId",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "WaybillId",
                table: "Invoices");

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_TenantAccountId_SalesOrderId",
                table: "Invoices",
                columns: new[] { "TenantAccountId", "SalesOrderId" },
                unique: true,
                filter: "[SalesOrderId] IS NOT NULL AND [IsDeleted] = 0");
        }
    }
}
