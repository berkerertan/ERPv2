using ERP.Domain.Common;

namespace ERP.Domain.Entities;

public sealed class FixedAsset : TenantOwnedEntity
{
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public DateOnly PurchaseDate { get; set; }
    public decimal PurchaseCost { get; set; }
    public int UsefulLifeYears { get; set; }
    public string Method { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public ICollection<FixedAssetDepreciation> Depreciations { get; set; } = [];
}

public sealed class FixedAssetDepreciation : TenantOwnedEntity
{
    public Guid FixedAssetId { get; set; }
    public int Period { get; set; }
    public decimal Amount { get; set; }
    public Guid? JournalEntryId { get; set; }
}
