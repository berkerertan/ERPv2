using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TrackStockTransferReversals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ReversesTransferId",
                table: "StockMovements",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_TenantAccountId_ReversesTransferId_Reason",
                table: "StockMovements",
                columns: new[] { "TenantAccountId", "ReversesTransferId", "Reason" },
                unique: true,
                filter: "[ReversesTransferId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StockMovements_TenantAccountId_ReversesTransferId_Reason",
                table: "StockMovements");

            migrationBuilder.DropColumn(
                name: "ReversesTransferId",
                table: "StockMovements");
        }
    }
}
