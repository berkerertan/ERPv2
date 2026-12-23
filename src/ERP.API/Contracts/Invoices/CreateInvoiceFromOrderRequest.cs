using ERP.Domain.Enums;

namespace ERP.API.Contracts.Invoices;

public sealed record SupplierInvoiceLineRequest(Guid OrderLineId, decimal Quantity, decimal UnitPrice, decimal DiscountRate = 0m);
public sealed record SupplierInvoiceTotals(decimal Subtotal, decimal TaxTotal, decimal GrandTotal, decimal DiscountTotal = 0m);

public sealed class CreateInvoiceFromOrderRequest
{
    public string? InvoiceNumber { get; init; }
    public InvoiceType InvoiceType { get; init; } = InvoiceType.EFatura;
    public string? TaxNumber { get; init; }
    public DateTime? IssueDate { get; init; }
    public DateTime? DueDate { get; init; }
    public string Currency { get; init; } = "TRY";
    public decimal? ExchangeRate { get; init; }
    public string? Notes { get; init; }
    public IReadOnlyList<SupplierInvoiceLineRequest>? SupplierLines { get; init; }
    public SupplierInvoiceTotals? SupplierTotals { get; init; }
}
