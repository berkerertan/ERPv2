using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LinkReturnsToShipmentLines : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "WaybillItemId",
                table: "ReturnItems",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReturnItems_WaybillItemId",
                table: "ReturnItems",
                column: "WaybillItemId");

            migrationBuilder.AddForeignKey(
                name: "FK_ReturnItems_WaybillItems_WaybillItemId",
                table: "ReturnItems",
                column: "WaybillItemId",
                principalTable: "WaybillItems",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ReturnItems_WaybillItems_WaybillItemId",
                table: "ReturnItems");

            migrationBuilder.DropIndex(
                name: "IX_ReturnItems_WaybillItemId",
                table: "ReturnItems");

            migrationBuilder.DropColumn(
                name: "WaybillItemId",
                table: "ReturnItems");
        }
    }
}
