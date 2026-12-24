using ERP.Domain.Common;

namespace ERP.Domain.Entities;

public sealed class SalesLotReservation : TenantOwnedEntity
{
    public Guid SalesOrderId { get; set; }
    public Guid BalanceId { get; set; }
    public decimal Quantity { get; set; }
}
