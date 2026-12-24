using ERP.API.Common;
using ERP.Application.Abstractions.Persistence;
using ERP.Domain.Entities;
using ERP.Domain.Enums;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/warehouses/{warehouseId:guid}/locations")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class WarehouseLocationsController(ErpDbContext db, IStockMovementRepository stock) : ControllerBase
{
    public sealed record LocationRequest(string Code, string Name);
    public sealed record LotRequest(Guid ProductId, string LotNo, DateOnly? ManufactureDate, DateOnly? ExpiryDate);
    public sealed record PlacementRequest(Guid LotId, Guid? SourceLocationId, Guid? TargetLocationId, decimal Quantity);

    [HttpGet]
    public async Task<IActionResult> Locations(Guid warehouseId, CancellationToken token)
    {
        if (!await db.Warehouses.AnyAsync(x => x.Id == warehouseId, token)) return NotFound();
        return Ok(await db.WarehouseLocations.AsNoTracking().Where(x => x.WarehouseId == warehouseId)
            .OrderBy(x => x.Code).Select(x => new { x.Id, x.Code, x.Name, x.IsActive }).ToListAsync(token));
    }

    [HttpPost]
    public async Task<IActionResult> CreateLocation(Guid warehouseId, LocationRequest request, CancellationToken token)
    {
        var code = request.Code?.Trim().ToUpperInvariant();
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(code) || code.Length > 60 || string.IsNullOrEmpty(name) || name.Length > 150)
            return BadRequest("Raf kodu ve adı giriniz.");
        var warehouse = await db.Warehouses.AsNoTracking().SingleOrDefaultAsync(x => x.Id == warehouseId, token);
        if (warehouse is null) return NotFound();
        if (await db.WarehouseLocations.AnyAsync(x => x.WarehouseId == warehouseId && x.Code == code, token))
            return Conflict("Raf kodu zaten mevcut.");
        var row = new WarehouseLocation { TenantAccountId = warehouse.TenantAccountId, WarehouseId = warehouseId, Code = code, Name = name };
        db.WarehouseLocations.Add(row);
        await db.SaveChangesAsync(token);
        return Created($"/api/warehouses/{warehouseId}/locations/{row.Id}", row.Id);
    }

    [HttpGet("lots")]
    public async Task<IActionResult> Lots(Guid warehouseId, Guid? productId, CancellationToken token)
    {
        var warehouse = await db.Warehouses.AsNoTracking().SingleOrDefaultAsync(x => x.Id == warehouseId, token);
        if (warehouse is null) return NotFound();
        return Ok(await db.StockLots.AsNoTracking().Where(x => x.TenantAccountId == warehouse.TenantAccountId &&
                (!productId.HasValue || x.ProductId == productId.Value))
            .OrderBy(x => x.ExpiryDate).ThenBy(x => x.LotNo).Take(1000)
            .Select(x => new { x.Id, x.ProductId, x.LotNo, x.ManufactureDate, x.ExpiryDate }).ToListAsync(token));
    }

    [HttpPost("lots")]
    public async Task<IActionResult> CreateLot(Guid warehouseId, LotRequest request, CancellationToken token)
    {
        var lotNo = request.LotNo?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(lotNo) || lotNo.Length > 100 || request.ExpiryDate < request.ManufactureDate)
            return BadRequest("Geçerli lot numarası ve tarihler giriniz.");
        var warehouse = await db.Warehouses.AsNoTracking().SingleOrDefaultAsync(x => x.Id == warehouseId, token);
        if (warehouse is null) return NotFound();
        if (!await db.Products.AnyAsync(x => x.Id == request.ProductId && x.TenantAccountId == warehouse.TenantAccountId, token))
            return NotFound("Ürün bulunamadı.");
        if (await db.StockLots.AnyAsync(x => x.ProductId == request.ProductId && x.LotNo == lotNo, token))
            return Conflict("Bu ürünün lot numarası zaten mevcut.");
        var row = new StockLot { TenantAccountId = warehouse.TenantAccountId, ProductId = request.ProductId,
            LotNo = lotNo, ManufactureDate = request.ManufactureDate, ExpiryDate = request.ExpiryDate };
        db.StockLots.Add(row);
        await db.SaveChangesAsync(token);
        return Created($"/api/warehouses/{warehouseId}/locations/lots/{row.Id}", row.Id);
    }

    [HttpGet("balances")]
    public async Task<IActionResult> Balances(Guid warehouseId, CancellationToken token)
    {
        if (!await db.Warehouses.AnyAsync(x => x.Id == warehouseId, token)) return NotFound();
        var rows = await (from balance in db.WarehouseLotBalances.AsNoTracking()
            join location in db.WarehouseLocations on balance.WarehouseLocationId equals location.Id
            join lot in db.StockLots on balance.StockLotId equals lot.Id
            join product in db.Products on lot.ProductId equals product.Id
            where location.WarehouseId == warehouseId && balance.TenantAccountId == location.TenantAccountId &&
                lot.TenantAccountId == balance.TenantAccountId && product.TenantAccountId == lot.TenantAccountId
            orderby location.Code, lot.ExpiryDate, lot.LotNo
            select new { balance.Id, LocationId = location.Id, LocationCode = location.Code, LotId = lot.Id, lot.LotNo,
                lot.ProductId, ProductCode = product.Code, ProductName = product.Name, lot.ExpiryDate, balance.Quantity }).ToListAsync(token);
        return Ok(rows.Where(x => x.Quantity > 0));
    }

    public sealed record IssueRequest(Guid LocationId, Guid LotId, decimal Quantity, string? ReferenceNo);

    [HttpGet("issues")]
    public async Task<IActionResult> Issues(Guid warehouseId, CancellationToken token)
    {
        if (!await db.Warehouses.AnyAsync(x => x.Id == warehouseId, token)) return NotFound();
        var rows = from movement in db.StockMovements.AsNoTracking()
            join location in db.WarehouseLocations on movement.WarehouseLocationId equals location.Id
            join lot in db.StockLots on movement.StockLotId equals lot.Id
            where movement.WarehouseId == warehouseId && movement.Type == StockMovementType.Out &&
                movement.TenantAccountId == location.TenantAccountId &&
                movement.TenantAccountId == lot.TenantAccountId
            orderby movement.MovementDateUtc descending, movement.Id
            select new { movement.Id, movement.MovementDateUtc, movement.Quantity, movement.ReferenceNo,
                LocationCode = location.Code, lot.LotNo, lot.ProductId };
        return Ok(await rows.Take(100).ToListAsync(token));
    }

    [HttpPost("issues")]
    public async Task<IActionResult> Issue(Guid warehouseId, IssueRequest request, CancellationToken token)
    {
        if (request.Quantity <= 0 || request.Quantity >= 1_000_000_000_000_000m ||
            decimal.Round(request.Quantity, 3) != request.Quantity || request.ReferenceNo?.Length > 50)
            return BadRequest("Geçerli miktar ve referans giriniz.");
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        await db.Warehouses.Where(x => x.Id == warehouseId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Code, x => x.Code), token);
        var warehouse = await db.Warehouses.SingleOrDefaultAsync(x => x.Id == warehouseId, token);
        if (warehouse is null) return NotFound();
        var location = await db.WarehouseLocations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.LocationId &&
            x.WarehouseId == warehouseId && x.TenantAccountId == warehouse.TenantAccountId && x.IsActive, token);
        var lot = await db.StockLots.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.LotId &&
            x.TenantAccountId == warehouse.TenantAccountId, token);
        if (location is null || lot is null) return NotFound();
        if (lot.ExpiryDate < DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3)))
            return Conflict("Son kullanma tarihi geçmiş lot çıkışı yapılamaz.");
        var balance = await db.WarehouseLotBalances.SingleOrDefaultAsync(x => x.WarehouseLocationId == location.Id &&
            x.StockLotId == lot.Id && x.TenantAccountId == warehouse.TenantAccountId, token);
        if (balance is null || await AvailableOnShelf(balance, token) < request.Quantity ||
            await stock.GetCurrentQuantityAsync(warehouseId, lot.ProductId, token) < request.Quantity)
            return Conflict("Raf veya fiziksel stok miktarı yetersiz.");
        balance.Quantity -= request.Quantity;
        var movement = new StockMovement
        {
            TenantAccountId = warehouse.TenantAccountId, WarehouseId = warehouseId,
            WarehouseLocationId = location.Id, StockLotId = lot.Id, ProductId = lot.ProductId,
            Type = StockMovementType.Out, Reason = StockMovementReason.ManualAdjustment,
            Quantity = request.Quantity, ReferenceNo = request.ReferenceNo?.Trim(), MovementDateUtc = DateTime.UtcNow
        };
        db.StockMovements.Add(movement);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Ok(movement.Id);
    }

    [HttpPost("placements")]
    public async Task<IActionResult> Place(Guid warehouseId, PlacementRequest request, CancellationToken token)
    {
        if (request.Quantity <= 0 || request.Quantity >= 1_000_000_000_000_000m || decimal.Round(request.Quantity, 3) != request.Quantity ||
            request.SourceLocationId == request.TargetLocationId)
            return BadRequest("Farklı kaynak ve hedef ile pozitif miktar giriniz.");
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        await db.Warehouses.Where(x => x.Id == warehouseId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Code, x => x.Code), token);
        var warehouse = await db.Warehouses.SingleOrDefaultAsync(x => x.Id == warehouseId, token);
        if (warehouse is null) return NotFound();
        var lot = await db.StockLots.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.LotId && x.TenantAccountId == warehouse.TenantAccountId, token);
        if (lot is null) return NotFound("Lot bulunamadı.");
        var locationIds = new[] { request.SourceLocationId, request.TargetLocationId }.OfType<Guid>().ToArray();
        var locations = await db.WarehouseLocations.Where(x => locationIds.Contains(x.Id) && x.WarehouseId == warehouseId &&
            x.TenantAccountId == warehouse.TenantAccountId && x.IsActive).ToListAsync(token);
        if (locations.Count != locationIds.Length) return NotFound("Raf bulunamadı.");
        var balances = await db.WarehouseLotBalances.Where(x => x.StockLotId == lot.Id &&
            locationIds.Contains(x.WarehouseLocationId)).ToListAsync(token);
        var source = balances.SingleOrDefault(x => x.WarehouseLocationId == request.SourceLocationId);
        if (request.SourceLocationId.HasValue)
        {
            if (source is null || await AvailableOnShelf(source, token) < request.Quantity) return Conflict("Kaynak rafta miktar yetersiz.");
        }
        else
        {
            var available = await stock.GetAvailableQuantityAsync(warehouseId, lot.ProductId, null, token);
            if (available < request.Quantity) return Conflict("Rafa ayrılmamış kullanılabilir stok yetersiz.");
        }
        if (source is not null) source.Quantity -= request.Quantity;
        if (request.TargetLocationId.HasValue)
        {
            var target = balances.SingleOrDefault(x => x.WarehouseLocationId == request.TargetLocationId);
            if (target is null)
            {
                target = new WarehouseLotBalance { TenantAccountId = warehouse.TenantAccountId,
                    WarehouseLocationId = request.TargetLocationId.Value, StockLotId = lot.Id };
                db.WarehouseLotBalances.Add(target);
            }
            target.Quantity += request.Quantity;
        }
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return NoContent();
    }

    private async Task<decimal> AvailableOnShelf(WarehouseLotBalance balance, CancellationToken token)
    {
        var reserved = await db.SalesLotReservations.Where(x => x.BalanceId == balance.Id &&
            x.TenantAccountId == balance.TenantAccountId).SumAsync(x => x.Quantity, token);
        return balance.Quantity - reserved;
    }
}
