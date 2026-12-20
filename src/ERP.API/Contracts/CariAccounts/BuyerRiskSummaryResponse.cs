namespace ERP.API.Contracts.CariAccounts;

public sealed record BuyerRiskSummaryItemDto(
    Guid CariAccountId,
    string CariAccountCode,
    string CariAccountName,
    decimal CurrentBalance,
    decimal RiskLimit,
    int MaturityDays,
    decimal OverdueAmount,
    int MaxOverdueDays,
    decimal RiskUsageRate,
    string Severity,
    string? Phone,
    int Type,
    int SupplierLeadTimeDays,
    string? Email,
    string? Address,
    string? TaxNumber,
    string? TaxOffice,
    string? City,
    string? ContactPerson,
    string? Notes,
    bool IsActive);

public sealed record BuyerRiskSummaryResponse(
    int TotalBuyerCount,
    int RiskyBuyerCount,
    int CriticalBuyerCount,
    decimal TotalCurrentBalance,
    decimal TotalOverdueAmount,
    IReadOnlyList<BuyerRiskSummaryItemDto> Items,
    int FilteredBuyerCount,
    int Page,
    bool HasMore);
