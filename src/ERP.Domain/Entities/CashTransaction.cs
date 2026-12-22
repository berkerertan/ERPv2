using ERP.Domain.Common;
using ERP.Domain.Enums;

namespace ERP.Domain.Entities;

public sealed class CashTransaction : TenantOwnedEntity
{
    public Guid CashAccountId { get; set; }
    public Guid? CariAccountId { get; set; }
    public Guid? FinanceMovementId { get; set; }
    public Guid? TreasuryTransferId { get; set; }
    public decimal? TreasuryExchangeRate { get; set; }
    public string? TreasurySourceCurrency { get; set; }
    public string? TreasuryTargetCurrency { get; set; }
    public bool IsReconciliationLink { get; set; }
    public CashTransactionType Type { get; set; }
    public decimal Amount { get; set; }
    public DateTime TransactionDateUtc { get; set; } = DateTime.UtcNow;
    public string? Description { get; set; }
    public string? ReferenceNo { get; set; }
}

