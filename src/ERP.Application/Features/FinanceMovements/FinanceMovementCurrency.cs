using ERP.Application.Common.Exceptions;

namespace ERP.Application.Features.FinanceMovements;

internal static class FinanceMovementCurrency
{
    public static (string Currency, decimal Amount, decimal? OriginalAmount, decimal? Rate) Convert(decimal amount, string? currency, decimal? rate)
    {
        var code = currency?.Trim().ToUpperInvariant();
        if (code is not { Length: 3 } || !code.All(char.IsAsciiLetterUpper))
            throw new ConflictException("Geçerli para birimi giriniz.");
        if (code == "TRY")
        {
            if (rate.HasValue && rate != 1m) throw new ConflictException("TL işleminin kuru 1 olmalıdır.");
            return (code, amount, null, null);
        }
        if (rate is null or <= 0 or >= 10_000_000_000m || decimal.Round(rate.Value, 8) != rate.Value)
            throw new ConflictException("Döviz işlemi için geçerli kur giriniz.");
        if (amount >= 10_000_000_000_000_000m / rate.Value)
            throw new ConflictException("TL karşılığı geçerli tutar aralığında olmalıdır.");
        var converted = decimal.Round(amount * rate.Value, 2, MidpointRounding.AwayFromZero);
        if (converted <= 0 || converted >= 10_000_000_000_000_000m)
            throw new ConflictException("TL karşılığı geçerli tutar aralığında olmalıdır.");
        return (code, converted, amount, rate);
    }
}
