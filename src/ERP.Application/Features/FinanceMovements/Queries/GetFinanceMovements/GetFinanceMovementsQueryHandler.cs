using ERP.Application.Abstractions.Persistence;
using MediatR;

namespace ERP.Application.Features.FinanceMovements.Queries.GetFinanceMovements;

public sealed class GetFinanceMovementsQueryHandler(IFinanceMovementRepository financeMovementRepository)
    : IRequestHandler<GetFinanceMovementsQuery, IReadOnlyList<FinanceMovementDto>>
{
    public async Task<IReadOnlyList<FinanceMovementDto>> Handle(GetFinanceMovementsQuery request, CancellationToken cancellationToken)
    {
        return await financeMovementRepository.GetDtosAsync(null, cancellationToken);
    }
}
