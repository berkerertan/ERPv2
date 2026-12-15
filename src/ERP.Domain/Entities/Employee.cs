using ERP.Domain.Common;

namespace ERP.Domain.Entities;

public sealed class Employee : TenantOwnedEntity
{
    public string EmployeeCode { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string Department { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string Status { get; set; } = "Active";
    public Guid BranchId { get; set; }
    public Branch Branch { get; set; } = null!;
}
