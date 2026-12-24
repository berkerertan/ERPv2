using System.Data;
using System.Security.Claims;
using ERP.API.Common;
using ERP.Application.Abstractions.Auditing;
using ERP.Application.Abstractions.Persistence;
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
public sealed class PurchaseReceiptsController(ErpDbContext db, IBusinessActivityService activity, IStockMovementRepository stock) : ControllerBase
{
    private const string ReceiveAction = "RECEIVE";
    private const string ReverseAction = "REVERSE";

    public sealed record ReceiptLine(Guid OrderLineId, decimal Quantity, Guid? LotId = null, Guid? LocationId = null);
    public sealed record ReceiptRequest(Guid RequestId, IReadOnlyList<ReceiptLine> Lines);
    public sealed record PostedReceiptLine(Guid OrderLineId, Guid ProductId, decimal Quantity, decimal UnitPrice,
        string? LotNo, string? LocationCode);
    public sealed record ReceiptInvoiceReference(Guid Id, string InvoiceNumber, InvoiceType InvoiceType);
    public sealed record PostedReceipt(Guid Id, DateTime ReceivedAtUtc, DateTime? ReversedAtUtc,
        IReadOnlyList<PostedReceiptLine> Lines, string? ReceivedByUserName, string? ReversedByUserName,
        ReceiptInvoiceReference? Invoice)
    {
        public string? InvoiceNumber => Invoice?.InvoiceNumber;
    }

