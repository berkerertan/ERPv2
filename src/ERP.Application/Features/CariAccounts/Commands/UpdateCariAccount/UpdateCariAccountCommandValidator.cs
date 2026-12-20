using FluentValidation;

namespace ERP.Application.Features.CariAccounts.Commands.UpdateCariAccount;

public sealed class UpdateCariAccountCommandValidator : AbstractValidator<UpdateCariAccountCommand>
{
    public UpdateCariAccountCommandValidator()
    {
        RuleFor(x => x.CariAccountId).NotEmpty();
        RuleFor(x => x.Code).NotEmpty().MaximumLength(25);
        RuleFor(x => x.Name).NotEmpty().MaximumLength(150);
        RuleFor(x => x.Phone)
            .MaximumLength(30)
            .Matches(@"^[0-9+\-() ]+$")
            .When(x => !string.IsNullOrWhiteSpace(x.Phone));
        RuleFor(x => x.Email).MaximumLength(254);
        RuleFor(x => x.Address).MaximumLength(500);
        RuleFor(x => x.TaxNumber).MaximumLength(11);
        RuleFor(x => x.TaxOffice).MaximumLength(100);
        RuleFor(x => x.City).MaximumLength(100);
        RuleFor(x => x.ContactPerson).MaximumLength(150);
        RuleFor(x => x.Notes).MaximumLength(1000);
        RuleFor(x => x.Email).EmailAddress().When(x => !string.IsNullOrWhiteSpace(x.Email));
        RuleFor(x => x.TaxNumber).Matches(@"^(\d{10}|\d{11})$").When(x => !string.IsNullOrWhiteSpace(x.TaxNumber));
        RuleFor(x => x.Type).IsInEnum();
        RuleFor(x => x.RiskLimit).GreaterThanOrEqualTo(0);
        RuleFor(x => x.MaturityDays).InclusiveBetween(0, 365);
        RuleFor(x => x.SupplierLeadTimeDays).InclusiveBetween(0, 120);
    }
}
