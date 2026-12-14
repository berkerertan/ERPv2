using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LinkWaybillToSalesOrderLine : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "SalesOrderItemId",
                table: "WaybillItems",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_WaybillItems_SalesOrderItemId",
                table: "WaybillItems",
                column: "SalesOrderItemId");

            migrationBuilder.AddForeignKey(
                name: "FK_WaybillItems_SalesOrderItems_SalesOrderItemId",
                table: "WaybillItems",
                column: "SalesOrderItemId",
                principalTable: "SalesOrderItems",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_WaybillItems_SalesOrderItems_SalesOrderItemId",
                table: "WaybillItems");

            migrationBuilder.DropIndex(
                name: "IX_WaybillItems_SalesOrderItemId",
                table: "WaybillItems");

            migrationBuilder.DropColumn(
                name: "SalesOrderItemId",
                table: "WaybillItems");
        }
    }
}
