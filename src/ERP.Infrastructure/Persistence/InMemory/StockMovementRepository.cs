using ERP.Application.Abstractions.Persistence;
using ERP.Domain.Entities;
using ERP.Application.Features.StockMovements.Queries.GetStockMovements;
using ERP.Domain.Enums;

namespace ERP.Infrastructure.Persistence.InMemory;

public sealed class StockMovementRepository : InMemoryRepository<StockMovement>, IStockMovementRepository
{
    private readonly InMemoryDataStore _store;

    public StockMovementRepository(InMemoryDataStore store) : base(store)
    {
        _store = store;
    }

    protected override List<StockMovement> Entities => _store.StockMovements;

    public Task<IReadOnlyList<StockMovement>> GetTransferAsync(Guid requestId, CancellationToken cancellationToken)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<StockMovement> movements = Entities.Where(m => !m.IsDeleted && m.TransferRequestId == requestId).ToList();
            return Task.FromResult(movements);
        }
    }

    public async Task<IReadOnlyList<StockMovementDto>> SearchAsync(GetStockMovementsQuery request, CancellationToken cancellationToken)
    {
        var rows = await GetAllAsync(cancellationToken);
        return GetStockMovementsQueryHandler.BuildQuery(rows.AsQueryable(), request).ToList();
    }

    public Task<IReadOnlyList<WarehouseProductBalance>> GetBalancesAsync(Guid? warehouseId, CancellationToken cancellationToken)
    {
        lock (_store.SyncRoot)
        {
            IReadOnlyList<WarehouseProductBalance> balances = Entities.Where(m => !m.IsDeleted &&
                (!warehouseId.HasValue || m.WarehouseId == warehouseId.Value))
                .GroupBy(m => new { m.WarehouseId, m.ProductId })
                .Select(group => new WarehouseProductBalance(group.Key.WarehouseId, group.Key.ProductId,
                    group.Sum(m => m.Type == StockMovementType.In ? m.Quantity : -m.Quantity)))
                .ToList();
            return Task.FromResult(balances);
        }
    }

    public Task<IReadOnlyList<LotPick>> LoadPicksAsync(SalesOrder order, IReadOnlyList<Guid> balanceIds, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<LotPick>>([]);

    public Task<decimal> GetAvailableQuantityAsync(Guid warehouseId, Guid productId, Guid? excludedSalesOrderId, CancellationToken cancellationToken = default) => GetCurrentQuantityAsync(warehouseId, productId, cancellationToken);

    public Task<decimal> GetCurrentQuantityAsync(Guid warehouseId, Guid productId, CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var balance = Entities
                .Where(x => !x.IsDeleted && x.WarehouseId == warehouseId && x.ProductId == productId)
                .Sum(x => x.Type == StockMovementType.In ? x.Quantity : -x.Quantity);

            return Task.FromResult(balance);
        }
    }

    public Task<Dictionary<Guid, decimal>> GetLatePostedQuantitiesAsync(Guid warehouseId, Guid[] productIds,
        Guid sessionId, DateTime completedAtUtc, CancellationToken cancellationToken)
    {
        lock (_store.SyncRoot)
        {
            return Task.FromResult(Entities
                .Where(m => !m.IsDeleted && m.WarehouseId == warehouseId && productIds.Contains(m.ProductId) &&
                    m.InventoryCountSessionId != sessionId && m.MovementDateUtc <= completedAtUtc && m.CreatedAtUtc > completedAtUtc)
                .GroupBy(m => m.ProductId)
                .ToDictionary(group => group.Key, group => group.Sum(m => m.Type == StockMovementType.In ? m.Quantity : -m.Quantity)));
        }
    }

    public Task AddRangeAsync(IEnumerable<StockMovement> entities, CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var now = DateTime.UtcNow;
            foreach (var entity in entities)
            {
                entity.CreatedAtUtc = now;
                Entities.Add(entity);
            }
        }

        return Task.CompletedTask;
    }
}
