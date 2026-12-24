using ERP.API.Common;
using ERP.Application.Abstractions.Persistence;
using ERP.Domain.Enums;
using ERP.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using ERP.API.Contracts.Orders;
using ERP.API.Contracts.SalesOrders;
using ERP.Application.Features.SalesOrders.Commands.ApproveSalesOrder;
using ERP.Application.Features.SalesOrders.Commands.CreateSalesOrder;
using ERP.Application.Features.SalesOrders.Commands.DeleteSalesOrder;
using ERP.Application.Features.SalesOrders.Commands.RejectSalesOrder;
using ERP.Application.Features.SalesOrders.Commands.UpdateSalesOrder;
using ERP.Application.Features.SalesOrders.Queries.GetSalesOrderById;
using ERP.Application.Features.SalesOrders.Queries.GetSalesOrders;
using ERP.Domain.Constants;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/sales-orders")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class SalesOrdersController(IMediator mediator, ErpDbContext dbContext, IStockMovementRepository stock) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<SalesOrderDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<SalesOrderDto>>> GetAll(CancellationToken cancellationToken)
    {
        var response = await mediator.Send(new GetSalesOrdersQuery(), cancellationToken);
        return Ok(response);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(SalesOrderDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<SalesOrderDto>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var response = await mediator.Send(new GetSalesOrderByIdQuery(id), cancellationToken);
        return Ok(response);
    }

    [HttpPost]
    [ProducesResponseType(typeof(Guid), StatusCodes.Status201Created)]
    public async Task<ActionResult<Guid>> Create([FromBody] CreateSalesOrderRequest request, CancellationToken cancellationToken)
    {
        var command = new CreateSalesOrderCommand(
            request.OrderNo,
            request.CustomerCariAccountId,
            request.WarehouseId,
            request.Items.Select(x => new CreateSalesOrderItemInput(x.ProductId, x.Quantity, x.UnitPrice)).ToList());

        var id = await mediator.Send(command, cancellationToken);
        return Created($"/api/sales-orders/{id}", id);
    }

    [HttpPut("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateSalesOrderRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        await dbContext.SalesOrders.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.StockReserved, x => x.StockReserved), cancellationToken);
        var command = new UpdateSalesOrderCommand(
            id,
            request.OrderNo,
            request.CustomerCariAccountId,
            request.WarehouseId,
            request.Items.Select(x => new UpdateSalesOrderItemInput(x.ProductId, x.Quantity, x.UnitPrice)).ToList());

        await mediator.Send(command, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        await dbContext.SalesOrders.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.StockReserved, x => x.StockReserved), cancellationToken);
        await mediator.Send(new DeleteSalesOrderCommand(id), cancellationToken);
        await ClearLotReservations(id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpPut("{id:guid}/reservation")]
    public Task<IActionResult> Reserve(Guid id, CancellationToken token) => ReserveStock(id, [], token);

    [HttpPut("{id:guid}/lot-reservation")]
    public Task<IActionResult> ReserveLots(Guid id, [FromBody] List<SalesPick> picks, CancellationToken token) =>
        ValidPicks(picks) ? ReserveStock(id, picks, token) : Task.FromResult<IActionResult>(BadRequest("Geçerli raf ve lot miktarları girin."));

    private Task<IActionResult> ReserveStock(Guid id, IReadOnlyList<SalesPick> picks, CancellationToken token) =>
        WithWarehouseLock(id, async order =>
        {
            if (order.Status != OrderStatus.Draft) return Conflict("Yalnız taslak siparişler rezerve edilebilir.");
            if (order.StockReserved)
            {
                var existing = await ReservedPicks(id, token);
                return existing.OrderBy(x => x.BalanceId).SequenceEqual(picks.OrderBy(x => x.BalanceId))
                    ? NoContent() : Conflict("Önce mevcut rezervasyonu kaldırın.");
            }
            await dbContext.Entry(order).Collection(x => x.Items).LoadAsync(token);
            var lots = picks.Count == 0 ? [] : await stock.LoadPicksAsync(order, picks.Select(x => x.BalanceId).ToArray(), token);
            var quantities = picks.ToDictionary(x => x.BalanceId, x => x.Quantity);
            var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3));
            if (lots.Count != picks.Count || lots.Any(x => x.ExpiryDate < today || x.Available < quantities[x.Balance.Id] ||
                !order.Items.Any(item => item.ProductId == x.ProductId)))
                return Conflict("Raf, lot, ürün veya kullanılabilir miktar uygun değil.");
            foreach (var group in order.Items.GroupBy(x => x.ProductId).OrderBy(g => g.Key))
            {
                var quantity = await stock.GetAvailableQuantityAsync(order.WarehouseId, group.Key, order.Id, token);
                var picked = lots.Where(x => x.ProductId == group.Key).Sum(x => quantities[x.Balance.Id]);
                var required = group.Sum(x => x.Quantity);
                if (picked > required || quantity + picked < required)
                    return Conflict("Sipariş miktarı veya kullanılabilir stok uygun değil.");
            }
            dbContext.SalesLotReservations.AddRange(picks.Select(x => new ERP.Domain.Entities.SalesLotReservation
            {
                TenantAccountId = order.TenantAccountId, SalesOrderId = id, BalanceId = x.BalanceId, Quantity = x.Quantity
            }));
            order.StockReserved = true;
            await dbContext.SaveChangesAsync(token);
            return NoContent();
        }, token);

    private Task<List<SalesPick>> ReservedPicks(Guid id, CancellationToken token) =>
        dbContext.SalesLotReservations.AsNoTracking().Where(x => x.SalesOrderId == id)
            .Select(x => new SalesPick(x.BalanceId, x.Quantity)).ToListAsync(token);

    private async Task ClearLotReservations(Guid id, CancellationToken token)
    {
        var rows = await dbContext.SalesLotReservations.Where(x => x.SalesOrderId == id).ToListAsync(token);
        foreach (var row in rows) row.MarkAsDeleted();
        if (rows.Count > 0) await dbContext.SaveChangesAsync(token);
    }

    [HttpDelete("{id:guid}/reservation")]
    public Task<IActionResult> Release(Guid id, CancellationToken token) =>
        WithWarehouseLock(id, async order =>
        {
            if (order.Status != OrderStatus.Draft) return Conflict("Yalnız taslak siparişlerin rezervasyonu kaldırılabilir.");
            order.StockReserved = false;
            await ClearLotReservations(id, token);
            await dbContext.SaveChangesAsync(token);
            return NoContent();
        }, token);

    [HttpGet("{id:guid}/picking")]
    public async Task<IActionResult> Picking(Guid id, CancellationToken token)
    {
        var order = await dbContext.SalesOrders.AsNoTracking().Include(x => x.Items)
            .SingleOrDefaultAsync(x => x.Id == id, token);
        if (order is null) return NotFound();
        if (order.Status != OrderStatus.Draft) return Conflict("Sipariş taslak durumunda olmalıdır.");
        var products = order.Items.Select(x => x.ProductId).Distinct().ToArray();
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3));
        var rows = await (from balance in dbContext.WarehouseLotBalances.AsNoTracking()
            join location in dbContext.WarehouseLocations on balance.WarehouseLocationId equals location.Id
            join lot in dbContext.StockLots on balance.StockLotId equals lot.Id
            join product in dbContext.Products on lot.ProductId equals product.Id
            where location.WarehouseId == order.WarehouseId && location.IsActive && products.Contains(lot.ProductId) &&
                balance.TenantAccountId == order.TenantAccountId && location.TenantAccountId == order.TenantAccountId &&
                lot.TenantAccountId == order.TenantAccountId && product.TenantAccountId == order.TenantAccountId &&
                (lot.ExpiryDate == null || lot.ExpiryDate >= today) && balance.Quantity > 0
            orderby lot.ExpiryDate ?? DateOnly.MaxValue, location.Code, lot.LotNo
            select new { BalanceId = balance.Id, lot.ProductId, ProductName = product.Name, LocationCode = location.Code,
                lot.LotNo, lot.ExpiryDate,
                Quantity = balance.Quantity - dbContext.SalesLotReservations.Where(x => x.BalanceId == balance.Id &&
                    x.SalesOrderId != id && x.TenantAccountId == order.TenantAccountId).Sum(x => x.Quantity),
                Reserved = dbContext.SalesLotReservations.Where(x => x.BalanceId == balance.Id &&
                    x.SalesOrderId == id && x.TenantAccountId == order.TenantAccountId).Sum(x => x.Quantity)
            }).ToListAsync(token);
        return Ok(rows.Where(x => x.Quantity > 0));
    }

    [HttpPost("{id:guid}/approve")]
    public Task<IActionResult> Approve(Guid id, CancellationToken cancellationToken) =>
        ApproveOrder(id, null, cancellationToken);

    [HttpPost("{id:guid}/approve-with-picks")]
    public async Task<IActionResult> ApproveWithPicks(Guid id, [FromBody] List<SalesPick> picks, CancellationToken token)
    {
        if (!ValidPicks(picks)) return BadRequest("Geçerli raf ve lot miktarları girin.");
        return await ApproveOrder(id, picks, token);
    }

    private static bool ValidPicks(IReadOnlyList<SalesPick> picks) =>
        picks.Count > 0 && picks.All(x => x is not null && x.BalanceId != Guid.Empty && x.Quantity > 0 &&
            x.Quantity < 1_000_000_000_000_000m && decimal.Round(x.Quantity, 3) == x.Quantity) &&
        picks.DistinctBy(x => x.BalanceId).Count() == picks.Count;

    private Task<IActionResult> ApproveOrder(Guid id, IReadOnlyList<SalesPick>? picks, CancellationToken token) =>
        WithWarehouseLock(id, async order =>
        {
            var reserved = await ReservedPicks(id, token);
            if (reserved.Count > 0)
            {
                if (picks is not null && !reserved.OrderBy(x => x.BalanceId).SequenceEqual(picks.OrderBy(x => x.BalanceId)))
                    return Conflict("Toplama listesi rezervasyonla uyuşmuyor. Önce rezervasyonu kaldırın.");
                picks = reserved;
            }
            await mediator.Send(new ApproveSalesOrderCommand(order.Id, GetCurrentUserId(),
                User.FindFirstValue(ClaimTypes.Name) ?? User.Identity?.Name, picks), token);
            await ClearLotReservations(id, token);
            return NoContent();
        }, token);

    private async Task<IActionResult> WithWarehouseLock(Guid id, Func<ERP.Domain.Entities.SalesOrder, Task<IActionResult>> operation,
        CancellationToken token)
    {
        // Resolve the warehouse before taking any order lock, then verify it under the transaction.
        var scope = await dbContext.SalesOrders.Where(x => x.Id == id)
            .Select(x => new { x.WarehouseId, x.TenantAccountId }).SingleOrDefaultAsync(token);
        if (scope is null) return NotFound();
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        try
        {
            // Serializable reservation sums can scan orders and lot allocations from other warehouses.
            // Queue the writers before they acquire row locks. SQL Server releases this lock with the transaction.
            if (dbContext.Database.IsSqlServer())
            {
                var resource = $"SalesStock:{scope.TenantAccountId}";
                await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                    DECLARE @result int;
                    EXEC @result = sys.sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive',
                        @LockOwner = 'Transaction', @LockTimeout = 10000;
                    IF @result < 0 THROW 51001, 'Sales stock lock unavailable', 1;
                    """, token);
            }
            if (await dbContext.Warehouses.Where(x => x.Id == scope.WarehouseId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Code, x => x.Code), token) == 0)
                return NotFound();
            await dbContext.SalesOrders.Where(x => x.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.StockReserved, x => x.StockReserved), token);
            var order = await dbContext.SalesOrders.SingleOrDefaultAsync(x => x.Id == id, token);
            if (order is null) return NotFound();
            if (order.WarehouseId != scope.WarehouseId || order.TenantAccountId != scope.TenantAccountId)
                return Conflict("Sipariş deposu değişti. Siparişi yenileyin.");
            var result = await operation(order);
            if (result is NoContentResult) await transaction.CommitAsync(token);
            return result;
        }
        catch (Exception ex) when (ex.GetBaseException() is Microsoft.Data.SqlClient.SqlException { Number: 1205 or 51001 })
        {
            return Conflict("Stok eşzamanlı değişti. Siparişi yenileyip tekrar deneyin.");
        }
    }

    [HttpPost("{id:guid}/reject")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Reject(Guid id, [FromBody] RejectOrderRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        await dbContext.SalesOrders.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.StockReserved, x => x.StockReserved), cancellationToken);
        await mediator.Send(
            new RejectSalesOrderCommand(
                id,
                request.Reason,
                GetCurrentUserId(),
                User.FindFirstValue(ClaimTypes.Name) ?? User.Identity?.Name),
            cancellationToken);
        await ClearLotReservations(id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    private Guid? GetCurrentUserId()
    {
        var raw = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(raw, out var id) ? id : null;
    }
}


