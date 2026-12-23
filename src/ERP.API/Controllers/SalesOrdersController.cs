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
    public async Task<IActionResult> Reserve(Guid id, CancellationToken token)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        await dbContext.SalesOrders.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.StockReserved, x => x.StockReserved), token);
        var order = await dbContext.SalesOrders.Include(x => x.Items).SingleOrDefaultAsync(x => x.Id == id, token);
        if (order is null) return NotFound();
        if (order.Status != OrderStatus.Draft) return Conflict("Yalnız taslak siparişler rezerve edilebilir.");
        if (order.StockReserved) return NoContent();
        foreach (var group in order.Items.GroupBy(x => x.ProductId).OrderBy(g => g.Key))
        {
            var quantity = await stock.GetAvailableQuantityAsync(order.WarehouseId, group.Key, order.Id, token);
            if (quantity < group.Sum(x => x.Quantity))
                return Conflict("Sipariş rezervasyonu için kullanılabilir stok yetersiz.");
        }
        order.StockReserved = true;
        await dbContext.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return NoContent();
    }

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

    [HttpPost("{id:guid}/approve")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Approve(Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        await dbContext.SalesOrders.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.StockReserved, x => x.StockReserved), cancellationToken);
        await mediator.Send(
            new ApproveSalesOrderCommand(
                id,
                GetCurrentUserId(),
                User.FindFirstValue(ClaimTypes.Name) ?? User.Identity?.Name),
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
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


