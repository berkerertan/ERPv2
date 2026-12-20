using ERP.Domain.Common;

namespace ERP.Domain.Entities;

public sealed class AccountingMonthLock : TenantOwnedEntity
{
    public int Year { get; set; }
    public int Month { get; set; }
    public bool IsClosed { get; set; }
    public DateTime ChangedAtUtc { get; set; }
    public string? ChangedByUserName { get; set; }
    public string Reason { get; set; } = string.Empty;
}
