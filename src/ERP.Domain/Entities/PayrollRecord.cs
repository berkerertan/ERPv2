using ERP.Domain.Common;

namespace ERP.Domain.Entities;

public sealed class PayrollRecord : TenantOwnedEntity
{
    public Guid EmployeeId { get; set; }
    public DateOnly Period { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal Deductions { get; set; }
}
