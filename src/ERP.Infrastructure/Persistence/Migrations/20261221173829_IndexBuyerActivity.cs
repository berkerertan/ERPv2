using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IndexBuyerActivity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_SalesOrders_TenantAccountId_CustomerCariAccountId_OrderDateUtc_Id",
                table: "SalesOrders",
                columns: new[] { "TenantAccountId", "CustomerCariAccountId", "OrderDateUtc", "Id" },
                descending: new[] { false, false, true, false },
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_Returns_TenantAccountId_CariAccountId_Type_ReturnDateUtc_Id",
                table: "Returns",
                columns: new[] { "TenantAccountId", "CariAccountId", "Type", "ReturnDateUtc", "Id" },
                descending: new[] { false, false, false, true, false },
                filter: "[IsDeleted] = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SalesOrders_TenantAccountId_CustomerCariAccountId_OrderDateUtc_Id",
                table: "SalesOrders");

            migrationBuilder.DropIndex(
                name: "IX_Returns_TenantAccountId_CariAccountId_Type_ReturnDateUtc_Id",
                table: "Returns");
        }
    }
}
