using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PostReturnBalances : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "BalancePosted",
                table: "Returns",
                type: "bit",
                nullable: false,
                defaultValue: false);

            // Existing shipment-line returns already posted stock and the cari balance.
            migrationBuilder.Sql("""
                UPDATE r SET BalancePosted = 1
                FROM Returns r
                WHERE r.Status = 2 AND r.Type = 1 AND r.IsDeleted = 0
                  AND EXISTS (SELECT 1 FROM ReturnItems i WHERE i.ReturnId = r.Id
                    AND i.TenantAccountId = r.TenantAccountId AND i.WaybillItemId IS NOT NULL AND i.IsDeleted = 0)
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BalancePosted",
                table: "Returns");
        }
    }
}
