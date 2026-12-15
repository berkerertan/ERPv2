using ERP.Domain.Common;

namespace ERP.Domain.Entities;

public sealed class EmployeeLeaveEntry : TenantOwnedEntity
{
    public Guid EmployeeId { get; set; }
    public int? GrantYear { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public decimal Days { get; set; }
    public string Status { get; set; } = "Pending";
}
