using System.Data;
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
    public sealed record StatusRequest(string Status);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken token)
    {
        var orders = await Details().AsNoTracking().OrderByDescending(o => o.CreatedAtUtc).ToListAsync(token);
        return Ok(orders.Select(Map));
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
        if (order.Status == request.Status) return Ok(Map(order));
        if ((order.Status, request.Status) is not (("Planned", "InProgress" or "Cancelled") or
            ("InProgress", "QualityCheck" or "Cancelled") or ("QualityCheck", "Completed" or "Cancelled")))
            return Conflict("İş emri bu duruma geçirilemez.");

        if (request.Status == "Completed")
        {
            var materialIds = order.Recipe.Materials.Select(m => m.ProductId).ToArray();
            if (materialIds.Length == 0 || await db.Products.CountAsync(p => p.IsActive && materialIds.Contains(p.Id), token) != materialIds.Length ||
                !order.Recipe.OutputProduct.IsActive)
                return Conflict("Reçete stok kartları erişilebilir ve aktif olmalıdır.");

            var movements = new List<StockMovement>();
            decimal totalCost = 0;
            foreach (var material in order.Recipe.Materials)
            {
                var quantity = RequiredQuantity(material, order.PlannedQty);
                if (quantity > 999999999999999.999m) return BadRequest("Hammadde miktarı stok sınırını aşıyor.");
                if (await stock.GetCurrentQuantityAsync(order.WarehouseId, material.ProductId, token) < quantity)
                    return Conflict($"Yetersiz hammadde stoğu ({material.ProductId}).");
                totalCost += quantity * material.UnitCost;
                movements.Add(Movement(order, material.ProductId, quantity, material.UnitCost, StockMovementType.Out, StockMovementReason.ProductionConsumption));
            }
            var unitCost = decimal.Round(totalCost / order.PlannedQty, 2);
            if (unitCost > 9999999999999999.99m) return BadRequest("Mamul birim maliyeti stok sınırını aşıyor.");
            movements.Add(Movement(order, order.Recipe.OutputProductId, order.PlannedQty, unitCost, StockMovementType.In, StockMovementReason.ProductionReceipt));
            db.StockMovements.AddRange(movements);
        }
        order.Status = request.Status;
        order.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Ok(Map(order));
    }

    private IQueryable<ProductionWorkOrder> Details() => db.ProductionWorkOrders
        .Include(o => o.Warehouse).Include(o => o.Recipe).ThenInclude(r => r.OutputProduct)
        .Include(o => o.Recipe).ThenInclude(r => r.Materials);

    private static decimal RequiredQuantity(ProductionRecipeMaterial material, decimal output) =>
        decimal.Ceiling(material.QuantityPerUnit * output * (1 + material.WastePercent / 100) * 1000) / 1000;

    private static string OrderNo(ProductionWorkOrder order) => $"IE-{order.Id:N}";

    private static StockMovement Movement(ProductionWorkOrder order, Guid productId, decimal quantity, decimal cost,
        StockMovementType type, StockMovementReason reason) => new()
    {
        WarehouseId = order.WarehouseId, ProductId = productId, Quantity = quantity, UnitPrice = cost,
        Type = type, Reason = reason, ReferenceNo = OrderNo(order), MovementDateUtc = DateTime.UtcNow
    };

    private static object Map(ProductionWorkOrder order) => new
    {
        order.Id, orderNo = OrderNo(order), bomId = order.RecipeId, bomCode = order.Recipe.Code,
        productName = order.Recipe.OutputProduct.Name, order.PlannedQty,
        completedQty = order.Status == "Completed" ? order.PlannedQty : 0m,
        unit = order.Recipe.OutputProduct.Unit, warehouseName = order.Warehouse.Name,
        order.AssignedTo, order.PlannedDate, order.Status, order.Notes,
        estimatedTotalCost = decimal.Round(order.Recipe.Materials.Sum(m => RequiredQuantity(m, order.PlannedQty) * m.UnitCost), 2)
    };
}
