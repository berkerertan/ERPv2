using ERP.Domain.Common;

namespace ERP.Domain.Entities;

public sealed class WarehouseLotBalance : TenantOwnedEntity
{
    public Guid WarehouseLocationId { get; set; }
    public Guid StockLotId { get; set; }
    public decimal Quantity { get; set; }
}
