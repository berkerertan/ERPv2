using ERP.Application.Abstractions.Persistence;
using ERP.Domain.Entities;
using ERP.Application.Features.StockMovements.Queries.GetStockMovements;
using ERP.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ERP.Infrastructure.Persistence.Repositories;

public sealed class StockMovementRepository : EfRepository<StockMovement>, IStockMovementRepository
{
    private readonly ErpDbContext _dbContext;

    public StockMovementRepository(ErpDbContext dbContext) : base(dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<IReadOnlyList<StockMovement>> GetTransferAsync(Guid requestId, CancellationToken cancellationToken) =>
        await _dbContext.StockMovements.AsNoTracking().Where(m => m.TransferRequestId == requestId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<StockMovementDto>> SearchAsync(GetStockMovementsQuery request, CancellationToken cancellationToken)
    {
        return await GetStockMovementsQueryHandler.BuildQuery(_dbContext.StockMovements.AsNoTracking(), request)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WarehouseProductBalance>> GetBalancesAsync(Guid? warehouseId, CancellationToken cancellationToken)
    {
        return await _dbContext.StockMovements
            .Where(m => !warehouseId.HasValue || m.WarehouseId == warehouseId.Value)
            .GroupBy(m => new { m.WarehouseId, m.ProductId })
            .Select(group => new WarehouseProductBalance(group.Key.WarehouseId, group.Key.ProductId,
                group.Sum(m => m.Type == StockMovementType.In ? m.Quantity : -m.Quantity)))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<LotPick>> LoadPicksAsync(SalesOrder order, IReadOnlyList<Guid> balanceIds, CancellationToken token)
    {
        return await (from balance in _dbContext.WarehouseLotBalances
            join location in _dbContext.WarehouseLocations on balance.WarehouseLocationId equals location.Id
            join lot in _dbContext.StockLots on balance.StockLotId equals lot.Id
            where balanceIds.Contains(balance.Id) && location.WarehouseId == order.WarehouseId && location.IsActive &&
                balance.TenantAccountId == order.TenantAccountId && location.TenantAccountId == order.TenantAccountId &&
                lot.TenantAccountId == order.TenantAccountId
            select new LotPick(balance, lot.ProductId, lot.ExpiryDate,
                balance.Quantity - _dbContext.SalesLotReservations
                    .Where(r => r.BalanceId == balance.Id && r.SalesOrderId != order.Id && r.TenantAccountId == order.TenantAccountId)
                    .Sum(r => r.Quantity))).ToListAsync(token);
    }

    public async Task<decimal> GetAvailableQuantityAsync(Guid warehouseId, Guid productId, Guid? excludedSalesOrderId, CancellationToken cancellationToken = default)
    {
        var physical = await GetCurrentQuantityAsync(warehouseId, productId, cancellationToken);
        var reserved = await (from item in _dbContext.SalesOrderItems
            join order in _dbContext.SalesOrders on item.SalesOrderId equals order.Id
            where order.WarehouseId == warehouseId && item.ProductId == productId &&
                order.Status == OrderStatus.Draft && order.StockReserved && order.Id != excludedSalesOrderId &&
                item.TenantAccountId == order.TenantAccountId
            select item.Quantity).SumAsync(cancellationToken);
        var placed = await (from balance in _dbContext.WarehouseLotBalances
            join location in _dbContext.WarehouseLocations on balance.WarehouseLocationId equals location.Id
            join lot in _dbContext.StockLots on balance.StockLotId equals lot.Id
            where location.WarehouseId == warehouseId && lot.ProductId == productId &&
                balance.TenantAccountId == location.TenantAccountId && lot.TenantAccountId == balance.TenantAccountId
            select balance.Quantity).SumAsync(cancellationToken);
        var reservedOnShelves = await (from reservation in _dbContext.SalesLotReservations
            join balance in _dbContext.WarehouseLotBalances on reservation.BalanceId equals balance.Id
            join lot in _dbContext.StockLots on balance.StockLotId equals lot.Id
            join order in _dbContext.SalesOrders on reservation.SalesOrderId equals order.Id
            where order.WarehouseId == warehouseId && lot.ProductId == productId && order.Id != excludedSalesOrderId &&
                order.StockReserved && order.Status == OrderStatus.Draft && reservation.TenantAccountId == order.TenantAccountId
            select reservation.Quantity).SumAsync(cancellationToken);
        return physical - placed - (reserved - reservedOnShelves);
    }

    public async Task<decimal> GetCurrentQuantityAsync(Guid warehouseId, Guid productId, CancellationToken cancellationToken = default)
    {
        return await _dbContext.StockMovements
            .Where(x => x.WarehouseId == warehouseId && x.ProductId == productId)
            .SumAsync(x => x.Type == StockMovementType.In ? x.Quantity : -x.Quantity, cancellationToken);
    }

    public async Task<Dictionary<Guid, decimal>> GetLatePostedQuantitiesAsync(Guid warehouseId, Guid[] productIds,
        Guid sessionId, DateTime completedAtUtc, CancellationToken cancellationToken)
    {
        return await _dbContext.StockMovements.AsNoTracking()
            .Where(m => m.WarehouseId == warehouseId && productIds.Contains(m.ProductId) &&
                m.InventoryCountSessionId != sessionId && m.MovementDateUtc <= completedAtUtc && m.CreatedAtUtc > completedAtUtc)
            .GroupBy(m => m.ProductId)
            .Select(group => new
            {
                ProductId = group.Key,
                Quantity = group.Sum(m => m.Type == StockMovementType.In ? m.Quantity : -m.Quantity)
            })
            .ToDictionaryAsync(x => x.ProductId, x => x.Quantity, cancellationToken);
    }

    public async Task AddRangeAsync(IEnumerable<StockMovement> entities, CancellationToken cancellationToken = default)
    {
        var materialized = entities.ToList();
        if (materialized.Count == 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        foreach (var entity in materialized)
        {
            entity.CreatedAtUtc = now;
        }

        await _dbContext.StockMovements.AddRangeAsync(materialized, cancellationToken);
        await _dbContext.SaveChangesAsync(cancellationToken);
    }
}
