using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LinkPurchaseInvoiceJournal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PurchaseJournalEntryId",
                table: "Invoices",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_PurchaseJournalEntryId",
                table: "Invoices",
                column: "PurchaseJournalEntryId",
                unique: true,
                filter: "[PurchaseJournalEntryId] IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_Invoices_JournalEntries_PurchaseJournalEntryId",
                table: "Invoices",
                column: "PurchaseJournalEntryId",
                principalTable: "JournalEntries",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Invoices_JournalEntries_PurchaseJournalEntryId",
                table: "Invoices");

            migrationBuilder.DropIndex(
                name: "IX_Invoices_PurchaseJournalEntryId",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "PurchaseJournalEntryId",
                table: "Invoices");
        }
    }
}
