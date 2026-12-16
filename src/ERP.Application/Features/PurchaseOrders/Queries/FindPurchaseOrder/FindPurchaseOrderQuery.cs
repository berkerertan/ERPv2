using ERP.Application.Abstractions.Persistence;
using ERP.Application.Common.Exceptions;
using MediatR;

namespace ERP.Application.Features.PurchaseOrders.Queries.FindPurchaseOrder;

public sealed record PurchaseOrderReferenceDto(Guid Id, Guid SupplierCariAccountId, Guid WarehouseId);

public sealed record FindPurchaseOrderQuery(string OrderNo) : IRequest<PurchaseOrderReferenceDto>;

public sealed class FindPurchaseOrderQueryHandler(IPurchaseOrderRepository purchaseOrderRepository)
    : IRequestHandler<FindPurchaseOrderQuery, PurchaseOrderReferenceDto>
{
    public async Task<PurchaseOrderReferenceDto> Handle(FindPurchaseOrderQuery request, CancellationToken cancellationToken)
    {
        var order = await purchaseOrderRepository.GetByOrderNoAsync(request.OrderNo, cancellationToken)
            ?? throw new NotFoundException("Purchase order not found.");
        return new PurchaseOrderReferenceDto(order.Id, order.SupplierCariAccountId, order.WarehouseId);
    }
}
