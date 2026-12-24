using MediatR;

namespace ERP.Application.Features.SalesOrders.Commands.ApproveSalesOrder;

public sealed record ApproveSalesOrderCommand(
    Guid SalesOrderId,
    Guid? ApprovedByUserId,
    string? ApprovedByUserName, IReadOnlyList<SalesPick>? Picks = null) : IRequest;

public sealed record SalesPick(Guid BalanceId, decimal Quantity);
