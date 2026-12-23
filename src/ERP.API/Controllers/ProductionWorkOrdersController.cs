using System.Data;
using System.Text.Json;
using ERP.API.Common;
using ERP.Application.Abstractions.Persistence;
using ERP.Domain.Entities;
using ERP.Domain.Enums;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/production/work-orders")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class ProductionWorkOrdersController(ErpDbContext db, IStockMovementRepository stock) : ControllerBase
{
    public sealed record WorkOrderRequest(Guid BomId, Guid WarehouseId, decimal PlannedQty, string AssignedTo, DateOnly PlannedDate, string? Notes);
    public sealed record StatusRequest(string Status, decimal? Quantity = null, Guid? RequestId = null,
        Dictionary<Guid, decimal>? ActualWaste = null);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken token)
    {
        var orders = await Details().AsNoTracking().OrderByDescending(o => o.CreatedAtUtc).ToListAsync(token);
        var batches = await db.ProductionBatches.AsNoTracking().Select(b => new { b.WorkOrderId, b.Quantity }).ToListAsync(token);
        var completed = batches.ToLookup(b => b.WorkOrderId);
        return Ok(orders.Select(o => Map(o, completed[o.Id].Sum(b => b.Quantity))));
    }

    [HttpGet("{id:guid}/batches")]
    public async Task<IActionResult> ListBatches(Guid id, CancellationToken token)
    {
        if (!await db.ProductionWorkOrders.AnyAsync(o => o.Id == id, token)) return NotFound();
        var batches = await db.ProductionBatches.AsNoTracking().Where(b => b.WorkOrderId == id)
            .OrderByDescending(b => b.CreatedAtUtc).ThenBy(b => b.Id).ToListAsync(token);
        return Ok(batches.Select(batch => new
        {
            batch.Id, batch.Quantity, batch.CreatedAtUtc, actualWaste = ReadWaste(batch.ActualWasteJson)
        }));
    }

    [HttpPost]
    public async Task<IActionResult> Create(WorkOrderRequest request, CancellationToken token)
    {
        if (request.PlannedQty <= 0 || request.PlannedQty > 1_000_000_000m || decimal.Round(request.PlannedQty, 3) != request.PlannedQty ||
            request.PlannedDate == default || request.AssignedTo.Length > 100 || request.Notes?.Length > 500)
            return BadRequest("Üretim miktarını, tarihi ve iş emri alanlarını kontrol edin.");

        var recipe = await db.ProductionRecipes.Include(r => r.OutputProduct).Include(r => r.Materials)
            .SingleOrDefaultAsync(r => r.Id == request.BomId && r.IsActive, token);
        var warehouse = await db.Warehouses.SingleOrDefaultAsync(w => w.Id == request.WarehouseId, token);
        if (recipe is null || warehouse is null) return NotFound("Aktif reçete veya depo bulunamadı.");
        if (recipe.Materials.Count == 0 || recipe.Materials.Any(m => RequiredQuantity(m, request.PlannedQty) > 999999999999999.999m))
            return BadRequest("Reçetede geçerli stok sınırları içinde hammadde bulunmalıdır.");
        var order = new ProductionWorkOrder
        {
            Recipe = recipe, Warehouse = warehouse, PlannedQty = request.PlannedQty,
            AssignedTo = request.AssignedTo.Trim(), PlannedDate = request.PlannedDate, Notes = request.Notes?.Trim()
        };
        db.ProductionWorkOrders.Add(order);
        await db.SaveChangesAsync(token);
        return StatusCode(StatusCodes.Status201Created, Map(order));
    }

    [HttpPatch("{id:guid}/status")]
    public async Task<IActionResult> ChangeStatus(Guid id, StatusRequest request, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var order = await Details().SingleOrDefaultAsync(o => o.Id == id, token);
        if (order is null) return NotFound();
        var batches = await db.ProductionBatches.Where(b => b.WorkOrderId == id).ToListAsync(token);
        var completed = batches.Sum(b => b.Quantity);
        var actualWaste = request.ActualWaste ?? [];
        if (actualWaste.Count > 0 && (!request.Quantity.HasValue || actualWaste.Any(x =>
            x.Value < 0 || x.Value > 999999999999999.999m || decimal.Round(x.Value, 3) != x.Value ||
            !order.Recipe.Materials.Any(m => m.ProductId == x.Key))))
            return BadRequest("Fiilî fire reçetedeki hammaddeler için girilmeli ve en fazla üç ondalık basamak içermelidir.");
        if (request.Quantity.HasValue != request.RequestId.HasValue ||
            (request.Quantity.HasValue && (request.Status != "Completed" || request.RequestId == Guid.Empty ||
                request.Quantity <= 0 || decimal.Round(request.Quantity.Value, 3) != request.Quantity)))
            return BadRequest("Parti miktarı ve işlem kimliği geçersiz.");
        if (request.RequestId.HasValue)
        {
            var prior = await db.ProductionBatches.SingleOrDefaultAsync(b => b.Id == request.RequestId.Value, token);
            if (prior is not null)
                return prior.WorkOrderId == id && prior.Quantity == request.Quantity && SameWaste(prior.ActualWasteJson, actualWaste)
                    ? Ok(Map(order, completed))
                    : Conflict("İşlem kimliği başka bir üretim kaydıyla kullanılmış.");
        }
        if (order.Status == request.Status && !request.Quantity.HasValue) return Ok(Map(order, completed));
        if ((order.Status, request.Status) is not (("Planned", "InProgress" or "Cancelled") or
            ("InProgress", "QualityCheck" or "Cancelled") or ("QualityCheck", "Completed" or "Cancelled")))
            return Conflict("İş emri bu duruma geçirilemez.");

        if (request.Status == "Completed")
        {
            var batchQuantity = request.Quantity ?? order.PlannedQty - completed;
            var cumulativeQuantity = completed + batchQuantity;
            if (batchQuantity <= 0 || cumulativeQuantity > order.PlannedQty)
                return Conflict("Parti miktarı kalan üretim miktarını aşıyor.");
            var materialIds = order.Recipe.Materials.Select(m => m.ProductId).ToArray();
            if (materialIds.Length == 0 || await db.Products.CountAsync(p => p.IsActive && materialIds.Contains(p.Id), token) != materialIds.Length ||
                !order.Recipe.OutputProduct.IsActive)
                return Conflict("Reçete stok kartları erişilebilir ve aktif olmalıdır.");

            var movements = new List<StockMovement>();
            decimal totalCost = 0;
            foreach (var material in order.Recipe.Materials)
            {
                var net = RequiredQuantity(material, cumulativeQuantity, false) - RequiredQuantity(material, completed, false);
                var estimated = RequiredQuantity(material, cumulativeQuantity) - RequiredQuantity(material, completed);
                if (!actualWaste.ContainsKey(material.ProductId)) net = Math.Min(net, estimated);
                var waste = actualWaste.GetValueOrDefault(material.ProductId, Math.Max(0m, estimated - net));
                var quantity = net + waste;
                if (quantity > 999999999999999.999m) return BadRequest("Hammadde miktarı stok sınırını aşıyor.");
                if (quantity == 0) continue;
                if (await stock.GetAvailableQuantityAsync(order.WarehouseId, material.ProductId, null, token) < quantity)
                    return Conflict($"Yetersiz hammadde stoğu ({material.ProductId}).");
                totalCost += quantity * material.UnitCost;
                if (net > 0) movements.Add(Movement(order, material.ProductId, net, material.UnitCost, StockMovementType.Out, StockMovementReason.ProductionConsumption));
                if (waste > 0) movements.Add(Movement(order, material.ProductId, waste, material.UnitCost, StockMovementType.Out, StockMovementReason.ProductionWaste));
            }
            var unitCost = decimal.Round(totalCost / batchQuantity, 2);
            if (unitCost > 9999999999999999.99m) return BadRequest("Mamul birim maliyeti stok sınırını aşıyor.");
            movements.Add(Movement(order, order.Recipe.OutputProductId, batchQuantity, unitCost, StockMovementType.In, StockMovementReason.ProductionReceipt));
            db.StockMovements.AddRange(movements);
            db.ProductionBatches.Add(new ProductionBatch
            {
                Id = request.RequestId ?? Guid.NewGuid(), WorkOrderId = id, Quantity = batchQuantity,
                ActualWasteJson = actualWaste.Count == 0 ? null : JsonSerializer.Serialize(actualWaste)
            });
            completed = cumulativeQuantity;
        }
        if (request.Status != "Completed" || completed == order.PlannedQty) order.Status = request.Status;
        order.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Ok(Map(order, completed));
    }

    private IQueryable<ProductionWorkOrder> Details() => db.ProductionWorkOrders
        .Include(o => o.Warehouse).Include(o => o.Recipe).ThenInclude(r => r.OutputProduct)
        .Include(o => o.Recipe).ThenInclude(r => r.Materials);

    private static bool SameWaste(string? json, Dictionary<Guid, decimal> submitted)
    {
        var saved = ReadWaste(json);
        return saved.Count == submitted.Count && saved.All(pair => submitted.TryGetValue(pair.Key, out var value) && value == pair.Value);
    }

    private static Dictionary<Guid, decimal> ReadWaste(string? json) =>
        json is null ? [] : JsonSerializer.Deserialize<Dictionary<Guid, decimal>>(json)!;

    private static decimal RequiredQuantity(ProductionRecipeMaterial material, decimal output, bool includeWaste = true) =>
        decimal.Ceiling(material.QuantityPerUnit * output * (includeWaste ? 1 + material.WastePercent / 100 : 1) * 1000) / 1000;

    private static string OrderNo(ProductionWorkOrder order) => $"IE-{order.Id:N}";

    private static StockMovement Movement(ProductionWorkOrder order, Guid productId, decimal quantity, decimal cost,
        StockMovementType type, StockMovementReason reason) => new()
    {
        WarehouseId = order.WarehouseId, ProductId = productId, Quantity = quantity, UnitPrice = cost,
        Type = type, Reason = reason, ReferenceNo = OrderNo(order), MovementDateUtc = DateTime.UtcNow
    };

    private static object Map(ProductionWorkOrder order, decimal completedQuantity = 0m) => new
    {
        order.Id, orderNo = OrderNo(order), bomId = order.RecipeId, bomCode = order.Recipe.Code,
        productName = order.Recipe.OutputProduct.Name, order.PlannedQty,
        completedQty = order.Status == "Completed" ? order.PlannedQty : completedQuantity,
        unit = order.Recipe.OutputProduct.Unit, warehouseName = order.Warehouse.Name,
        order.AssignedTo, order.PlannedDate, order.Status, order.Notes,
        estimatedTotalCost = decimal.Round(order.Recipe.Materials.Sum(m => RequiredQuantity(m, order.PlannedQty) * m.UnitCost), 2)
    };
}
