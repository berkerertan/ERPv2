using ERP.Domain.Entities;
using ERP.Application.Features.StockMovements.Queries.GetStockMovements;

namespace ERP.Application.Abstractions.Persistence;

public sealed record WarehouseProductBalance(Guid WarehouseId, Guid ProductId, decimal Quantity);

public interface IStockMovementRepository : IRepository<StockMovement>
{
    Task<IReadOnlyList<StockMovement>> GetTransferAsync(Guid requestId, CancellationToken cancellationToken);
    Task<IReadOnlyList<WarehouseProductBalance>> GetBalancesAsync(Guid? warehouseId, CancellationToken cancellationToken);
    Task<IReadOnlyList<StockMovementDto>> SearchAsync(GetStockMovementsQuery request, CancellationToken cancellationToken);
    Task<decimal> GetAvailableQuantityAsync(Guid warehouseId, Guid productId, Guid? excludedSalesOrderId, CancellationToken cancellationToken = default);
    Task<decimal> GetCurrentQuantityAsync(Guid warehouseId, Guid productId, CancellationToken cancellationToken = default);
    Task<Dictionary<Guid, decimal>> GetLatePostedQuantitiesAsync(Guid warehouseId, Guid[] productIds,
        Guid sessionId, DateTime completedAtUtc, CancellationToken cancellationToken);
    Task AddRangeAsync(IEnumerable<StockMovement> entities, CancellationToken cancellationToken = default);
}
