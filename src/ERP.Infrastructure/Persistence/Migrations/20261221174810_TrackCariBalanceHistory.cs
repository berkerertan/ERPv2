using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ERP.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TrackCariBalanceHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CariBalanceHistory",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TenantAccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CariAccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RecordedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    PreviousBalance = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: true),
                    Balance = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CariBalanceHistory", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CariBalanceHistory_CariAccounts_CariAccountId",
                        column: x => x.CariAccountId,
                        principalTable: "CariAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CariBalanceHistory_CariAccountId",
                table: "CariBalanceHistory",
                column: "CariAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_CariBalanceHistory_TenantAccountId_CariAccountId_RecordedAtUtc_Id",
                table: "CariBalanceHistory",
                columns: new[] { "TenantAccountId", "CariAccountId", "RecordedAtUtc", "Id" });

            migrationBuilder.Sql("""
                INSERT INTO CariBalanceHistory (TenantAccountId, CariAccountId, RecordedAtUtc, PreviousBalance, Balance)
                SELECT TenantAccountId, Id, SYSUTCDATETIME(), NULL, CurrentBalance
                FROM CariAccounts WHERE IsDeleted = 0;
                """);

            migrationBuilder.Sql("""
                EXEC(N'CREATE TRIGGER TR_CariAccounts_BalanceHistory ON CariAccounts
                AFTER INSERT, UPDATE AS
                BEGIN
                    SET NOCOUNT ON;
                    INSERT INTO CariBalanceHistory (TenantAccountId, CariAccountId, RecordedAtUtc, PreviousBalance, Balance)
                    SELECT i.TenantAccountId, i.Id, SYSUTCDATETIME(), d.CurrentBalance, i.CurrentBalance
                    FROM inserted i LEFT JOIN deleted d ON d.Id = i.Id
                    WHERE i.IsDeleted = 0 AND (d.Id IS NULL OR i.CurrentBalance <> d.CurrentBalance);
                END');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS TR_CariAccounts_BalanceHistory;");
            migrationBuilder.DropTable(
                name: "CariBalanceHistory");
        }
    }
}
