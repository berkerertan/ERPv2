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
    public sealed record ShipmentLine(Guid OrderLineId, decimal Quantity);
    public sealed record Dispatch(Guid RequestId, List<ShipmentLine> Lines);

    [HttpGet("documents")]
    public async Task<IActionResult> Documents(Guid orderId, CancellationToken token)
    {
        var lineIds = db.SalesOrderItems.Where(l => l.SalesOrderId == orderId).Select(l => (Guid?)l.Id);
        var invoices = db.Invoices.Where(i => i.SalesOrderId == orderId && i.Status != InvoiceStatus.Cancelled);
        var documents = await db.Waybills.Where(w => w.Items.Any(i => lineIds.Contains(i.SalesOrderItemId)) &&
                (w.Status == WaybillStatus.Shipped || w.Status == WaybillStatus.Delivered))
            .OrderBy(w => w.ShipDateUtc).Select(w => new
            {
                w.Id, w.WaybillNo, w.ShipDateUtc,
                delivered = w.Status == WaybillStatus.Delivered,
                lines = w.Items.Select(item => new
                {
                    item.Id, item.ProductId, item.Quantity,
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
        return Ok(order.Items.Select(i => new
        {
            orderLineId = i.Id, i.ProductId, ordered = i.Quantity,
            shipped = shipped.GetValueOrDefault(i.Id), remaining = i.Quantity - shipped.GetValueOrDefault(i.Id)
        }));
    }

    [HttpPost]
    public async Task<IActionResult> Ship(Guid orderId, Dispatch request, CancellationToken token)
    {
        if (request.RequestId == Guid.Empty || request.Lines.Count == 0 ||
            request.Lines.Any(l => l.Quantity <= 0 || decimal.Round(l.Quantity, 4) != l.Quantity) ||
            request.Lines.DistinctBy(l => l.OrderLineId).Count() != request.Lines.Count)
            return BadRequest("Her sipariş satırı için pozitif bir sevk miktarı ve işlem kimliği gereklidir.");

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var order = await db.SalesOrders.Include(o => o.Items).SingleOrDefaultAsync(o => o.Id == orderId, token);
        if (order is null) return NotFound();
        if (order.Status != OrderStatus.Approved) return Conflict("Sevkiyat için onaylı bir sipariş seçin.");
        var items = order.Items.ToDictionary(i => i.Id);
        if (request.Lines.Any(l => !items.ContainsKey(l.OrderLineId))) return BadRequest("Satır bu siparişe ait değil.");

        var prior = await db.Waybills.AsNoTracking().Include(w => w.Items).SingleOrDefaultAsync(w => w.Id == request.RequestId, token);
        if (prior is not null)
        {
            if (prior.Status == WaybillStatus.Cancelled || prior.Items.Count != request.Lines.Count ||
                !request.Lines.All(l => prior.Items.Any(i => i.SalesOrderItemId == l.OrderLineId && i.Quantity == l.Quantity)))
                return Conflict("İşlem kimliği başka bir sevkiyat için kullanılmış.");
            return Ok(prior.Id);
        }

        var shipped = (await ShipmentLines(orderId).ToListAsync(token))
            .GroupBy(l => l.OrderLineId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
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
            waybill.Items.Add(new WaybillItem
            {
                SalesOrderItemId = item.Id, ProductId = item.ProductId, UnitPrice = item.UnitPrice, Quantity = line.Quantity
            });
        }
        db.Waybills.Add(waybill);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Created($"/api/waybills/{waybill.Id}", waybill.Id);
    }

    private IQueryable<ShipmentLine> ShipmentLines(Guid orderId) =>
        from item in db.WaybillItems
        join waybill in db.Waybills on item.WaybillId equals waybill.Id
        join line in db.SalesOrderItems on item.SalesOrderItemId equals (Guid?)line.Id
        where line.SalesOrderId == orderId && (waybill.Status == WaybillStatus.Shipped || waybill.Status == WaybillStatus.Delivered)
        select new ShipmentLine(line.Id, item.Quantity);
}
