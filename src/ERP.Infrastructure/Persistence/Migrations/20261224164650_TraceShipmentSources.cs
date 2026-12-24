using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TraceShipmentSources : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "SourceMovementId",
                table: "WaybillItems",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReturnItemId",
                table: "StockMovements",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SalesOrderItemId",
                table: "StockMovements",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_WaybillItems_SourceMovementId",
                table: "WaybillItems",
                column: "SourceMovementId");

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_ReturnItemId",
                table: "StockMovements",
                column: "ReturnItemId");

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_SalesOrderItemId",
                table: "StockMovements",
                column: "SalesOrderItemId");

            migrationBuilder.AddForeignKey(
                name: "FK_StockMovements_ReturnItems_ReturnItemId",
                table: "StockMovements",
                column: "ReturnItemId",
                principalTable: "ReturnItems",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_StockMovements_SalesOrderItems_SalesOrderItemId",
                table: "StockMovements",
                column: "SalesOrderItemId",
                principalTable: "SalesOrderItems",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_WaybillItems_StockMovements_SourceMovementId",
                table: "WaybillItems",
                column: "SourceMovementId",
                principalTable: "StockMovements",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_StockMovements_ReturnItems_ReturnItemId",
                table: "StockMovements");

            migrationBuilder.DropForeignKey(
                name: "FK_StockMovements_SalesOrderItems_SalesOrderItemId",
                table: "StockMovements");

            migrationBuilder.DropForeignKey(
                name: "FK_WaybillItems_StockMovements_SourceMovementId",
                table: "WaybillItems");

            migrationBuilder.DropIndex(
                name: "IX_WaybillItems_SourceMovementId",
                table: "WaybillItems");

            migrationBuilder.DropIndex(
                name: "IX_StockMovements_ReturnItemId",
                table: "StockMovements");

            migrationBuilder.DropIndex(
                name: "IX_StockMovements_SalesOrderItemId",
                table: "StockMovements");

            migrationBuilder.DropColumn(
                name: "SourceMovementId",
                table: "WaybillItems");

            migrationBuilder.DropColumn(
                name: "ReturnItemId",
                table: "StockMovements");

            migrationBuilder.DropColumn(
                name: "SalesOrderItemId",
                table: "StockMovements");
        }
    }
}
