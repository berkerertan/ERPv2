using ERP.Domain.Entities;

namespace ERP.Application.Abstractions.Persistence;

public interface ICariDebtItemRepository : IRepository<CariDebtItem>
{
    Task<IReadOnlyList<CariDebtItem>> GetByCariAccountIdAsync(Guid cariAccountId, CancellationToken cancellationToken = default);
    Task ApplyChangesAsync(Guid cariAccountId, IReadOnlyList<CariDebtItem> additions,
        CariDebtItem? updatedItem = null, Guid? deletedItemId = null, bool replaceExisting = false,
        CancellationToken cancellationToken = default);
}
