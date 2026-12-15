using ERP.Domain.Common;

namespace ERP.Domain.Entities;

public sealed class ProductionRecipe : TenantOwnedEntity
{
    public string Code { get; set; } = string.Empty;
    public Guid OutputProductId { get; set; }
    public Product OutputProduct { get; set; } = null!;
    public int EstimatedMinutes { get; set; }
    public bool IsActive { get; set; }
    public ICollection<ProductionRecipeMaterial> Materials { get; set; } = [];
}

public sealed class ProductionRecipeMaterial : TenantOwnedEntity
{
    public Guid ProductionRecipeId { get; set; }
    public Guid ProductId { get; set; }
    public Product Product { get; set; } = null!;
    public decimal QuantityPerUnit { get; set; }
    public decimal UnitCost { get; set; }
    public decimal WastePercent { get; set; }
}
