using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LinkFixedAssetDepreciationJournal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "JournalEntryId",
                table: "FixedAssetDepreciations",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_FixedAssetDepreciations_JournalEntryId",
                table: "FixedAssetDepreciations",
                column: "JournalEntryId");

            migrationBuilder.AddForeignKey(
                name: "FK_FixedAssetDepreciations_JournalEntries_JournalEntryId",
                table: "FixedAssetDepreciations",
                column: "JournalEntryId",
                principalTable: "JournalEntries",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_FixedAssetDepreciations_JournalEntries_JournalEntryId",
                table: "FixedAssetDepreciations");

            migrationBuilder.DropIndex(
                name: "IX_FixedAssetDepreciations_JournalEntryId",
                table: "FixedAssetDepreciations");

            migrationBuilder.DropColumn(
                name: "JournalEntryId",
                table: "FixedAssetDepreciations");
        }
    }
}
