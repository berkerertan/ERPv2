using ERP.Domain.Common;

namespace ERP.Domain.Entities;

public sealed class ExchangeRate : TenantOwnedEntity
{
    public DateOnly RateDate { get; set; }
    public string SourceCurrency { get; set; } = string.Empty;
    public string TargetCurrency { get; set; } = string.Empty;
    public decimal Rate { get; set; }
}
