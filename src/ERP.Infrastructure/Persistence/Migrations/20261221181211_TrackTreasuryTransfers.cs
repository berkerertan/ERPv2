using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TrackTreasuryTransfers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "TreasuryTransferId",
                table: "CashTransactions",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TreasuryTransferId",
                table: "BankTransactions",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_CashTransactions_TenantAccountId_TreasuryTransferId",
                table: "CashTransactions",
                columns: new[] { "TenantAccountId", "TreasuryTransferId" });

            migrationBuilder.CreateIndex(
                name: "IX_BankTransactions_TenantAccountId_TreasuryTransferId",
                table: "BankTransactions",
                columns: new[] { "TenantAccountId", "TreasuryTransferId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CashTransactions_TenantAccountId_TreasuryTransferId",
                table: "CashTransactions");

            migrationBuilder.DropIndex(
                name: "IX_BankTransactions_TenantAccountId_TreasuryTransferId",
                table: "BankTransactions");

            migrationBuilder.DropColumn(
                name: "TreasuryTransferId",
                table: "CashTransactions");

            migrationBuilder.DropColumn(
                name: "TreasuryTransferId",
                table: "BankTransactions");
        }
    }
}
