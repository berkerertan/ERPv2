using ERP.Application.Abstractions.Persistence;
using ERP.Domain.Entities;
using ERP.Application.Features.FinanceMovements.Queries.GetFinanceMovements;
using Microsoft.EntityFrameworkCore;

namespace ERP.Infrastructure.Persistence.Repositories;

public sealed class FinanceMovementRepository : EfRepository<FinanceMovement>, IFinanceMovementRepository
{
    private readonly ErpDbContext _dbContext;

    public FinanceMovementRepository(ErpDbContext dbContext) : base(dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<IReadOnlyList<FinanceMovementDto>> GetDtosAsync(Guid? id, CancellationToken cancellationToken = default)
    {
        return await _dbContext.FinanceMovements.AsNoTracking()
            .Where(row => !id.HasValue || row.Id == id.Value)
            .OrderByDescending(row => row.MovementDateUtc).ThenBy(row => row.Id)
            .Select(row => new FinanceMovementDto(row.Id, row.CariAccountId, row.Type, row.Amount, row.MovementDateUtc,
                row.Description, row.ReferenceNo,
                _dbContext.CheckNotes.Any(note => note.TenantAccountId == row.TenantAccountId && note.RelatedFinanceMovementId == row.Id) ? "CheckNote" :
                _dbContext.BankTransactions.Any(tx => tx.TenantAccountId == row.TenantAccountId && tx.FinanceMovementId == row.Id && tx.IsStatementMatch) ? "BankMatch" :
                _dbContext.BankTransactions.Any(tx => tx.TenantAccountId == row.TenantAccountId && tx.FinanceMovementId == row.Id) ? "Bank" :
                _dbContext.CashTransactions.Any(tx => tx.TenantAccountId == row.TenantAccountId && tx.FinanceMovementId == row.Id) ? "Cash" : null, row.Currency, row.OriginalAmount, row.ExchangeRate))
            .ToListAsync(cancellationToken);
    }
}
