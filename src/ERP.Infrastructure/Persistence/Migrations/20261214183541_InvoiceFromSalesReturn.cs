using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InvoiceFromSalesReturn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ReturnId",
                table: "Invoices",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_ReturnId",
                table: "Invoices",
                column: "ReturnId");

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_TenantAccountId_ReturnId",
                table: "Invoices",
                columns: new[] { "TenantAccountId", "ReturnId" },
                unique: true,
                filter: "[ReturnId] IS NOT NULL AND [IsDeleted] = 0 AND [Status] <> 5");

            migrationBuilder.AddForeignKey(
                name: "FK_Invoices_Returns_ReturnId",
                table: "Invoices",
                column: "ReturnId",
                principalTable: "Returns",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Invoices_Returns_ReturnId",
                table: "Invoices");

            migrationBuilder.DropIndex(
                name: "IX_Invoices_ReturnId",
                table: "Invoices");

            migrationBuilder.DropIndex(
                name: "IX_Invoices_TenantAccountId_ReturnId",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "ReturnId",
                table: "Invoices");
        }
    }
}
