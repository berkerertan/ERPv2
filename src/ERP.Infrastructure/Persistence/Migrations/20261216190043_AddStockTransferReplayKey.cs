using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddStockTransferReplayKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "TransferRequestId",
                table: "StockMovements",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_TenantAccountId_TransferRequestId_Reason",
                table: "StockMovements",
                columns: new[] { "TenantAccountId", "TransferRequestId", "Reason" },
                unique: true,
                filter: "[TransferRequestId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StockMovements_TenantAccountId_TransferRequestId_Reason",
                table: "StockMovements");

            migrationBuilder.DropColumn(
                name: "TransferRequestId",
                table: "StockMovements");
        }
    }
}
