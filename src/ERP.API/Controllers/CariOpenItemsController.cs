using ERP.API.Common;
using ERP.Application.Features.FinanceMovements;
using ERP.Domain.Entities;
using ERP.Domain.Enums;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/cari-accounts/{cariId:guid}/open-items")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class CariOpenItemsController(ErpDbContext db) : ControllerBase
{
    public sealed record CreateRequest(FinanceMovementType SettlementType, string DocumentNo, DateOnly DocumentDate,
        DateOnly DueDate, string Currency, decimal Amount, decimal? ExchangeRate);
    public sealed record AllocateRequest(Guid FinanceMovementId, decimal Amount);
    public sealed record ItemDto(Guid Id, string DocumentNo, DateOnly DocumentDate, DateOnly DueDate,
        FinanceMovementType SettlementType, string Currency, decimal OriginalAmount, decimal ExchangeRate,
        decimal TryAmount, decimal SettledAmount, decimal RemainingAmount, Guid? InvoiceId);

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ItemDto>>> List(Guid cariId, CancellationToken token)
    {
        if (!await db.CariAccounts.AnyAsync(x => x.Id == cariId, token)) return NotFound();
        return Ok(await db.CariOpenItems.AsNoTracking().Where(x => x.CariAccountId == cariId)
            .OrderBy(x => x.DueDate).ThenBy(x => x.Id)
            .Select(x => new ItemDto(x.Id, x.DocumentNo, x.DocumentDate, x.DueDate, x.SettlementType,
                x.Currency, x.OriginalAmount, x.ExchangeRate, x.TryAmount, x.SettledAmount,
                x.OriginalAmount - x.SettledAmount, x.InvoiceId)).ToListAsync(token));
    }

    public sealed record ValuationRow(Guid Id, string DocumentNo, DateOnly DueDate, string Currency,
        decimal RemainingAmount, decimal BookedTryAmount, decimal? Rate, decimal? ValuedTryAmount, decimal? Difference);

    [HttpGet("valuation")]
    public async Task<IActionResult> Valuation(Guid cariId, DateOnly date, CancellationToken token)
    {
        if (date == default || date > DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3)))
            return BadRequest("Geçerli kur tarihi seçiniz.");
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        var account = await db.CariAccounts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == cariId, token);
        if (account is null) return NotFound();
        var items = await db.CariOpenItems.AsNoTracking().Where(x => x.CariAccountId == cariId &&
            x.TenantAccountId == account.TenantAccountId && x.DocumentDate <= date)
            .OrderBy(x => x.DueDate).ToListAsync(token);
        items = items.Where(x => x.OriginalAmount > x.SettledAmount).ToList();
        var ids = items.Select(x => x.Id).ToArray();
        var settlements = await db.CariOpenItemSettlements.AsNoTracking().Where(x =>
            x.TenantAccountId == account.TenantAccountId && ids.Contains(x.OpenItemId)).ToListAsync(token);
        var booked = settlements.GroupBy(x => x.OpenItemId).ToDictionary(g => g.Key, g => g.Sum(x => x.BookedTryAmount));
        var rates = await db.ExchangeRates.AsNoTracking().Where(x => x.TenantAccountId == account.TenantAccountId &&
            x.RateDate == date && x.TargetCurrency == "TRY").ToDictionaryAsync(x => x.SourceCurrency, x => x.Rate, token);
        var rows = new List<ValuationRow>();
        foreach (var item in items)
        {
            var remaining = item.OriginalAmount - item.SettledAmount;
            var book = item.TryAmount - booked.GetValueOrDefault(item.Id);
            decimal? rate = item.Currency == "TRY" ? 1m : rates.TryGetValue(item.Currency, out var found) ? found : null;
            decimal? value = rate.HasValue && remaining < 10_000_000_000_000_000m / rate.Value
                ? Round(remaining * rate.Value) : null;
            rows.Add(new ValuationRow(item.Id, item.DocumentNo, item.DueDate, item.Currency, remaining,
                Sign(item.SettlementType) * book, rate, value.HasValue ? Sign(item.SettlementType) * value : null,
                value.HasValue ? Sign(item.SettlementType) * (value - book) : null));
        }
        await transaction.CommitAsync(token);
        return Ok(new { RateDate = date, AsOfUtc = DateTime.UtcNow, Rows = rows,
            TotalBookedTry = rows.Sum(x => x.BookedTryAmount),
            MissingRateCount = rows.Count(x => !x.ValuedTryAmount.HasValue),
            TotalValuedTry = rows.All(x => x.ValuedTryAmount.HasValue) ? rows.Sum(x => x.ValuedTryAmount) : null,
            TotalDifference = rows.All(x => x.Difference.HasValue) ? rows.Sum(x => x.Difference) : null });
    }

    [HttpPost]
    public async Task<IActionResult> Create(Guid cariId, CreateRequest request, CancellationToken token)
    {
        var documentNo = request.DocumentNo?.Trim();
        if (!Enum.IsDefined(request.SettlementType) || string.IsNullOrEmpty(documentNo) || documentNo.Length > 100 ||
            request.DocumentDate == default || request.DueDate < request.DocumentDate ||
            !ValidAmount(request.Amount)) return BadRequest("Geçerli belge, vade, yön ve tutar giriniz.");
        var converted = FinanceMovementCurrency.Convert(request.Amount, request.Currency, request.ExchangeRate);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        var account = await LockAccount(cariId, token);
        if (account is null) return NotFound();
        if (request.SettlementType == FinanceMovementType.Collection && account.Type == CariType.Supplier ||
            request.SettlementType == FinanceMovementType.Payment && account.Type == CariType.BuyerBch)
            return Conflict("Cari tipi belge yönüyle uyumsuz.");
        if (await db.CariOpenItems.AnyAsync(x => x.CariAccountId == cariId && x.DocumentNo == documentNo &&
            x.SettlementType == request.SettlementType, token)) return Conflict("Bu belge kayıtlı.");
        var item = new CariOpenItem
        {
            TenantAccountId = account.TenantAccountId, CariAccountId = cariId, SettlementType = request.SettlementType,
            DocumentNo = documentNo, DocumentDate = request.DocumentDate, DueDate = request.DueDate,
            Currency = converted.Currency, OriginalAmount = request.Amount, ExchangeRate = converted.Rate ?? 1m,
            TryAmount = converted.Amount
        };
        db.CariOpenItems.Add(item);
        account.CurrentBalance += Sign(item.SettlementType) * item.TryAmount;
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Created($"/api/cari-accounts/{cariId}/open-items/{item.Id}", item.Id);
    }

    [HttpPost("{itemId:guid}/settlements")]
    public async Task<IActionResult> Allocate(Guid cariId, Guid itemId, AllocateRequest request, CancellationToken token)
    {
        if (!ValidAmount(request.Amount)) return BadRequest("Pozitif kapatma tutarı giriniz.");
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        // Lock movement before account, matching the normal finance update order.
        await db.FinanceMovements.Where(x => x.Id == request.FinanceMovementId && x.CariAccountId == cariId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Amount, x => x.Amount), token);
        var movement = await db.FinanceMovements.SingleOrDefaultAsync(x => x.Id == request.FinanceMovementId && x.CariAccountId == cariId, token);
        if (movement is null) return NotFound();
        var account = await LockAccount(cariId, token);
        if (account is null) return NotFound();
        var item = await db.CariOpenItems.SingleOrDefaultAsync(x => x.Id == itemId && x.CariAccountId == cariId, token);
        if (item is null) return NotFound();
        if (movement.Currency != item.Currency || movement.Type != item.SettlementType ||
            movement.TenantAccountId != item.TenantAccountId) return Conflict("Para birimi ve yön aynı olmalıdır.");
        var allocated = await db.CariOpenItemSettlements.Where(x => x.FinanceMovementId == movement.Id).ToListAsync(token);
        var original = movement.OriginalAmount ?? movement.Amount;
        var remaining = original - allocated.Sum(x => x.Amount);
        if (request.Amount > remaining || request.Amount > item.OriginalAmount - item.SettledAmount)
            return Conflict("Kapatma tutarı açık belge veya hareket tutarını aşıyor.");
        var previous = await db.CariOpenItemSettlements.Where(x => x.OpenItemId == itemId).ToListAsync(token);
        var booked = Round((item.SettledAmount + request.Amount) * item.ExchangeRate) - previous.Sum(x => x.BookedTryAmount);
        var paid = Round((original - remaining + request.Amount) * (movement.ExchangeRate ?? 1m)) - allocated.Sum(x => x.SettlementTryAmount);
        var settlement = new CariOpenItemSettlement
        {
            TenantAccountId = item.TenantAccountId, OpenItemId = item.Id, FinanceMovementId = movement.Id,
            Amount = request.Amount, BookedTryAmount = booked, SettlementTryAmount = paid
        };
        db.CariOpenItemSettlements.Add(settlement);
        item.SettledAmount += request.Amount;
        account.CurrentBalance += Sign(item.SettlementType) * (paid - booked);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Ok(new { settlement.Id, settlement.Amount, settlement.BookedTryAmount, settlement.SettlementTryAmount,
            ExchangeDifference = paid - booked });
    }

    [HttpGet("{itemId:guid}/candidates")]
    public async Task<IActionResult> Candidates(Guid cariId, Guid itemId, CancellationToken token)
    {
        var item = await db.CariOpenItems.AsNoTracking().SingleOrDefaultAsync(x => x.Id == itemId && x.CariAccountId == cariId, token);
        if (item is null) return NotFound();
        var movements = await db.FinanceMovements.AsNoTracking()
            .Where(x => x.CariAccountId == cariId && x.TenantAccountId == item.TenantAccountId &&
                x.Currency == item.Currency && x.Type == item.SettlementType)
            .OrderByDescending(x => x.MovementDateUtc).ToListAsync(token);
        var movementIds = movements.Select(m => m.Id).ToArray();
        var settlements = await db.CariOpenItemSettlements.AsNoTracking()
            .Where(x => x.TenantAccountId == item.TenantAccountId && movementIds.Contains(x.FinanceMovementId))
            .ToListAsync(token);
        var allocated = settlements.GroupBy(x => x.FinanceMovementId).ToDictionary(x => x.Key, x => x.Sum(s => s.Amount));
        return Ok(movements.Select(x => new { x.Id, x.ReferenceNo, x.MovementDateUtc,
            Available = (x.OriginalAmount ?? x.Amount) - allocated.GetValueOrDefault(x.Id) })
            .Where(x => x.Available > 0).Take(250));
    }

    [HttpGet("{itemId:guid}/settlements")]
    public async Task<IActionResult> Settlements(Guid cariId, Guid itemId, CancellationToken token)
    {
        if (!await db.CariOpenItems.AnyAsync(x => x.Id == itemId && x.CariAccountId == cariId, token)) return NotFound();
        return Ok(await db.CariOpenItemSettlements.AsNoTracking().Where(x => x.OpenItemId == itemId)
            .OrderBy(x => x.CreatedAtUtc).Select(x => new { x.Id, x.FinanceMovementId, x.Amount,
                x.BookedTryAmount, x.SettlementTryAmount, x.JournalEntryId, ExchangeDifference = x.SettlementTryAmount - x.BookedTryAmount }).ToListAsync(token));
    }

    public sealed record JournalRequest(Guid CariAccountLedgerId, Guid DifferenceLedgerId, DateOnly EntryDate);

    [HttpPost("{itemId:guid}/settlements/{settlementId:guid}/journal")]
    public async Task<IActionResult> CreateJournal(Guid cariId, Guid itemId, Guid settlementId, JournalRequest request, CancellationToken token)
    {
        if (request.EntryDate == default || request.CariAccountLedgerId == request.DifferenceLedgerId)
            return BadRequest("Fiş tarihi ve farklı iki muhasebe hesabı seçiniz.");
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        var account = await LockAccount(cariId, token);
        if (account is null) return NotFound();
        var item = await db.CariOpenItems.SingleOrDefaultAsync(x => x.Id == itemId && x.CariAccountId == cariId, token);
        if (item is null) return NotFound();
        var settlement = await db.CariOpenItemSettlements.SingleOrDefaultAsync(x => x.OpenItemId == item.Id && x.Id == settlementId, token);
        if (settlement is null) return NotFound();
        if (settlement.JournalEntryId.HasValue) return Ok(settlement.JournalEntryId.Value);
        var difference = Sign(item.SettlementType) * (settlement.SettlementTryAmount - settlement.BookedTryAmount);
        if (difference == 0) return Conflict("Bu kapatmada kur farkı yok.");
        if (request.EntryDate < DateOnly.FromDateTime(settlement.CreatedAtUtc))
            return BadRequest("Fiş tarihi kapatma tarihinden önce olamaz.");
        if (await db.AccountingMonthLocks.AnyAsync(x => x.TenantAccountId == item.TenantAccountId &&
            x.Year == request.EntryDate.Year && x.Month == request.EntryDate.Month && x.IsClosed, token))
            return Conflict("Muhasebe dönemi kapalı.");
        var ids = new[] { request.CariAccountLedgerId, request.DifferenceLedgerId };
        var ledgers = await db.ChartOfAccounts.Where(x => ids.Contains(x.Id) && x.TenantAccountId == item.TenantAccountId && x.IsActive)
            .ToDictionaryAsync(x => x.Id, token);
        if (ledgers.Count != 2) return BadRequest("Aktif muhasebe hesapları seçiniz.");
        var cariType = item.SettlementType == FinanceMovementType.Collection ? AccountType.Asset : AccountType.Liability;
        if (ledgers[request.CariAccountLedgerId].Type != cariType ||
            ledgers[request.DifferenceLedgerId].Type != (difference > 0 ? AccountType.Revenue : AccountType.Expense))
            return BadRequest("Cari hesap ve kur farkı hesabının türleri işlem yönüyle uyumlu olmalıdır.");
        var amount = Math.Abs(difference);
        var entry = new JournalEntry
        {
            TenantAccountId = item.TenantAccountId,
            VoucherNo = "KF-" + Guid.NewGuid().ToString("N")[..24],
            EntryDateUtc = request.EntryDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            Description = "Kur farkı: " + item.DocumentNo,
            Status = JournalEntryStatus.Draft,
            Lines = [
                new JournalEntryLine { TenantAccountId = item.TenantAccountId, ChartOfAccountId = request.CariAccountLedgerId,
                    Debit = difference > 0 ? amount : 0, Credit = difference < 0 ? amount : 0 },
                new JournalEntryLine { TenantAccountId = item.TenantAccountId, ChartOfAccountId = request.DifferenceLedgerId,
                    Debit = difference < 0 ? amount : 0, Credit = difference > 0 ? amount : 0 }
            ]
        };
        if (await db.JournalEntries.AnyAsync(x => x.VoucherNo == entry.VoucherNo, token))
            return Conflict("Fiş numarası zaten kullanılıyor.");
        settlement.JournalEntryId = entry.Id;
        db.JournalEntries.Add(entry);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Ok(entry.Id);
    }

    [HttpDelete("{itemId:guid}/settlements/{settlementId:guid}")]
    public async Task<IActionResult> Undo(Guid cariId, Guid itemId, Guid settlementId, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        var account = await LockAccount(cariId, token);
        if (account is null) return NotFound();
        var item = await db.CariOpenItems.SingleOrDefaultAsync(x => x.Id == itemId && x.CariAccountId == cariId, token);
        if (item is null) return NotFound();
        var settlement = await db.CariOpenItemSettlements.SingleOrDefaultAsync(x => x.Id == settlementId && x.OpenItemId == itemId, token);
        if (settlement is null) return NoContent();
        if (settlement.JournalEntryId.HasValue && await db.JournalEntries.AnyAsync(x => x.Id == settlement.JournalEntryId && x.Status != JournalEntryStatus.Reversed, token))
            return Conflict("Önce kur farkı muhasebe fişini silin veya ters fiş oluşturun.");
        item.SettledAmount -= settlement.Amount;
        account.CurrentBalance -= Sign(item.SettlementType) * (settlement.SettlementTryAmount - settlement.BookedTryAmount);
        settlement.MarkAsDeleted();
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return NoContent();
    }

    [HttpDelete("{itemId:guid}")]
    public async Task<IActionResult> Delete(Guid cariId, Guid itemId, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        var account = await LockAccount(cariId, token);
        if (account is null) return NotFound();
        var item = await db.CariOpenItems.SingleOrDefaultAsync(x => x.Id == itemId && x.CariAccountId == cariId, token);
        if (item is null) return NoContent();
        if (item.InvoiceId.HasValue) return Conflict("Faturaya bağlı belgeyi fatura ekranından taslağa alın.");
        if (item.SettledAmount != 0 || await db.CariOpenItemSettlements.AnyAsync(x => x.OpenItemId == itemId, token))
            return Conflict("Önce belge kapatmalarını geri alın.");
        account.CurrentBalance -= Sign(item.SettlementType) * item.TryAmount;
        item.MarkAsDeleted();
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return NoContent();
    }

    private async Task<CariAccount?> LockAccount(Guid cariId, CancellationToken token)
    {
        await db.CariAccounts.Where(x => x.Id == cariId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CurrentBalance, x => x.CurrentBalance), token);
        return await db.CariAccounts.SingleOrDefaultAsync(x => x.Id == cariId, token);
    }

    private static decimal Sign(FinanceMovementType type) => type == FinanceMovementType.Collection ? 1m : -1m;
    private static decimal Round(decimal amount) => decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
    private static bool ValidAmount(decimal amount) => amount > 0 && amount < 10_000_000_000_000_000m && Round(amount) == amount;
}
