using ERP.Application.Abstractions.Persistence;
using ERP.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ERP.Infrastructure.Persistence.Repositories;

public sealed class CariDebtItemRepository : EfRepository<CariDebtItem>, ICariDebtItemRepository
{
    private readonly ErpDbContext _dbContext;

    public CariDebtItemRepository(ErpDbContext dbContext) : base(dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<IReadOnlyList<CariDebtItem>> GetByCariAccountIdAsync(Guid cariAccountId, CancellationToken cancellationToken = default)
    {
        return await _dbContext.CariDebtItems
            .AsNoTracking()
            .Where(x => x.CariAccountId == cariAccountId)
            .OrderByDescending(x => x.TransactionDate)
            .ThenByDescending(x => x.CreatedAtUtc)
            .ThenByDescending(x => x.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task ApplyChangesAsync(Guid cariAccountId, IReadOnlyList<CariDebtItem> additions,
        CariDebtItem? updatedItem = null, Guid? deletedItemId = null, bool replaceExisting = false,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        var account = _dbContext.CariAccounts.Where(x => x.Id == cariAccountId);
        // Acquire the account row lock before reading the legacy running balance.
        if (await account.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.CurrentBalance, x => x.CurrentBalance), cancellationToken) == 0)
            throw new ERP.Application.Common.Exceptions.NotFoundException("Cari account not found.");

        var items = _dbContext.CariDebtItems.Where(x => x.CariAccountId == cariAccountId);
        Task<decimal> LatestBalance() => items.AsNoTracking()
            .OrderByDescending(x => x.TransactionDate).ThenByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Select(x => x.RemainingBalance).FirstOrDefaultAsync(cancellationToken);
        var previousBalance = await LatestBalance();

        if (replaceExisting || deletedItemId.HasValue)
        {
            var removed = await items.Where(x => replaceExisting || x.Id == deletedItemId).ToListAsync(cancellationToken);
            foreach (var item in removed) item.MarkAsDeleted();
        }
        if (updatedItem is not null) updatedItem.UpdatedAtUtc = DateTime.UtcNow;
        _dbContext.CariDebtItems.AddRange(additions);
        await _dbContext.SaveChangesAsync(cancellationToken);

        var delta = await LatestBalance() - previousBalance;
        if (delta != 0m)
        {
            var now = DateTime.UtcNow;
            await account.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.CurrentBalance, x => x.CurrentBalance + delta)
                .SetProperty(x => x.UpdatedAtUtc, now), cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }
}
