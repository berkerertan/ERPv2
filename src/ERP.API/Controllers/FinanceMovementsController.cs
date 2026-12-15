using ERP.API.Common;
using ERP.API.Contracts.FinanceMovements;
using ERP.Application.Features.FinanceMovements.Commands.CreateFinanceMovement;
using ERP.Application.Features.FinanceMovements.Commands.DeleteFinanceMovement;
using ERP.Application.Features.FinanceMovements.Commands.UpdateFinanceMovement;
using ERP.Application.Features.FinanceMovements.Queries.GetFinanceMovementById;
using ERP.Application.Features.FinanceMovements.Queries.GetFinanceMovements;
using ERP.Domain.Constants;
using ERP.Infrastructure.Persistence;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/finance-movements")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class FinanceMovementsController(IMediator mediator, ErpDbContext dbContext) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<FinanceMovementDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<FinanceMovementDto>>> GetAll(CancellationToken cancellationToken)
    {
        var response = await mediator.Send(new GetFinanceMovementsQuery(), cancellationToken);
        return Ok(response);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(FinanceMovementDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<FinanceMovementDto>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var response = await mediator.Send(new GetFinanceMovementByIdQuery(id), cancellationToken);
        return Ok(response);
    }

    [HttpPost]
    [ProducesResponseType(typeof(Guid), StatusCodes.Status201Created)]
    public async Task<ActionResult<Guid>> Create([FromBody] CreateFinanceMovementRequest request, CancellationToken cancellationToken)
    {
        var id = await mediator.Send(new CreateFinanceMovementCommand(
            request.CariAccountId,
            request.Type,
            request.Amount,
            request.Description,
            request.ReferenceNo), cancellationToken);

        return Created($"/api/finance-movements/{id}", id);
    }

    [HttpPut("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateFinanceMovementRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        if (await HasStatementMatch(id, cancellationToken)) return Conflict("Önce banka eşleştirmesini kaldırın.");
        var command = new UpdateFinanceMovementCommand(
            id,
            request.CariAccountId,
            request.Type,
            request.Amount,
            request.Description,
            request.ReferenceNo);

        await mediator.Send(command, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        if (await HasStatementMatch(id, cancellationToken)) return Conflict("Önce banka eşleştirmesini kaldırın.");
        await mediator.Send(new DeleteFinanceMovementCommand(id), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    private Task<bool> HasStatementMatch(Guid id, CancellationToken token) =>
        dbContext.BankTransactions.AnyAsync(x => x.FinanceMovementId == id && x.IsStatementMatch, token);
}