    [HttpGet]
    public async Task<IActionResult> Get(Guid orderId, CancellationToken token)
    {
        var order = await db.PurchaseOrders.AsNoTracking().Include(x => x.Items)
            .SingleOrDefaultAsync(x => x.Id == orderId, token);
        if (order is null) return NotFound();

        var history = new List<PostedReceipt>();
        ReceiptInvoiceReference? orderInvoice = null;
        if (order.ReceiveSeparately)
        {
            var movements = await (from line in db.PurchaseOrderItems
                                   join movement in db.StockMovements on (Guid?)line.Id equals movement.PurchaseOrderItemId
                                   join lot in db.StockLots.Where(x => x.TenantAccountId == order.TenantAccountId)
                                       on movement.StockLotId equals (Guid?)lot.Id into lots
                                   from lot in lots.DefaultIfEmpty()
                                   join location in db.WarehouseLocations.Where(x => x.TenantAccountId == order.TenantAccountId)
                                       on movement.WarehouseLocationId equals (Guid?)location.Id into locations
                                   from location in locations.DefaultIfEmpty()
                                   where line.PurchaseOrderId == orderId && movement.TenantAccountId == order.TenantAccountId
                                       && movement.PurchaseReceiptId.HasValue
                                   select new
                                   {
                                       ReceiptId = movement.PurchaseReceiptId!.Value,
                                       movement.Type,
                                       movement.MovementDateUtc,
                                       Line = new PostedReceiptLine(line.Id, movement.ProductId, movement.Quantity, movement.UnitPrice,
                                           lot.LotNo, location.Code)
                                   }).ToListAsync(token);
            var reversals = movements.Where(row => row.Type == StockMovementType.Out)
                .GroupBy(row => row.ReceiptId)
                .ToDictionary(group => group.Key, group => DateTime.SpecifyKind(group.Min(row => row.MovementDateUtc), DateTimeKind.Utc));
            var prefix = ReceiptAuditPrefix(orderId);
            var auditRows = await db.SystemActivityLogs.AsNoTracking()
                .Where(row => row.TenantAccountId == order.TenantAccountId && row.Path.StartsWith(prefix) &&
                    (row.HttpMethod == ReceiveAction || row.HttpMethod == ReverseAction))
                .Select(row => new { row.Path, row.HttpMethod, row.UserName, row.OccurredAtUtc })
                .ToListAsync(token);
            var actors = auditRows.GroupBy(row => (row.Path, row.HttpMethod)).ToDictionary(
                group => group.Key, group => group.OrderByDescending(row => row.OccurredAtUtc).First().UserName);
            var invoices = await db.Invoices.AsNoTracking().Where(invoice =>
                    invoice.PurchaseOrderId == orderId && invoice.TenantAccountId == order.TenantAccountId &&
                    invoice.Status != InvoiceStatus.Cancelled)
                .Select(invoice => new
                {
                    invoice.PurchaseReceiptId,
                    Reference = new ReceiptInvoiceReference(invoice.Id, invoice.InvoiceNumber, invoice.InvoiceType)
                }).ToListAsync(token);
            orderInvoice = invoices.SingleOrDefault(invoice => !invoice.PurchaseReceiptId.HasValue)?.Reference;
            var receiptInvoices = invoices.Where(invoice => invoice.PurchaseReceiptId.HasValue)
                .ToDictionary(invoice => invoice.PurchaseReceiptId!.Value, invoice => invoice.Reference);
            history = movements.Where(row => row.Type == StockMovementType.In).GroupBy(row => row.ReceiptId)
                .Select(group => new PostedReceipt(group.Key, DateTime.SpecifyKind(group.Min(row => row.MovementDateUtc), DateTimeKind.Utc),
                    reversals.TryGetValue(group.Key, out var reversedAt) ? reversedAt : null,
                    group.Select(row => row.Line).OrderBy(line => line.OrderLineId).ToList(),
                    actors.GetValueOrDefault((prefix + group.Key, ReceiveAction)),
                    actors.GetValueOrDefault((prefix + group.Key, ReverseAction)),
                    receiptInvoices.GetValueOrDefault(group.Key)))
                .OrderByDescending(receipt => receipt.ReceivedAtUtc)
                .ThenBy(receipt => receipt.Id)
                .ToList();
        }

        var receivedByLine = history.Where(receipt => !receipt.ReversedAtUtc.HasValue).SelectMany(receipt => receipt.Lines)
            .GroupBy(line => line.OrderLineId)
            .ToDictionary(lines => lines.Key, lines => lines.Sum(line => line.Quantity));

        var productIds = order.Items.Where(i => i.ReceivedQuantity < i.Quantity).Select(i => i.ProductId).ToArray();
        var availableLots = await db.StockLots.AsNoTracking().Where(lot => lot.TenantAccountId == order.TenantAccountId &&
            productIds.Contains(lot.ProductId)).OrderBy(lot => lot.ExpiryDate).ThenBy(lot => lot.LotNo)
            .Select(lot => new { lot.Id, lot.ProductId, lot.LotNo, lot.ExpiryDate }).ToListAsync(token);
        var availableLocations = await db.WarehouseLocations.AsNoTracking().Where(location =>
            location.TenantAccountId == order.TenantAccountId && location.WarehouseId == order.WarehouseId && location.IsActive)
            .OrderBy(location => location.Code).Select(location => new { location.Id, location.Code, location.Name }).ToListAsync(token);
        return Ok(new
        {
            lots = availableLots,
            locations = availableLocations,
            order.ReceiveSeparately,
            orderInvoice,
            orderInvoiceNumber = orderInvoice?.InvoiceNumber,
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
            request.Lines.Any(line => line is null || line.Quantity <= 0 || decimal.Round(line.Quantity, 3) != line.Quantity ||
                line.LotId.HasValue != line.LocationId.HasValue) ||
            request.Lines.DistinctBy(line => line.OrderLineId).Count() != request.Lines.Count)
            return BadRequest("Her satır için pozitif miktar girin. Lot ve raf birlikte seçilmelidir.");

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
                .Where(x => x.TenantAccountId == order.TenantAccountId && x.PurchaseReceiptId == request.RequestId &&
                    x.Type == StockMovementType.In)
                .ToListAsync(token);
            if (prior.Count > 0)
            {
                if (prior.Count != request.Lines.Count || !request.Lines.All(line =>
                    prior.Any(move => move.PurchaseOrderItemId == line.OrderLineId && move.Quantity == line.Quantity &&
                        move.StockLotId == line.LotId && move.WarehouseLocationId == line.LocationId)))
                    return Conflict("İşlem kimliği başka bir mal kabulünde kullanılmış.");
                return Ok(request.RequestId);
            }

            if (request.Lines.Any(line =>
                line.Quantity > items[line.OrderLineId].Quantity - items[line.OrderLineId].ReceivedQuantity))
                return Conflict("Mal kabul miktarı kalan sipariş miktarını aşıyor.");

            var routed = request.Lines.Where(line => line.LotId.HasValue).ToList();
            if (routed.Count > 0)
            {
                var lotIds = routed.Select(line => line.LotId!.Value).Distinct().ToArray();
                var shelfIds = routed.Select(line => line.LocationId!.Value).Distinct().ToArray();
                var lots = await db.StockLots.AsNoTracking().Where(lot => lot.TenantAccountId == order.TenantAccountId &&
                    lotIds.Contains(lot.Id)).ToDictionaryAsync(lot => lot.Id, token);
                var shelves = await db.WarehouseLocations.Where(shelf => shelf.TenantAccountId == order.TenantAccountId &&
                    shelf.WarehouseId == order.WarehouseId && shelf.IsActive && shelfIds.Contains(shelf.Id)).CountAsync(token);
                var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3));
                if (shelves != shelfIds.Length || routed.Any(line => !lots.TryGetValue(line.LotId!.Value, out var lot) ||
                    lot.ProductId != items[line.OrderLineId].ProductId || lot.ExpiryDate < today || lot.ManufactureDate > today))
                    return Conflict("Ürüne ve depoya uygun, geçerli bir lot ve raf seçin.");

                var balances = await LoadBalances(order, lotIds, shelfIds, token);
                foreach (var group in routed.GroupBy(line => (line.LotId!.Value, line.LocationId!.Value)))
                {
                    if (!balances.TryGetValue(group.Key, out var balance))
                    {
                        balance = new WarehouseLotBalance { TenantAccountId = order.TenantAccountId,
                            StockLotId = group.Key.Item1, WarehouseLocationId = group.Key.Item2 };
                        db.WarehouseLotBalances.Add(balance);
                    }
                    balance.Quantity += group.Sum(line => line.Quantity);
                    balance.UpdatedAtUtc = DateTime.UtcNow;
                }
            }

