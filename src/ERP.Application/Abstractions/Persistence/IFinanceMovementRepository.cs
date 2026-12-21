using ERP.Domain.Entities;
using ERP.Application.Features.FinanceMovements.Queries.GetFinanceMovements;

namespace ERP.Application.Abstractions.Persistence;

public interface IFinanceMovementRepository : IRepository<FinanceMovement>
{
    Task<IReadOnlyList<FinanceMovementDto>> GetDtosAsync(Guid? id, CancellationToken cancellationToken = default);
}
