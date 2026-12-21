namespace ERP.Application.Common.Models;

public sealed record CariAccountExcelRow(
    int RowNumber,
    string Code,
    string Name,
    string? Phone,
    string? Type,
    string? RiskLimit,
    string? MaturityDays,
    string? Email,
    string? Address,
    string? TaxNumber,
    string? TaxOffice,
    string? City,
    string? ContactPerson,
    string? Notes,
    string? SupplierLeadTimeDays,
    string? IsActive);
