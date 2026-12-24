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
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpPut("{id:guid}/reservation")]
    public Task<IActionResult> Reserve(Guid id, CancellationToken token) =>
        WithWarehouseLock(id, async order =>
        {
            if (order.Status != OrderStatus.Draft) return Conflict("Yalnız taslak siparişler rezerve edilebilir.");
            if (order.StockReserved) return NoContent();
            await dbContext.Entry(order).Collection(x => x.Items).LoadAsync(token);
            foreach (var group in order.Items.GroupBy(x => x.ProductId).OrderBy(g => g.Key))
            {
                var quantity = await stock.GetAvailableQuantityAsync(order.WarehouseId, group.Key, order.Id, token);
                if (quantity < group.Sum(x => x.Quantity))
                    return Conflict("Sipariş rezervasyonu için kullanılabilir stok yetersiz.");
            }
            order.StockReserved = true;
            await dbContext.SaveChangesAsync(token);
            return NoContent();
        }, token);

    [HttpDelete("{id:guid}/reservation")]
    public async Task<IActionResult> Release(Guid id, CancellationToken token)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        var row = await dbContext.SalesOrders.Where(x => x.Id == id && x.Status == OrderStatus.Draft)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.StockReserved, false), token);
        if (row == 0) return NotFound();
        await transaction.CommitAsync(token);
        return NoContent();
    }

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
                lot.LotNo, lot.ExpiryDate, balance.Quantity }).ToListAsync(token);
        return Ok(rows);
    }

    [HttpPost("{id:guid}/approve")]
    public Task<IActionResult> Approve(Guid id, CancellationToken cancellationToken) =>
        ApproveOrder(id, null, cancellationToken);

    [HttpPost("{id:guid}/approve-with-picks")]
    public async Task<IActionResult> ApproveWithPicks(Guid id, [FromBody] List<SalesPick> picks, CancellationToken token)
    {
        if (picks.Count == 0 || picks.Any(x => x is null || x.BalanceId == Guid.Empty || x.Quantity <= 0 ||
            x.Quantity >= 1_000_000_000_000_000m || decimal.Round(x.Quantity, 3) != x.Quantity) ||
            picks.DistinctBy(x => x.BalanceId).Count() != picks.Count)
            return BadRequest("Her raf ve lot için tek bir pozitif toplama miktarı girin.");
        return await ApproveOrder(id, picks, token);
    }

    private Task<IActionResult> ApproveOrder(Guid id, IReadOnlyList<SalesPick>? picks, CancellationToken token) =>
        WithWarehouseLock(id, async order =>
        {
            await mediator.Send(new ApproveSalesOrderCommand(order.Id, GetCurrentUserId(),
                User.FindFirstValue(ClaimTypes.Name) ?? User.Identity?.Name, picks), token);
            return NoContent();
        }, token);

    private async Task<IActionResult> WithWarehouseLock(Guid id, Func<ERP.Domain.Entities.SalesOrder, Task<IActionResult>> operation,
        CancellationToken token)
    {
        // Resolve the warehouse before taking any order lock, then verify it under the transaction.
        var warehouseId = await dbContext.SalesOrders.Where(x => x.Id == id)
            .Select(x => (Guid?)x.WarehouseId).SingleOrDefaultAsync(token);
        if (warehouseId is null) return NotFound();
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        try
        {
            if (await dbContext.Warehouses.Where(x => x.Id == warehouseId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Code, x => x.Code), token) == 0)
                return NotFound();
            await dbContext.SalesOrders.Where(x => x.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.StockReserved, x => x.StockReserved), token);
            var order = await dbContext.SalesOrders.SingleOrDefaultAsync(x => x.Id == id, token);
            if (order is null) return NotFound();
            if (order.WarehouseId != warehouseId) return Conflict("Sipariş deposu değişti. Siparişi yenileyin.");
            var result = await operation(order);
            if (result is NoContentResult) await transaction.CommitAsync(token);
            return result;
        }
        catch (Exception ex) when (ex.GetBaseException() is Microsoft.Data.SqlClient.SqlException { Number: 1205 })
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
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    private Guid? GetCurrentUserId()
    {
        var raw = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(raw, out var id) ? id : null;
    }
}


