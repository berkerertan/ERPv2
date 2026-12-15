using ERP.Domain.Common;

namespace ERP.Domain.Entities;

public sealed class AssetCustody : TenantOwnedEntity
{
    public Guid FixedAssetId { get; set; }
    public FixedAsset FixedAsset { get; set; } = null!;
    public Guid EmployeeId { get; set; }
    public Employee Employee { get; set; } = null!;
    public string SerialNo { get; set; } = string.Empty;
    public DateTime? ReturnedAtUtc { get; set; }
}
