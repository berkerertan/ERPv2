using ERP.Application.Abstractions.Persistence;
using ERP.Domain.Entities;
using MediatR;

namespace ERP.Application.Features.StockMovements.Queries.GetStockMovements;

public sealed class GetStockMovementsQueryHandler(IStockMovementRepository stockMovementRepository)
    : IRequestHandler<GetStockMovementsQuery, IReadOnlyList<StockMovementDto>>
{
    public Task<IReadOnlyList<StockMovementDto>> Handle(GetStockMovementsQuery request, CancellationToken cancellationToken) =>
        stockMovementRepository.SearchAsync(request, cancellationToken);

    public static IQueryable<StockMovementDto> BuildQuery(IQueryable<StockMovement> query, GetStockMovementsQuery request)
    {
        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var search = request.Search.Trim().ToUpperInvariant();
            query = query.Where(x => x.ReferenceNo != null && x.ReferenceNo.ToUpper().Contains(search));
        }

        if (request.WarehouseId.HasValue)
        {
            query = query.Where(x => x.WarehouseId == request.WarehouseId.Value);
        }

        if (request.ProductId.HasValue)
        {
            query = query.Where(x => x.ProductId == request.ProductId.Value);
        }

        if (request.Type.HasValue)
        {
            query = query.Where(x => x.Type == request.Type.Value);
        }

        if (request.Reason.HasValue)
        {
            query = query.Where(x => x.Reason == request.Reason.Value);
        }

        if (request.FromUtc.HasValue)
        {
            query = query.Where(x => x.MovementDateUtc >= request.FromUtc.Value);
        }

        if (request.ToUtc.HasValue)
        {
            query = query.Where(x => x.MovementDateUtc <= request.ToUtc.Value);
        }

        query = string.Equals(request.SortDir, "asc", StringComparison.OrdinalIgnoreCase)
            ? query.OrderBy(x => x.MovementDateUtc).ThenBy(x => x.Id)
            : query.OrderByDescending(x => x.MovementDateUtc).ThenByDescending(x => x.Id);

        var page = request.Page <= 0 ? 1 : request.Page;
        var pageSize = request.PageSize <= 0 ? 50 : Math.Min(request.PageSize, 200);

        var offset = (long)(page - 1) * pageSize;
        if (offset > int.MaxValue) query = query.Where(_ => false);

        return query
            .Skip((int)Math.Min(offset, int.MaxValue))
            .Take(pageSize)
            .Select(x => new StockMovementDto(
                x.Id,
                x.WarehouseId,
                x.ProductId,
                x.Type,
                x.Reason,
                x.ReasonNote,
                x.ProofImageUrl,
                x.Quantity,
                x.UnitPrice,
                x.MovementDateUtc,
                x.ReferenceNo,
                x.TransferRequestId,
                x.ReversesTransferId));
    }
}
