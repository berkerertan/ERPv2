using ERP.Application.Abstractions.Persistence;
using MediatR;

namespace ERP.Application.Features.StockMovements.Queries.GetStockBalances;

public sealed class GetStockBalancesQueryHandler(
    IStockMovementRepository stockMovementRepository,
    IWarehouseRepository warehouseRepository,
    IProductRepository productRepository)
    : IRequestHandler<GetStockBalancesQuery, IReadOnlyList<StockReportItemDto>>
{
    public async Task<IReadOnlyList<StockReportItemDto>> Handle(GetStockBalancesQuery request, CancellationToken cancellationToken)
    {
        var balances = await stockMovementRepository.GetBalancesAsync(request.WarehouseId, cancellationToken);
        if (balances.Count == 0) return [];
        var warehouses = (await warehouseRepository.GetAllAsync(cancellationToken)).ToDictionary(x => x.Id);
        var products = (await productRepository.GetAllAsync(cancellationToken)).ToDictionary(x => x.Id);

        return balances
            .Select(row =>
            {
                var balance = row.Quantity;

                var product = products.TryGetValue(row.ProductId, out var p)
                    ? p
                    : null;

                var warehouse = warehouses.TryGetValue(row.WarehouseId, out var w)
                    ? w
                    : null;

                var unitPrice = product?.DefaultSalePrice ?? 0m;

                return new StockReportItemDto(
                    row.ProductId,
                    product?.Name ?? "UNKNOWN",
                    product?.BarcodeEan13 ?? string.Empty,
                    warehouse?.Name ?? "UNKNOWN",
                    balance,
                    product?.Unit ?? "EA",
                    balance * unitPrice);
            })
            .OrderBy(x => x.WarehouseName)
            .ThenBy(x => x.ProductName)
            .ToList();
    }
}
