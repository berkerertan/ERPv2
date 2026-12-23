using ERP.Domain.Common;

namespace ERP.Domain.Entities;

public sealed class CariOpenItemSettlement : TenantOwnedEntity
{
    public Guid OpenItemId { get; set; }
    public Guid FinanceMovementId { get; set; }
    public Guid? JournalEntryId { get; set; }
    public decimal Amount { get; set; }
    public decimal BookedTryAmount { get; set; }
    public decimal SettlementTryAmount { get; set; }
}
