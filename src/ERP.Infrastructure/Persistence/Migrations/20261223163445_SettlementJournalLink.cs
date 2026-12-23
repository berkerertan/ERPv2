using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SettlementJournalLink : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "JournalEntryId",
                table: "CariOpenItemSettlements",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_CariOpenItemSettlements_JournalEntryId",
                table: "CariOpenItemSettlements",
                column: "JournalEntryId",
                unique: true,
                filter: "[JournalEntryId] IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_CariOpenItemSettlements_JournalEntries_JournalEntryId",
                table: "CariOpenItemSettlements",
                column: "JournalEntryId",
                principalTable: "JournalEntries",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_CariOpenItemSettlements_JournalEntries_JournalEntryId",
                table: "CariOpenItemSettlements");

            migrationBuilder.DropIndex(
                name: "IX_CariOpenItemSettlements_JournalEntryId",
                table: "CariOpenItemSettlements");

            migrationBuilder.DropColumn(
                name: "JournalEntryId",
                table: "CariOpenItemSettlements");
        }
    }
}
