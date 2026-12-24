using ERP.Domain.Common;

namespace ERP.Domain.Entities;

public sealed class StockLot : TenantOwnedEntity
{
    public Guid ProductId { get; set; }
    public string LotNo { get; set; } = string.Empty;
    public DateOnly? ManufactureDate { get; set; }
    public DateOnly? ExpiryDate { get; set; }
}