            var supplier = await db.CariAccounts.SingleOrDefaultAsync(x =>
                x.Id == order.SupplierCariAccountId && x.TenantAccountId == order.TenantAccountId, token);
            if (supplier is null) return Conflict("Tedarikçi cari hesabı bulunamadı.");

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
                    StockLotId = line.LotId,
                    WarehouseLocationId = line.LocationId,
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
            await PurchasePayableReconciliation.RecalculateAsync(db, order, supplier, token);
            await LogReceipt(order, request.RequestId, ReceiveAction, "Mal kabulü kaydedildi.", token);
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

    [HttpPost("{receiptId:guid}/reverse")]
    public async Task<IActionResult> Reverse(Guid orderId, Guid receiptId, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        try
        {
            var order = await db.PurchaseOrders.Include(x => x.Items).SingleOrDefaultAsync(x => x.Id == orderId, token);
            if (order is null) return NotFound();

            var items = order.Items.ToDictionary(item => item.Id);
            var itemIds = items.Keys.ToArray();
            var movements = await db.StockMovements.AsNoTracking().Where(move =>
                move.TenantAccountId == order.TenantAccountId && move.PurchaseReceiptId == receiptId &&
                move.PurchaseOrderItemId.HasValue && itemIds.Contains(move.PurchaseOrderItemId.Value)).ToListAsync(token);
            var received = movements.Where(move => move.Type == StockMovementType.In).ToList();
            if (received.Count == 0) return NotFound();
            if (movements.Any(move => move.Type == StockMovementType.Out)) return NoContent();
            if (await db.Invoices.AnyAsync(invoice => invoice.PurchaseOrderId == orderId &&
                invoice.TenantAccountId == order.TenantAccountId && invoice.Status != InvoiceStatus.Cancelled &&
                (invoice.PurchaseReceiptId == null || invoice.PurchaseReceiptId == receiptId), token))
                return Conflict("Faturaya bağlı mal kabulü geri alınamaz.");

            var productIds = received.Select(move => move.ProductId).Distinct().ToArray();
            var physical = await db.StockMovements.Where(m => m.TenantAccountId == order.TenantAccountId &&
                    m.WarehouseId == order.WarehouseId && productIds.Contains(m.ProductId))
                .GroupBy(m => m.ProductId).Select(g => new { ProductId = g.Key,
                    Quantity = g.Sum(m => m.Type == StockMovementType.In ? m.Quantity : -m.Quantity) })
                .ToDictionaryAsync(x => x.ProductId, x => x.Quantity, token);
            if (received.GroupBy(m => m.ProductId).Any(g => g.Sum(m => m.Quantity) > physical.GetValueOrDefault(g.Key)))
                return Conflict("Mal kabulünü geri almak için depoda yeterli stok yok.");

            foreach (var group in received.Where(move => !move.StockLotId.HasValue).GroupBy(move => move.ProductId))
            {
                var available = await stock.GetAvailableQuantityAsync(order.WarehouseId, group.Key, null, token);
                if (available < group.Sum(move => move.Quantity))
                    return Conflict("Mal kabulünü geri almak için yeterli ayrılmamış stok yok.");
            }
            var routed = received.Where(move => move.StockLotId.HasValue).ToList();
            if (routed.Count > 0)
            {
                var balances = await LoadBalances(order, routed.Select(m => m.StockLotId!.Value).Distinct().ToArray(),
                    routed.Select(m => m.WarehouseLocationId!.Value).Distinct().ToArray(), token);
                var balanceIds = balances.Values.Select(b => b.Id).ToArray();
                var reserved = await db.SalesLotReservations.Where(r => balanceIds.Contains(r.BalanceId) &&
                        r.TenantAccountId == order.TenantAccountId)
                    .GroupBy(r => r.BalanceId).Select(g => new { Id = g.Key, Quantity = g.Sum(r => r.Quantity) })
                    .ToDictionaryAsync(x => x.Id, x => x.Quantity, token);
                foreach (var group in routed.GroupBy(m => (m.StockLotId!.Value, m.WarehouseLocationId!.Value)))
                {
                    if (!balances.TryGetValue(group.Key, out var balance))
                        return Conflict("Mal kabulünün raf kaydı bulunamadı.");
                    var quantity = group.Sum(m => m.Quantity);
                    if (balance.Quantity - reserved.GetValueOrDefault(balance.Id) < quantity)
                        return Conflict("Lot miktarı ayrılmış, taşınmış veya tüketilmiş. Mal kabulü geri alınamaz.");
                    balance.Quantity -= quantity;
                    balance.UpdatedAtUtc = DateTime.UtcNow;
                }
            }

            var supplier = await db.CariAccounts.SingleOrDefaultAsync(x =>
                x.Id == order.SupplierCariAccountId && x.TenantAccountId == order.TenantAccountId, token);
            if (supplier is null) return Conflict("Tedarikçi cari hesabı bulunamadı.");

            var previousValue = ReceivedValue(order);
            var now = DateTime.UtcNow;
            foreach (var move in received)
            {
                items[move.PurchaseOrderItemId!.Value].ReceivedQuantity -= move.Quantity;
                db.StockMovements.Add(new StockMovement
                {
                    TenantAccountId = order.TenantAccountId,
                    PurchaseOrderItemId = move.PurchaseOrderItemId,
                    PurchaseReceiptId = receiptId,
                    StockLotId = move.StockLotId,
                    WarehouseLocationId = move.WarehouseLocationId,
                    WarehouseId = order.WarehouseId,
                    ProductId = move.ProductId,
                    Type = StockMovementType.Out,
                    Reason = StockMovementReason.PurchaseReceiptReversal,
                    Quantity = move.Quantity,
                    UnitPrice = move.UnitPrice,
                    ReferenceNo = order.OrderNo,
                    MovementDateUtc = now
                });
            }

            supplier.CurrentBalance += previousValue - ReceivedValue(order);
            await db.SaveChangesAsync(token);
            await PurchasePayableReconciliation.RecalculateAsync(db, order, supplier, token);
            await LogReceipt(order, receiptId, ReverseAction, "Mal kabulü geri alındı.", token);
            await transaction.CommitAsync(token);
            return NoContent();
        }
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 })
        {
            return Conflict("Sipariş aynı anda güncellendi. Mal kabulünü geri almayı yeniden deneyin.");
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private Task<Dictionary<(Guid LotId, Guid LocationId), WarehouseLotBalance>> LoadBalances(
        PurchaseOrder order, Guid[] lotIds, Guid[] shelfIds, CancellationToken token) =>
        db.WarehouseLotBalances.Where(b => b.TenantAccountId == order.TenantAccountId &&
                shelfIds.Contains(b.WarehouseLocationId) && lotIds.Contains(b.StockLotId))
            .ToDictionaryAsync(b => (b.StockLotId, b.WarehouseLocationId), token);

    private Task LogReceipt(PurchaseOrder order, Guid receiptId, string action, string description, CancellationToken token)
    {
        var userId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? (Guid?)id : null;
        return activity.LogAsync(new BusinessActivityLogEntry(order.TenantAccountId, userId,
            User.Identity?.Name, action, ReceiptAuditPrefix(order.Id) + receiptId, $"{order.OrderNo}: {description}"), token);
    }

    private static string ReceiptAuditPrefix(Guid orderId) => $"/purchase-orders/{orderId}/receipts/";

    private static decimal ReceivedValue(PurchaseOrder order) =>
        decimal.Round(order.Items.Sum(item => item.ReceivedQuantity * item.UnitPrice), 2, MidpointRounding.AwayFromZero);
}
