using ERP.Domain.Common;
using ERP.Domain.Enums;

namespace ERP.Domain.Entities;

public sealed class CariAccount : TenantOwnedEntity
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Address { get; set; }
    public string? TaxNumber { get; set; }
    public string? TaxOffice { get; set; }
    public string? City { get; set; }
    public string? ContactPerson { get; set; }
    public string? Notes { get; set; }
    public CariType Type { get; set; }
    public bool IsActive { get; set; } = true;
    public decimal RiskLimit { get; set; }
    public int MaturityDays { get; set; }
    public int SupplierLeadTimeDays { get; set; }
    public decimal CurrentBalance { get; set; }

    public ICollection<CariDebtItem> DebtItems { get; set; } = [];
}

