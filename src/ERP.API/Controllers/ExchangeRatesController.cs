using ERP.API.Common;
using ERP.Application.Abstractions.Security;
using ERP.Domain.Entities;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/accounting/exchange-rates")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class ExchangeRatesController(ErpDbContext dbContext, ICurrentTenantService currentTenant) : ControllerBase
{
    public sealed record RateRequest(DateOnly RateDate, string SourceCurrency, string TargetCurrency, decimal Rate);
    public sealed record RateDto(DateOnly RateDate, string SourceCurrency, string TargetCurrency, decimal Rate);

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<RateDto>>> List(
        DateOnly? from, DateOnly? to, CancellationToken token)
    {
        if (currentTenant.TenantId is not Guid tenantId) return Forbid();
        if (from > to) return BadRequest("Başlangıç tarihi bitiş tarihinden sonra olamaz.");

        var query = dbContext.ExchangeRates.AsNoTracking().Where(x => x.TenantAccountId == tenantId);
        if (from.HasValue) query = query.Where(x => x.RateDate >= from.Value);
        if (to.HasValue) query = query.Where(x => x.RateDate <= to.Value);
        return Ok(await query.OrderByDescending(x => x.RateDate)
            .ThenBy(x => x.SourceCurrency).ThenBy(x => x.TargetCurrency)
            .Take(1000).Select(x => new RateDto(x.RateDate, x.SourceCurrency, x.TargetCurrency, x.Rate))
            .ToListAsync(token));
    }

    [HttpPut]
    public async Task<ActionResult<RateDto>> Save(RateRequest request, CancellationToken token)
    {
        if (currentTenant.TenantId is not Guid tenantId) return Forbid();
        var source = NormalizeCurrency(request.SourceCurrency);
        var target = NormalizeCurrency(request.TargetCurrency);
        if (source is null || target is null || source == target || request.RateDate == default ||
            request.Rate <= 0 || request.Rate >= 10_000_000_000m ||
            decimal.Round(request.Rate, 8) != request.Rate)
            return BadRequest("Geçerli tarih, farklı para birimleri ve en fazla sekiz ondalıklı pozitif kur giriniz.");

        var row = await dbContext.ExchangeRates.SingleOrDefaultAsync(x => x.TenantAccountId == tenantId &&
            x.RateDate == request.RateDate && x.SourceCurrency == source && x.TargetCurrency == target, token);
        if (row is null)
        {
            row = new ExchangeRate
            {
                TenantAccountId = tenantId, RateDate = request.RateDate,
                SourceCurrency = source, TargetCurrency = target
            };
            dbContext.ExchangeRates.Add(row);
        }
        row.Rate = request.Rate;
        row.UpdatedAtUtc = DateTime.UtcNow;
        try
        {
            await dbContext.SaveChangesAsync(token);
        }
        catch (DbUpdateException)
        {
            return Conflict("Kur kaydedilemedi. Listeyi yenileyip tekrar deneyiniz.");
        }
        return Ok(new RateDto(row.RateDate, source, target, row.Rate));
    }

    private static string? NormalizeCurrency(string? currency)
    {
        var normalized = currency?.Trim().ToUpperInvariant();
        return normalized is { Length: 3 } && normalized.All(char.IsAsciiLetterUpper) ? normalized : null;
    }
}
