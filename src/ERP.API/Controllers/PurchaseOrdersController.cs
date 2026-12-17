using ERP.API.Common;
using ERP.API.Contracts.Orders;
using ERP.API.Contracts.PurchaseOrders;
using ERP.Application.Features.PurchaseOrders.Commands.ApprovePurchaseOrder;
using ERP.Application.Features.PurchaseOrders.Commands.CreatePurchaseOrder;
using ERP.Application.Features.PurchaseOrders.Commands.DeletePurchaseOrder;
using ERP.Application.Features.PurchaseOrders.Commands.RejectPurchaseOrder;
using ERP.Application.Features.PurchaseOrders.Commands.UpdatePurchaseOrder;
using ERP.Application.Features.PurchaseOrders.Queries.FindPurchaseOrder;
using ERP.Application.Features.PurchaseOrders.Queries.GetPurchaseOrderById;
using ERP.Application.Features.PurchaseOrders.Queries.GetPurchaseOrders;
using ERP.Application.Features.PurchaseOrders.Queries.GetPurchaseRecommendationHistory;
using ERP.Application.Features.PurchaseOrders.Queries.GetPurchaseRecommendationHistoryById;
using ERP.Application.Features.PurchaseOrders.Queries.GetPurchaseRecommendations;
using ERP.Domain.Constants;
using ERP.Domain.Enums;
using ERP.Infrastructure.Persistence;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using System.Data;
using System.Security.Claims;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/purchase-orders")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class PurchaseOrdersController(IMediator mediator, ErpDbContext dbContext) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<PurchaseOrderDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<PurchaseOrderDto>>> GetAll(CancellationToken cancellationToken)
    {
        var response = await mediator.Send(new GetPurchaseOrdersQuery(), cancellationToken);
        return Ok(response);
    }

    public sealed record UninvoicedReceiptOrder(Guid OrderId, int PendingReceiptCount, DateTime OldestReceiptAtUtc, decimal PendingNetAmount);

    [HttpGet("uninvoiced-receipts")]
    public async Task<ActionResult<IReadOnlyList<UninvoicedReceiptOrder>>> GetUninvoicedReceipts(
        [FromQuery] Guid? warehouseId, [FromQuery] Guid? supplierId, CancellationToken token)
    {
        var pendingReceipts = from movement in dbContext.StockMovements
                              join line in dbContext.PurchaseOrderItems on movement.PurchaseOrderItemId equals (Guid?)line.Id
                              join order in dbContext.PurchaseOrders on line.PurchaseOrderId equals order.Id
                              where order.Status == OrderStatus.Approved && order.ReceiveSeparately &&
                                  (!warehouseId.HasValue || order.WarehouseId == warehouseId.Value) &&
                                  (!supplierId.HasValue || order.SupplierCariAccountId == supplierId.Value) &&
                                  movement.TenantAccountId == order.TenantAccountId &&
                                  movement.PurchaseReceiptId.HasValue && movement.Type == StockMovementType.In &&
                                  !dbContext.StockMovements.Any(reversal =>
                                      reversal.TenantAccountId == order.TenantAccountId &&
                                      reversal.PurchaseReceiptId == movement.PurchaseReceiptId &&
                                      reversal.Type == StockMovementType.Out) &&
                                  !dbContext.Invoices.Any(invoice =>
                                      invoice.TenantAccountId == order.TenantAccountId && invoice.PurchaseOrderId == order.Id &&
                                      invoice.Status != InvoiceStatus.Cancelled &&
                                      (invoice.PurchaseReceiptId == null || invoice.PurchaseReceiptId == movement.PurchaseReceiptId))
                              select new
                              {
                                  OrderId = order.Id,
                                  ReceiptId = movement.PurchaseReceiptId!.Value,
                                  movement.MovementDateUtc,
                                  NetAmount = movement.Quantity * movement.UnitPrice
                              };

        var orders = await pendingReceipts.GroupBy(row => new { row.OrderId, row.ReceiptId })
            .Select(receipt => new
            {
                receipt.Key.OrderId,
                ReceivedAt = receipt.Min(row => row.MovementDateUtc),
                NetAmount = receipt.Sum(row => row.NetAmount)
            })
            .GroupBy(receipt => receipt.OrderId)
            .Select(group => new UninvoicedReceiptOrder(group.Key, group.Count(), group.Min(receipt => receipt.ReceivedAt),
                group.Sum(receipt => receipt.NetAmount)))
            .ToListAsync(token);
        return Ok(orders.Select(order => order with
        {
            OldestReceiptAtUtc = DateTime.SpecifyKind(order.OldestReceiptAtUtc, DateTimeKind.Utc),
            PendingNetAmount = decimal.Round(order.PendingNetAmount, 2, MidpointRounding.AwayFromZero)
        }).OrderBy(order => order.OldestReceiptAtUtc).ThenBy(order => order.OrderId).ToList());
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(PurchaseOrderDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<PurchaseOrderDto>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var response = await mediator.Send(new GetPurchaseOrderByIdQuery(id), cancellationToken);
        return Ok(response);
    }

    [HttpGet("by-number")]
    public async Task<ActionResult<PurchaseOrderReferenceDto>> FindByNumber(
        [FromQuery, System.ComponentModel.DataAnnotations.Required, System.ComponentModel.DataAnnotations.StringLength(30)] string orderNo,
        CancellationToken cancellationToken)
    {
        return Ok(await mediator.Send(new FindPurchaseOrderQuery(orderNo), cancellationToken));
    }

    [HttpGet("recommendations")]
    [ProducesResponseType(typeof(PurchaseRecommendationDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<PurchaseRecommendationDto>> GetRecommendations(
        [FromQuery] Guid warehouseId,
        [FromQuery] Guid? supplierCariAccountId,
        [FromQuery] int analysisDays = 30,
        [FromQuery] int coverageDays = 21,
        [FromQuery] int maxItems = 30,
        [FromQuery] bool criticalOnly = false,
        CancellationToken cancellationToken = default)
    {
        var response = await mediator.Send(
            new GetPurchaseRecommendationsQuery(
                warehouseId,
                supplierCariAccountId,
                analysisDays,
                coverageDays,
                maxItems,
                criticalOnly,
                User.FindFirstValue(ClaimTypes.Name) ?? User.Identity?.Name),
            cancellationToken);

        return Ok(response);
    }

    [HttpGet("recommendations/history")]
    [ProducesResponseType(typeof(IReadOnlyList<PurchaseRecommendationHistoryListItemDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<PurchaseRecommendationHistoryListItemDto>>> GetRecommendationHistory(
        [FromQuery] int take = 12,
        CancellationToken cancellationToken = default)
    {
        var response = await mediator.Send(new GetPurchaseRecommendationHistoryQuery(take), cancellationToken);
        return Ok(response);
    }

    [HttpGet("recommendations/history/{snapshotId:guid}")]
    [ProducesResponseType(typeof(PurchaseRecommendationHistoryDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PurchaseRecommendationHistoryDetailDto>> GetRecommendationHistoryById(
        Guid snapshotId,
        CancellationToken cancellationToken = default)
    {
        var response = await mediator.Send(new GetPurchaseRecommendationHistoryByIdQuery(snapshotId), cancellationToken);
        if (response is null)
        {
            return NotFound();
        }

        return Ok(response);
    }

    [HttpPost]
    [ProducesResponseType(typeof(Guid), StatusCodes.Status201Created)]
    public async Task<ActionResult<Guid>> Create([FromBody] CreatePurchaseOrderRequest request, CancellationToken cancellationToken)
    {
        var command = new CreatePurchaseOrderCommand(
            request.OrderNo,
            request.SupplierCariAccountId,
            request.WarehouseId,
            request.Items.Select(x => new CreatePurchaseOrderItemInput(x.ProductId, x.Quantity, x.UnitPrice)).ToList());

        var id = await mediator.Send(command, cancellationToken);
        return Created($"/api/purchase-orders/{id}", id);
    }

    [HttpPut("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdatePurchaseOrderRequest request, CancellationToken cancellationToken)
    {
        var command = new UpdatePurchaseOrderCommand(
            id,
            request.OrderNo,
            request.SupplierCariAccountId,
            request.WarehouseId,
            request.Items.Select(x => new UpdatePurchaseOrderItemInput(x.ProductId, x.Quantity, x.UnitPrice)).ToList());

        return await SaveOrderChange(command, cancellationToken);
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        return await SaveOrderChange(new DeletePurchaseOrderCommand(id), cancellationToken);
    }

    [HttpPost("{id:guid}/approve")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Approve(Guid id, [FromQuery] bool receiveSeparately, CancellationToken cancellationToken)
    {
        return await SaveOrderChange(
            new ApprovePurchaseOrderCommand(
                id,
                GetCurrentUserId(),
                User.FindFirstValue(ClaimTypes.Name) ?? User.Identity?.Name,
                receiveSeparately),
            cancellationToken);
    }

    [HttpPost("{id:guid}/reject")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Reject(Guid id, [FromBody] RejectOrderRequest request, CancellationToken cancellationToken)
    {
        return await SaveOrderChange(
            new RejectPurchaseOrderCommand(
                id,
                request.Reason,
                GetCurrentUserId(),
                User.FindFirstValue(ClaimTypes.Name) ?? User.Identity?.Name),
            cancellationToken);
    }

    private async Task<IActionResult> SaveOrderChange(IRequest command, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var committed = false;
        try
        {
            await mediator.Send(command, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            committed = true;
            return NoContent();
        }
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 })
        {
            return Conflict(new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Detail = "Sipariş veya cari hesap aynı anda güncellendi. İşlemi yeniden deneyin."
            });
        }
        finally
        {
            // The request audit middleware saves with the same context after the controller returns.
            if (!committed)
                dbContext.ChangeTracker.Clear();
        }
    }

    private Guid? GetCurrentUserId()
    {
        var raw = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(raw, out var id) ? id : null;
    }
}


