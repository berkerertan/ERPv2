using ERP.Application.Abstractions.Persistence;
using MediatR;

namespace ERP.Application.Features.StockMovements.Queries.GetCriticalStockAlerts;

public sealed class GetCriticalStockAlertsQueryHandler(
    IStockMovementRepository stockMovementRepository,
    IWarehouseRepository warehouseRepository,
    IProductRepository productRepository)
    : IRequestHandler<GetCriticalStockAlertsQuery, IReadOnlyList<CriticalStockAlertDto>>
{
    public async Task<IReadOnlyList<CriticalStockAlertDto>> Handle(GetCriticalStockAlertsQuery request, CancellationToken cancellationToken)
    {
        var balances = await stockMovementRepository.GetBalancesAsync(request.WarehouseId, cancellationToken);
        var warehouses = await warehouseRepository.GetAllAsync(cancellationToken);
        var products = await productRepository.GetAllAsync(cancellationToken);

        var warehouseMap = warehouses.ToDictionary(x => x.Id, x => x.Code);
        var productMap = products.Where(p => p.IsActive && p.CriticalStockLevel > 0).ToDictionary(p => p.Id);
        var recordedBalances = balances.Select(row => (row.WarehouseId, row.ProductId)).ToHashSet();
        var emptyDefaultBalances = productMap.Values
            .Where(p => p.DefaultWarehouseId.HasValue &&
                (!request.WarehouseId.HasValue || request.WarehouseId == p.DefaultWarehouseId) &&
                warehouseMap.ContainsKey(p.DefaultWarehouseId.Value) &&
                !recordedBalances.Contains((p.DefaultWarehouseId.Value, p.Id)))
            .Select(p => new WarehouseProductBalance(p.DefaultWarehouseId!.Value, p.Id, 0m));

        var alerts = balances.Concat(emptyDefaultBalances)
            .Where(x => productMap.TryGetValue(x.ProductId, out var product)
                && x.Quantity <= product.CriticalStockLevel)
            .Select(x =>
            {
                var product = productMap[x.ProductId];
                var missing = product.CriticalStockLevel - x.Quantity;
                return new CriticalStockAlertDto(
                    x.WarehouseId,
                    warehouseMap.TryGetValue(x.WarehouseId, out var whCode) ? whCode : "UNKNOWN",
                    x.ProductId,
                    product.Code,
                    product.Name,
                    x.Quantity,
                    product.CriticalStockLevel,
                    missing > 0 ? missing : 0);
            })
            .OrderBy(x => x.WarehouseCode)
            .ThenBy(x => x.ProductCode)
            .ToList();

        return alerts;
    }
}
