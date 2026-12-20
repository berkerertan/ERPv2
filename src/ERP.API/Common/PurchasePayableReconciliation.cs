using ERP.Application.Common.Exceptions;
using ERP.Domain.Entities;
using ERP.Domain.Enums;
using ERP.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Common;

internal static class PurchasePayableReconciliation
{
    // The order acquires a payable at receipt cost. Replace only reconciled receipt costs with their final invoice totals.
    // Round the residual receipt value once, so fractional cents do not accumulate across partial receipts.
    public static async Task<decimal> ApplyInvoiceAsync(ErpDbContext db, Invoice invoice, CancellationToken token)
    {
        var order = await db.PurchaseOrders.Include(row => row.Items).SingleOrDefaultAsync(row =>
            row.Id == invoice.PurchaseOrderId && row.TenantAccountId == invoice.TenantAccountId &&
            row.Status == OrderStatus.Approved, token);
        if (order is null || order.SupplierCariAccountId != invoice.CariAccountId)
            throw new ConflictException("Faturanın bağlı olduğu satın alma siparişi veya tedarikçi doğrulanamadı.");
        var supplier = await db.CariAccounts.SingleOrDefaultAsync(row =>
            row.Id == order.SupplierCariAccountId && row.TenantAccountId == order.TenantAccountId, token);
        if (supplier is null) throw new ConflictException("Tedarikçi cari hesabı bulunamadı.");
        return await RecalculateAsync(db, order, supplier, token);
    }

    public static async Task<decimal> RecalculateAsync(ErpDbContext db, PurchaseOrder order, CariAccount supplier, CancellationToken token)
    {
        var invoices = await db.Invoices.AsNoTracking().Where(row =>
                row.TenantAccountId == order.TenantAccountId && row.PurchaseOrderId == order.Id &&
                row.Status == InvoiceStatus.Approved && row.PurchasePayableReconciled)
            .Select(row => new { row.PurchaseReceiptId, row.GrandTotal }).ToListAsync(token);

        var receivedRaw = order.Items.Sum(item =>
            (order.ReceiveSeparately ? item.ReceivedQuantity : item.Quantity) * item.UnitPrice);
        decimal billedRaw = 0m;
        if (invoices.Any(invoice => !invoice.PurchaseReceiptId.HasValue))
        {
            if (invoices.Count != 1) throw new ConflictException("Satın alma siparişi birden çok kez faturalanmış.");
            billedRaw = receivedRaw;
        }
        else if (invoices.Count > 0)
        {
            var receiptIds = invoices.Select(invoice => invoice.PurchaseReceiptId!.Value).ToArray();
            var orderLineIds = order.Items.Select(item => item.Id).ToArray();
            var amounts = await db.StockMovements.AsNoTracking().Where(move =>
                    move.TenantAccountId == order.TenantAccountId && move.PurchaseOrderItemId.HasValue &&
                    orderLineIds.Contains(move.PurchaseOrderItemId.Value) && move.PurchaseReceiptId.HasValue &&
                    receiptIds.Contains(move.PurchaseReceiptId.Value))
                .GroupBy(move => move.PurchaseReceiptId)
                .Select(group => new
                {
                    HasReversal = group.Any(move => move.Type == StockMovementType.Out),
                    RawValue = group.Sum(move => move.Quantity * move.UnitPrice)
                }).ToListAsync(token);
            if (amounts.Count != receiptIds.Length || amounts.Any(amount => amount.HasReversal))
                throw new ConflictException("Faturalı mal kabulü kayıtları doğrulanamadı.");
            billedRaw = amounts.Sum(amount => amount.RawValue);
        }

        if (billedRaw > receivedRaw) throw new ConflictException("Faturalı miktar teslim alınan tutarı aşıyor.");
        var expectedAdjustment = Round(receivedRaw - billedRaw) + invoices.Sum(invoice => invoice.GrandTotal) - Round(receivedRaw);
        var delta = expectedAdjustment - order.InvoiceBalanceAdjustment;
        order.InvoiceBalanceAdjustment = expectedAdjustment;
        supplier.CurrentBalance -= delta;
        return delta;
    }

    private static decimal Round(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);
}
