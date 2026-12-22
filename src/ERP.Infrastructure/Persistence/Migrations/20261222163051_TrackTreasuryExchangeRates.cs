using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TrackTreasuryExchangeRates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "TreasuryExchangeRate",
                table: "CashTransactions",
                type: "decimal(18,8)",
                precision: 18,
                scale: 8,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TreasurySourceCurrency",
                table: "CashTransactions",
                type: "nvarchar(5)",
                maxLength: 5,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TreasuryTargetCurrency",
                table: "CashTransactions",
                type: "nvarchar(5)",
                maxLength: 5,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "TreasuryExchangeRate",
                table: "BankTransactions",
                type: "decimal(18,8)",
                precision: 18,
                scale: 8,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TreasurySourceCurrency",
                table: "BankTransactions",
                type: "nvarchar(5)",
                maxLength: 5,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TreasuryTargetCurrency",
                table: "BankTransactions",
                type: "nvarchar(5)",
                maxLength: 5,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TreasuryExchangeRate",
                table: "CashTransactions");

            migrationBuilder.DropColumn(
                name: "TreasurySourceCurrency",
                table: "CashTransactions");

            migrationBuilder.DropColumn(
                name: "TreasuryTargetCurrency",
                table: "CashTransactions");

            migrationBuilder.DropColumn(
                name: "TreasuryExchangeRate",
                table: "BankTransactions");

            migrationBuilder.DropColumn(
                name: "TreasurySourceCurrency",
                table: "BankTransactions");

            migrationBuilder.DropColumn(
                name: "TreasuryTargetCurrency",
                table: "BankTransactions");
        }
    }
}
