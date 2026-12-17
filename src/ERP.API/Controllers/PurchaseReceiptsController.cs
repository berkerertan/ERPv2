using System.Data;
using ERP.API.Common;
using ERP.Domain.Entities;
using ERP.Domain.Enums;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/purchase-orders/{orderId:guid}/receipts")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class PurchaseReceiptsController(ErpDbContext db) : ControllerBase
{
    public sealed record ReceiptLine(Guid OrderLineId, decimal Quantity);
    public sealed record ReceiptRequest(Guid RequestId, IReadOnlyList<ReceiptLine> Lines);
    public sealed record PostedReceiptLine(Guid OrderLineId, Guid ProductId, decimal Quantity, decimal UnitPrice);
    public sealed record PostedReceipt(Guid Id, DateTime ReceivedAtUtc, IReadOnlyList<PostedReceiptLine> Lines);

    [HttpGet]
    public async Task<IActionResult> Get(Guid orderId, CancellationToken token)
    {
        var order = await db.PurchaseOrders.AsNoTracking().Include(x => x.Items)
            .SingleOrDefaultAsync(x => x.Id == orderId, token);
        if (order is null) return NotFound();

        var history = new List<PostedReceipt>();
        if (order.ReceiveSeparately)
        {
            var movements = await (from line in db.PurchaseOrderItems
                                   join movement in db.StockMovements on (Guid?)line.Id equals movement.PurchaseOrderItemId
                                   where line.PurchaseOrderId == orderId && movement.TenantAccountId == order.TenantAccountId
                                       && movement.PurchaseReceiptId.HasValue
                                   select new
                                   {
                                       ReceiptId = movement.PurchaseReceiptId!.Value,
                                       movement.MovementDateUtc,
                                       Line = new PostedReceiptLine(line.Id, movement.ProductId, movement.Quantity, movement.UnitPrice)
                                   }).ToListAsync(token);
            history = movements.GroupBy(row => row.ReceiptId)
                .Select(group => new PostedReceipt(group.Key, DateTime.SpecifyKind(group.Min(row => row.MovementDateUtc), DateTimeKind.Utc),
                    group.Select(row => row.Line).OrderBy(line => line.OrderLineId).ToList()))
                .OrderByDescending(receipt => receipt.ReceivedAtUtc)
                .ThenBy(receipt => receipt.Id)
                .ToList();
        }

        var receivedByLine = history.SelectMany(receipt => receipt.Lines)
            .GroupBy(line => line.OrderLineId)
            .ToDictionary(lines => lines.Key, lines => lines.Sum(line => line.Quantity));

        return Ok(new
        {
            order.ReceiveSeparately,
            history,
            lines = order.Items.Select(item => new
            {
                orderLineId = item.Id,
                item.ProductId,
                ordered = item.Quantity,
                received = order.Status == OrderStatus.Approved && !order.ReceiveSeparately
                    ? item.Quantity : receivedByLine.GetValueOrDefault(item.Id)
            })
        });
    }

    [HttpPost]
    public async Task<IActionResult> Receive(Guid orderId, ReceiptRequest request, CancellationToken token)
    {
        if (request.RequestId == Guid.Empty || request.Lines is not { Count: > 0 } ||
            request.Lines.Any(line => line is null || line.Quantity <= 0 || decimal.Round(line.Quantity, 3) != line.Quantity) ||
            request.Lines.DistinctBy(line => line.OrderLineId).Count() != request.Lines.Count)
            return BadRequest("Her sipariş satırı için pozitif miktar ve bir işlem kimliği gereklidir.");

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        try
        {
            var order = await db.PurchaseOrders.Include(x => x.Items).SingleOrDefaultAsync(x => x.Id == orderId, token);
            if (order is null) return NotFound();
            if (order.Status != OrderStatus.Approved || !order.ReceiveSeparately)
                return Conflict("Mal kabulü için ayrı teslimatla onaylanmış bir sipariş seçin.");

            var items = order.Items.ToDictionary(x => x.Id);
            if (request.Lines.Any(line => !items.ContainsKey(line.OrderLineId)))
                return BadRequest("Mal kabulü satırları bu siparişe ait olmalıdır.");

            var prior = await db.StockMovements.AsNoTracking()
                .Where(x => x.TenantAccountId == order.TenantAccountId && x.PurchaseReceiptId == request.RequestId)
                .ToListAsync(token);
            if (prior.Count > 0)
            {
                if (prior.Count != request.Lines.Count || !request.Lines.All(line =>
                    prior.Any(move => move.PurchaseOrderItemId == line.OrderLineId && move.Quantity == line.Quantity)))
                    return Conflict("İşlem kimliği başka bir mal kabulünde kullanılmış.");
                return Ok(request.RequestId);
            }

            if (request.Lines.Any(line =>
                line.Quantity > items[line.OrderLineId].Quantity - items[line.OrderLineId].ReceivedQuantity))
                return Conflict("Mal kabul miktarı kalan sipariş miktarını aşıyor.");

            var supplier = await db.CariAccounts.SingleOrDefaultAsync(x =>
                x.Id == order.SupplierCariAccountId && x.TenantAccountId == order.TenantAccountId, token);
            if (supplier is null) return Conflict("Tedarikçi cari hesabı bulunamadı.");

            static decimal ReceivedValue(PurchaseOrder order) =>
                decimal.Round(order.Items.Sum(item => item.ReceivedQuantity * item.UnitPrice), 2, MidpointRounding.AwayFromZero);

            var previousValue = ReceivedValue(order);
            var now = DateTime.UtcNow;
            foreach (var line in request.Lines)
            {
                var item = items[line.OrderLineId];
                item.ReceivedQuantity += line.Quantity;
                db.StockMovements.Add(new StockMovement
                {
                    TenantAccountId = order.TenantAccountId,
                    PurchaseOrderItemId = item.Id,
                    PurchaseReceiptId = request.RequestId,
                    WarehouseId = order.WarehouseId,
                    ProductId = item.ProductId,
                    Type = StockMovementType.In,
                    Reason = StockMovementReason.PurchaseApproval,
                    Quantity = line.Quantity,
                    UnitPrice = item.UnitPrice,
                    ReferenceNo = order.OrderNo,
                    MovementDateUtc = now
                });
            }

            supplier.CurrentBalance -= ReceivedValue(order) - previousValue;
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return Ok(request.RequestId);
        }
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 })
        {
            return Conflict("Sipariş aynı anda güncellendi. Mal kabulünü yeniden deneyin.");
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }
}
