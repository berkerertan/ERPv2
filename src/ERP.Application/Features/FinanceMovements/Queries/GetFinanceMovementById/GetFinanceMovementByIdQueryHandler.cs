using ERP.Application.Abstractions.Persistence;
using ERP.Application.Common.Exceptions;
using ERP.Application.Features.FinanceMovements.Queries.GetFinanceMovements;
using MediatR;

namespace ERP.Application.Features.FinanceMovements.Queries.GetFinanceMovementById;

public sealed class GetFinanceMovementByIdQueryHandler(IFinanceMovementRepository financeMovementRepository)
    : IRequestHandler<GetFinanceMovementByIdQuery, FinanceMovementDto>
{
    public async Task<FinanceMovementDto> Handle(GetFinanceMovementByIdQuery request, CancellationToken cancellationToken)
    {
        var movements = await financeMovementRepository.GetDtosAsync(request.FinanceMovementId, cancellationToken);
        return movements.SingleOrDefault() ?? throw new NotFoundException("Finance movement not found.");
    }
}
