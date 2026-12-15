using ERP.Domain.Common;

namespace ERP.Domain.Entities;

public sealed class ProductionWorkOrder : TenantOwnedEntity
{
    public Guid RecipeId { get; set; }
    public ProductionRecipe Recipe { get; set; } = null!;
    public Guid WarehouseId { get; set; }
    public Warehouse Warehouse { get; set; } = null!;
    public decimal PlannedQty { get; set; }
    public string AssignedTo { get; set; } = string.Empty;
    public DateOnly PlannedDate { get; set; }
    public string? Notes { get; set; }
    public string Status { get; set; } = "Planned";
}

public sealed class ProductionBatch : TenantOwnedEntity
{
    public Guid WorkOrderId { get; set; }
    public decimal Quantity { get; set; }
    public string? ActualWasteJson { get; set; }
}
