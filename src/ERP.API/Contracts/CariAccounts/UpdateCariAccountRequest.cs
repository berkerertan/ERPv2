using ERP.Domain.Enums;

namespace ERP.API.Contracts.CariAccounts;

public sealed record UpdateCariAccountRequest(
    string Code,
    string Name,
    CariType Type,
    decimal RiskLimit,
    int MaturityDays,
    int SupplierLeadTimeDays = 0,
    string? Phone = null,
    string? Email = null,
    string? Address = null,
    string? TaxNumber = null,
    string? TaxOffice = null,
    string? City = null,
    string? ContactPerson = null,
    string? Notes = null);
