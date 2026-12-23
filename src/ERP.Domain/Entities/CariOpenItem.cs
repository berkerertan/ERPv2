using ERP.Domain.Common;
using ERP.Domain.Enums;

namespace ERP.Domain.Entities;

public sealed class CariOpenItem : TenantOwnedEntity
{
    public Guid CariAccountId { get; set; }
    public Guid? InvoiceId { get; set; }
    public FinanceMovementType SettlementType { get; set; }
    public string DocumentNo { get; set; } = string.Empty;
    public DateOnly DocumentDate { get; set; }
    public DateOnly DueDate { get; set; }
    public string Currency { get; set; } = "TRY";
    public decimal OriginalAmount { get; set; }
    public decimal ExchangeRate { get; set; }
    public decimal TryAmount { get; set; }
    public decimal SettledAmount { get; set; }
}
