using ERP.Domain.Common;

namespace ERP.Domain.Entities;

public sealed class CariBalanceHistory : ITenantOwnedEntity
{
    public long Id { get; set; }
    public Guid TenantAccountId { get; set; }
    public Guid CariAccountId { get; set; }
    public DateTime RecordedAtUtc { get; set; }
    public decimal? PreviousBalance { get; set; }
    public decimal Balance { get; set; }
}
