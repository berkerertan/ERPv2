using System.Data;
using ERP.API.Common;
using ERP.Domain.Entities;
using ERP.Domain.Enums;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/sales-orders/{orderId:guid}/shipments")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class SalesShipmentsController(ErpDbContext db) : ControllerBase
{
    public sealed record ShipmentLine(Guid OrderLineId, decimal Quantity, Guid? SourceMovementId = null);
    public sealed record Dispatch(Guid RequestId, List<ShipmentLine> Lines);
    private sealed record Source(Guid OrderLineId, Guid MovementId, string? LotNo, string? LocationCode,
        DateOnly? ExpiryDate, decimal Quantity);

    [HttpGet("documents")]
    public async Task<IActionResult> Documents(Guid orderId, CancellationToken token)
    {
        if (!await db.SalesOrders.AnyAsync(o => o.Id == orderId, token)) return NotFound();
        var lineIds = db.SalesOrderItems.Where(l => l.SalesOrderId == orderId).Select(l => (Guid?)l.Id);
        var invoices = db.Invoices.Where(i => i.SalesOrderId == orderId && i.Status != InvoiceStatus.Cancelled);
        var documents = await db.Waybills.AsNoTracking().Where(w => w.Items.Any(i => lineIds.Contains(i.SalesOrderItemId)) &&
                (w.Status == WaybillStatus.Shipped || w.Status == WaybillStatus.Delivered))
            .OrderByDescending(w => w.ShipDateUtc).ThenBy(w => w.Id).Select(w => new
            {
                w.Id, w.WaybillNo, w.ShipDateUtc,
                delivered = w.Status == WaybillStatus.Delivered,
                lines = w.Items.Select(item => new
                {
                    item.Id, item.ProductId, item.Quantity, item.SalesOrderItemId, item.SourceMovementId,
                    returned = db.ReturnItems.Where(r => r.WaybillItemId == item.Id).Sum(r => (decimal?)r.Quantity) ?? 0m,
                    receipts = db.ReturnItems.Where(r => r.WaybillItemId == item.Id).Select(r => new
                    {
                        r.ReturnId, r.Quantity,
                        invoiceId = db.Invoices.Where(i => i.ReturnId == r.ReturnId && i.Status != InvoiceStatus.Cancelled)
                            .Select(i => (Guid?)i.Id).FirstOrDefault()
                    }).ToList()
                }).ToList(),
                invoiceId = invoices.Where(i => i.WaybillId == w.Id || i.WaybillId == null).Select(i => (Guid?)i.Id).FirstOrDefault()
            }).ToListAsync(token);
        return Ok(documents);
    }

    [HttpGet]
    public async Task<IActionResult> Get(Guid orderId, CancellationToken token)
    {
        var order = await db.SalesOrders.AsNoTracking().Include(o => o.Items).SingleOrDefaultAsync(o => o.Id == orderId, token);
        if (order is null) return NotFound();
        var shipments = await ShipmentLines(orderId).ToListAsync(token);
        var shipped = shipments.GroupBy(s => s.OrderLineId).ToDictionary(g => g.Key, g => g.Sum(s => s.Quantity));
        var sources = await LoadSources(order, shipments, token);
        return Ok(order.Items.Select(i => new
        {
            orderLineId = i.Id, i.ProductId, i.UnitPrice, ordered = i.Quantity,
            sources = sources[i.Id],
            shipped = shipped.GetValueOrDefault(i.Id), remaining = i.Quantity - shipped.GetValueOrDefault(i.Id)
        }));
    }

    [HttpPost]
    public async Task<IActionResult> Ship(Guid orderId, Dispatch request, CancellationToken token)
    {
        if (request.RequestId == Guid.Empty || request.Lines is not { Count: > 0 } ||
            request.Lines.Any(l => l is null || l.Quantity <= 0 || decimal.Round(l.Quantity, 4) != l.Quantity) ||
            request.Lines.DistinctBy(l => (l.OrderLineId, l.SourceMovementId)).Count() != request.Lines.Count ||
            request.Lines.GroupBy(l => l.OrderLineId).Any(g => g.Count() > 1 && g.Any(l => l.SourceMovementId == null)))
            return BadRequest("Her sipariş satırı için pozitif bir sevk miktarı ve işlem kimliği gereklidir.");

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await db.SalesOrders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.StockReserved, o => o.StockReserved), token);
        var order = await db.SalesOrders.Include(o => o.Items).SingleOrDefaultAsync(o => o.Id == orderId, token);
        if (order is null) return NotFound();
        if (order.Status != OrderStatus.Approved) return Conflict("Sevkiyat için onaylı bir sipariş seçin.");
        var items = order.Items.ToDictionary(i => i.Id);
        if (request.Lines.Any(l => !items.ContainsKey(l.OrderLineId))) return BadRequest("Satır bu siparişe ait değil.");

        var prior = await db.Waybills.AsNoTracking().Include(w => w.Items).SingleOrDefaultAsync(w => w.Id == request.RequestId, token);
        if (prior is not null)
        {
            var matches = prior.Items.All(i => request.Lines.Any(l => l.OrderLineId == i.SalesOrderItemId &&
                (l.SourceMovementId == null || l.SourceMovementId == i.SourceMovementId))) &&
                request.Lines.All(l => prior.Items.Where(i => i.SalesOrderItemId == l.OrderLineId &&
                    (l.SourceMovementId == null || l.SourceMovementId == i.SourceMovementId)).Sum(i => i.Quantity) == l.Quantity);
            if (prior.Status == WaybillStatus.Cancelled || !matches)
                return Conflict("İşlem kimliği başka bir sevkiyat için kullanılmış.");
            return Ok(prior.Id);
        }

        var shipments = await ShipmentLines(orderId).ToListAsync(token);
        var shipped = shipments.GroupBy(l => l.OrderLineId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var sources = await LoadSources(order, shipments, token);
        var waybill = new Waybill
        {
            Id = request.RequestId, WaybillNo = $"SVK-{request.RequestId:N}", Status = WaybillStatus.Shipped,
            ShipDateUtc = DateTime.UtcNow, WarehouseId = order.WarehouseId, CariAccountId = order.CustomerCariAccountId
        };
        foreach (var line in request.Lines)
        {
            var item = items[line.OrderLineId];
            if (line.Quantity > item.Quantity - shipped.GetValueOrDefault(item.Id))
                return Conflict("Sevk miktarı sipariş satırının kalan miktarını aşıyor.");
            shipped[item.Id] = shipped.GetValueOrDefault(item.Id) + line.Quantity;
            var remaining = line.Quantity;
            // Existing approved orders predate the source links. Their original shipment contract remains usable.
            if (!sources.Contains(item.Id) && line.SourceMovementId == null)
            {
                waybill.Items.Add(CreateLine(item, null, remaining));
                continue;
            }
            foreach (var source in sources[item.Id])
            {
                if (line.SourceMovementId.HasValue && source.MovementId != line.SourceMovementId) continue;
                if (source.ExpiryDate < DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3))) continue;
                var quantity = Math.Min(remaining, source.Quantity);
                if (quantity <= 0) continue;
                waybill.Items.Add(CreateLine(item, source.MovementId, quantity));
                remaining -= quantity;
                if (remaining == 0) break;
            }
            if (remaining > 0) return Conflict("Seçilen lotun sevk edilebilir miktarı yetersiz veya son kullanma tarihi geçmiş.");
        }
        db.Waybills.Add(waybill);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Created($"/api/waybills/{waybill.Id}", waybill.Id);
    }

    private static WaybillItem CreateLine(SalesOrderItem item, Guid? source, decimal quantity) => new()
    {
        SalesOrderItemId = item.Id, ProductId = item.ProductId, UnitPrice = item.UnitPrice,
        Quantity = quantity, SourceMovementId = source
    };

    private async Task<ILookup<Guid, Source>> LoadSources(SalesOrder order, List<ShipmentLine> shipped, CancellationToken token)
    {
        var ids = order.Items.Select(i => (Guid?)i.Id).ToArray();
        var rows = await (from movement in db.StockMovements.AsNoTracking()
            where ids.Contains(movement.SalesOrderItemId) && movement.TenantAccountId == order.TenantAccountId &&
                movement.WarehouseId == order.WarehouseId && movement.Reason == StockMovementReason.SalesApproval
            join lot in db.StockLots.Where(l => l.TenantAccountId == order.TenantAccountId)
                on movement.StockLotId equals (Guid?)lot.Id into lots
            from lot in lots.DefaultIfEmpty()
            join location in db.WarehouseLocations.Where(l => l.TenantAccountId == order.TenantAccountId && l.WarehouseId == order.WarehouseId)
                on movement.WarehouseLocationId equals (Guid?)location.Id into locations
            from location in locations.DefaultIfEmpty()
            select new Source(movement.SalesOrderItemId!.Value, movement.Id, lot.LotNo, location.Code, lot.ExpiryDate, movement.Quantity))
            .ToListAsync(token);
        var used = shipped.Where(x => x.SourceMovementId.HasValue)
            .GroupBy(x => x.SourceMovementId!.Value).ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));
        return rows.OrderBy(x => x.ExpiryDate ?? DateOnly.MaxValue).ThenBy(x => x.LotNo).ThenBy(x => x.MovementId)
            .Select(x => x with { Quantity = x.Quantity - used.GetValueOrDefault(x.MovementId) }).ToLookup(x => x.OrderLineId);
    }

    private IQueryable<ShipmentLine> ShipmentLines(Guid orderId) =>
        from item in db.WaybillItems
        join waybill in db.Waybills on item.WaybillId equals waybill.Id
        join line in db.SalesOrderItems on item.SalesOrderItemId equals (Guid?)line.Id
        where line.SalesOrderId == orderId && (waybill.Status == WaybillStatus.Shipped || waybill.Status == WaybillStatus.Delivered)
        select new ShipmentLine(line.Id, item.Quantity, item.SourceMovementId);
}
