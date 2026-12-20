using ERP.Application.Abstractions.Persistence;
using ERP.Application.Common.Exceptions;
using MediatR;

namespace ERP.Application.Features.CariAccounts.Commands.UpdateCariAccount;

public sealed class UpdateCariAccountCommandHandler(ICariAccountRepository repository)
    : IRequestHandler<UpdateCariAccountCommand>
{
    public async Task Handle(UpdateCariAccountCommand request, CancellationToken cancellationToken)
    {
        var account = await repository.GetByIdAsync(request.CariAccountId, cancellationToken)
            ?? throw new NotFoundException("Cari account not found.");

        var codeOwner = await repository.GetByCodeAsync(request.Code, cancellationToken);
        if (codeOwner is not null && codeOwner.Id != account.Id)
        {
            throw new ConflictException("Cari account code already exists.");
        }

        account.Code = request.Code;
        account.Name = request.Name;
        account.Phone = NormalizeText(request.Phone);
        if (request.Email is not null) account.Email = NormalizeText(request.Email);
        if (request.Address is not null) account.Address = NormalizeText(request.Address);
        if (request.TaxNumber is not null) account.TaxNumber = NormalizeText(request.TaxNumber);
        if (request.TaxOffice is not null) account.TaxOffice = NormalizeText(request.TaxOffice);
        if (request.City is not null) account.City = NormalizeText(request.City);
        if (request.ContactPerson is not null) account.ContactPerson = NormalizeText(request.ContactPerson);
        if (request.Notes is not null) account.Notes = NormalizeText(request.Notes);
        account.Type = request.Type;
        account.RiskLimit = request.RiskLimit;
        account.MaturityDays = request.MaturityDays;
        account.SupplierLeadTimeDays = request.SupplierLeadTimeDays;

        await repository.UpdateAsync(account, cancellationToken);
    }

    private static string? NormalizeText(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
