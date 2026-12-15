using System.Data;
using ERP.API.Common;
using ERP.Domain.Entities;
using ERP.Domain.Enums;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/fixed-assets")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class FixedAssetsController(ErpDbContext db) : ControllerBase
{
    public sealed record AssetRequest(string Name, string Category, DateOnly PurchaseDate,
        decimal PurchaseCost, int UsefulLifeYears, string Method, string Location);
    public sealed record DepreciationRequest(int Period);
    public sealed record JournalRequest(Guid ExpenseAccountId, Guid AccumulatedAccountId);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken token)
    {
        var assets = await db.FixedAssets.AsNoTracking().Include(a => a.Depreciations)
            .OrderByDescending(a => a.PurchaseDate).ToListAsync(token);
        return Ok(assets.Select(Map));
    }

    [HttpGet("reconciliation")]
    public async Task<IActionResult> Reconcile([FromQuery] DateOnly asOf, CancellationToken token)
    {
        if (asOf == default || asOf > Today) return BadRequest("Geçerli bir rapor tarihi seçin.");
        var periods = await (
            from asset in db.FixedAssets.AsNoTracking()
            from period in asset.Depreciations
            join entry in db.JournalEntries on period.JournalEntryId equals (Guid?)entry.Id into entries
            from entry in entries.DefaultIfEmpty()
            where asset.PurchaseDate <= asOf && period.Amount > 0
            select new
            {
                asset.Id, asset.Name, asset.PurchaseDate, period.Period, period.Amount,
                JournalEntryId = (Guid?)entry.Id, VoucherNo = entry.VoucherNo, State = (JournalEntryStatus?)entry.Status
            }).ToListAsync(token);
        var rows = periods.Select(p => new
        {
            assetId = p.Id, assetName = p.Name, p.Period, periodDate = p.PurchaseDate.AddYears(p.Period), p.Amount,
            p.JournalEntryId, p.VoucherNo,
            status = p.State switch
            {
                JournalEntryStatus.Posted => "Posted",
                JournalEntryStatus.Draft => "Draft",
                JournalEntryStatus.Reversed => "Reversed",
                _ => "Missing"
            }
        }).Where(p => p.periodDate <= asOf).OrderBy(p => p.periodDate).ThenBy(p => p.assetName).ToList();
        var recorded = rows.Sum(p => p.Amount);
        var posted = rows.Where(p => p.status == "Posted").Sum(p => p.Amount);
        return Ok(new { asOf, recorded, posted, open = recorded - posted, rows });
    }

    [HttpPost]
    public async Task<IActionResult> Create(AssetRequest request, CancellationToken token)
    {
        if (request.Name.Trim().Length is 0 or > 150 || request.Location.Length > 150 ||
            request.PurchaseDate == default || request.PurchaseDate > Today ||
            request.UsefulLifeYears is < 1 or > 100 || request.PurchaseCost <= 0 ||
            request.PurchaseCost > 9999999999999999.99m || decimal.Round(request.PurchaseCost, 2) != request.PurchaseCost ||
            request.Method is not ("StraightLine" or "DecliningBalance") ||
            request.Category is not ("Makine & Teçhizat" or "Taşıtlar" or "Demirbaş & IT" or "Depo Altyapı"))
            return BadRequest("Sabit kıymet bilgileri geçersiz.");
        var asset = new FixedAsset
        {
            Name = request.Name.Trim(), Category = request.Category, PurchaseDate = request.PurchaseDate,
            PurchaseCost = request.PurchaseCost, UsefulLifeYears = request.UsefulLifeYears,
            Method = request.Method, Location = request.Location.Trim()
        };
        db.FixedAssets.Add(asset);
        await db.SaveChangesAsync(token);
        return StatusCode(StatusCodes.Status201Created, Map(asset));
    }

    [HttpPost("{id:guid}/depreciate")]
    public async Task<IActionResult> Depreciate(Guid id, DepreciationRequest request, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var asset = await db.FixedAssets.Include(a => a.Depreciations).SingleOrDefaultAsync(a => a.Id == id, token);
        if (asset is null) return NotFound();
        if (asset.Depreciations.Any(p => p.Period == request.Period)) return Ok(Map(asset));
        if (request.Period != NextPeriod(asset))
            return Conflict("Kaydedilebilecek bir sonraki amortisman dönemi seçilmelidir.");
        var remaining = asset.PurchaseCost - asset.Depreciations.Sum(p => p.Amount);
        var annual = asset.Method == "StraightLine" ? asset.PurchaseCost / asset.UsefulLifeYears : remaining * 2 / asset.UsefulLifeYears;
        var amount = request.Period == asset.UsefulLifeYears ? remaining : Math.Min(remaining, decimal.Round(annual, 2));
        db.Set<FixedAssetDepreciation>().Add(new FixedAssetDepreciation
        {
            FixedAssetId = asset.Id, Period = request.Period, Amount = amount
        });
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Ok(Map(asset));
    }

    [HttpPost("{id:guid}/depreciations/{period:int}/journal")]
    public async Task<IActionResult> CreateDepreciationJournal(Guid id, int period, JournalRequest request, CancellationToken token)
    {
        if (request.ExpenseAccountId == request.AccumulatedAccountId)
            return BadRequest("Borç ve alacak için farklı hesaplar seçin.");
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var asset = await db.FixedAssets.Include(a => a.Depreciations).SingleOrDefaultAsync(a => a.Id == id, token);
        var depreciation = asset?.Depreciations.SingleOrDefault(p => p.Period == period);
        if (asset is null || depreciation is null) return NotFound();
        if (depreciation.Amount <= 0) return Conflict("Sıfır tutarlı dönem için fiş oluşturulamaz.");
        if (depreciation.JournalEntryId.HasValue)
        {
            var linked = await db.JournalEntries.Include(j => j.Lines).SingleOrDefaultAsync(j => j.Id == depreciation.JournalEntryId.Value, token);
            if (linked is not null)
            {
                if (linked.Lines.Any(l => l.ChartOfAccountId == request.ExpenseAccountId && l.Debit == depreciation.Amount) &&
                    linked.Lines.Any(l => l.ChartOfAccountId == request.AccumulatedAccountId && l.Credit == depreciation.Amount))
                    return Ok(linked.Id);
                return Conflict("Dönem için başka hesaplarla fiş kaydedilmiş.");
            }
        }
        if (await db.ChartOfAccounts.CountAsync(a => a.IsActive &&
            (a.Id == request.ExpenseAccountId || a.Id == request.AccumulatedAccountId), token) != 2)
            return BadRequest("Hesap planından iki aktif hesap seçin.");

        var entry = new JournalEntry
        {
            VoucherNo = $"AMR-{depreciation.Id:N}"[..30],
            EntryDateUtc = asset.PurchaseDate.AddYears(period).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            Description = $"{asset.Name} · {period}. dönem amortismanı",
            Lines =
            [
                new JournalEntryLine { ChartOfAccountId = request.ExpenseAccountId, Debit = depreciation.Amount },
                new JournalEntryLine { ChartOfAccountId = request.AccumulatedAccountId, Credit = depreciation.Amount }
            ]
        };
        db.JournalEntries.Add(entry);
        depreciation.JournalEntryId = entry.Id;
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Ok(entry.Id);
    }

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    private static int? NextPeriod(FixedAsset asset)
    {
        var next = asset.Depreciations.Count + 1;
        return next <= asset.UsefulLifeYears && asset.PurchaseDate.AddYears(next) <= Today &&
            asset.Depreciations.Sum(p => p.Amount) < asset.PurchaseCost ? next : null;
    }

    private static object Map(FixedAsset asset) => new
    {
        asset.Id, assetNo = $"SK-{asset.Id:N}", asset.Name, asset.Category, asset.PurchaseDate, asset.PurchaseCost,
        asset.UsefulLifeYears, asset.Method, accumulatedDepreciation = asset.Depreciations.Sum(p => p.Amount),
        asset.Location, status = "Active", nextDepreciationPeriod = NextPeriod(asset),
        depreciationHistory = asset.Depreciations.OrderBy(p => p.Period).Select(p => new { p.Period, p.Amount, p.CreatedAtUtc, p.JournalEntryId })
    };
}
