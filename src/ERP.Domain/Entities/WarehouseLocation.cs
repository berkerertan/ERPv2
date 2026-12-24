using ERP.Domain.Common;

namespace ERP.Domain.Entities;

public sealed class WarehouseLocation : TenantOwnedEntity
{
    public Guid WarehouseId { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
}
