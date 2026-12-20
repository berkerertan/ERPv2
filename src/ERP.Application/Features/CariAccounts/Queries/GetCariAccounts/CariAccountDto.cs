using ERP.Domain.Enums;

namespace ERP.Application.Features.CariAccounts.Queries.GetCariAccounts;

public sealed record CariAccountDto(
    Guid Id,
    string Code,
    string Name,
    string? Phone,
    CariType Type,
    decimal RiskLimit,
    int MaturityDays,
    int SupplierLeadTimeDays,
    decimal CurrentBalance,
    string? Email = null,
    string? Address = null,
    string? TaxNumber = null,
    string? TaxOffice = null,
    string? City = null,
    string? ContactPerson = null,
    string? Notes = null,
    bool IsActive = true);
