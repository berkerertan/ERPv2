using System.Globalization;
using System.Net;
using System.Xml;
using System.Xml.Linq;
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
public sealed class ExchangeRatesController(ErpDbContext dbContext, ICurrentTenantService currentTenant, IHttpClientFactory httpClientFactory) : ControllerBase
{
    public sealed record RateRequest(DateOnly RateDate, string SourceCurrency, string TargetCurrency, decimal Rate);
    public sealed record RateDto(DateOnly RateDate, string SourceCurrency, string TargetCurrency, decimal Rate);

    public sealed record OfficialRateDto(string Currency, decimal Buying, decimal Selling);

    [HttpGet("tcmb")]
    public async Task<ActionResult<IReadOnlyList<OfficialRateDto>>> OfficialRates(DateOnly date, CancellationToken token)
    {
        if (currentTenant.TenantId is null) return Forbid();
        if (date < new DateOnly(2005, 1, 1) || date > DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3)))
            return BadRequest("Geçerli bir kur tarihi seçiniz (2005 ve sonrası).");

        try
        {
            using var client = httpClientFactory.CreateClient("TcmbExchangeRates");
            var path = date.ToString("yyyyMM/ddMMyyyy", CultureInfo.InvariantCulture) + ".xml";
            using var response = await client.GetAsync(path, token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return NotFound("Seçilen tarihte TCMB kur bülteni bulunamadı.");
            if (!response.IsSuccessStatusCode)
                return StatusCode(503, "TCMB kur bilgisine şu anda ulaşılamıyor.");

            using var content = await response.Content.ReadAsStreamAsync(token);
            using var reader = XmlReader.Create(content, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 256 * 1024,
                Async = true
            });
            var document = await XDocument.LoadAsync(reader, LoadOptions.None, token);
            var root = document.Root;
            if (root?.Name.LocalName != "Tarih_Date" ||
                !DateOnly.TryParseExact((string?)root.Attribute("Tarih"), "dd.MM.yyyy",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var actualDate) || actualDate != date)
                return StatusCode(502, "TCMB kur bülteninin tarihi doğrulanamadı.");

            var rates = new List<OfficialRateDto>();
            foreach (var row in root.Elements("Currency"))
            {
                var currency = NormalizeCurrency((string?)row.Attribute("CurrencyCode"));
                if (currency is null || currency == "TRY" ||
                    !decimal.TryParse(row.Element("Unit")?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var unit) || unit <= 0 ||
                    !decimal.TryParse(row.Element("ForexBuying")?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var buying) ||
                    !decimal.TryParse(row.Element("ForexSelling")?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var selling) ||
                    buying <= 0 || selling <= 0) continue;
                rates.Add(new OfficialRateDto(currency, buying / unit, selling / unit));
            }
            if (rates.Count == 0 || rates.Select(x => x.Currency).Distinct().Count() != rates.Count)
                return StatusCode(502, "TCMB kur bülteni geçersiz.");
            return Ok(rates);
        }
        catch (Exception exception) when (exception is HttpRequestException or XmlException ||
            exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            return StatusCode(503, "TCMB kur bilgisi alınamadı. Tekrar deneyiniz.");
        }
    }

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
