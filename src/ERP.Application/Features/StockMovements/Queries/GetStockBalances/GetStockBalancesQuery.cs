using MediatR;

namespace ERP.Application.Features.StockMovements.Queries.GetStockBalances;

public sealed record GetStockBalancesQuery(Guid? WarehouseId = null) : IRequest<IReadOnlyList<StockReportItemDto>>;
