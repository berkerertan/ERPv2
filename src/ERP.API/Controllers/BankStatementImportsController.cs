using System.Data;
using System.Globalization;
using ERP.API.Common;
using ERP.Domain.Entities;
using ERP.Domain.Enums;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualBasic.FileIO;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/accounting/bank-accounts/{bankAccountId:guid}/statement-import")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class BankStatementImportsController(ErpDbContext db) : ControllerBase
{
    private static readonly string[] Header = ["Tarih", "Referans", "Tutar", "Açıklama"];

    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(1_100_000)]
    public async Task<IActionResult> Import(Guid bankAccountId, IFormFile file, [FromQuery] bool preview, CancellationToken token)
    {
        if (file.Length is 0 or > 1_000_000)
            return BadRequest("1 MB boyutunu aşmayan bir CSV dosyası seçin.");

        using var parser = new TextFieldParser(file.OpenReadStream());
        parser.SetDelimiters(";");
        var rows = new List<BankTransaction>();
        var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (parser.ReadFields() is not { } header || !header.SequenceEqual(Header))
                return BadRequest("CSV başlıkları Tarih;Referans;Tutar;Açıklama olmalıdır.");
            while (!parser.EndOfData)
            {
                token.ThrowIfCancellationRequested();
                var line = parser.LineNumber;
                var fields = parser.ReadFields();
                if (rows.Count >= 2000) return BadRequest("Bir dosyada en fazla 2000 hareket aktarılabilir.");
                if (fields is not { Length: 4 } ||
                    !DateOnly.TryParseExact(fields[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
                    fields[1].Length is 0 or > 50 || fields[3].Length > 300 ||
                    !decimal.TryParse(fields[2], NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        CultureInfo.GetCultureInfo("tr-TR"), out var amount) ||
                    amount == 0 || Math.Abs(amount) > 9999999999999999.99m || decimal.Round(amount, 2) != amount)
                    return BadRequest($"Satır {line}: tarih, referans, tutar veya açıklama geçersiz.");
                if (!references.Add(fields[1])) return BadRequest($"Satır {line}: referans dosyada tekrar ediyor.");
                rows.Add(new BankTransaction
                {
                    BankAccountId = bankAccountId, TransactionDateUtc = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                    ReferenceNo = fields[1], Type = amount > 0 ? BankTransactionType.Collection : BankTransactionType.Payment,
                    Amount = Math.Abs(amount), Description = fields[3]
                });
            }
        }
        catch (MalformedLineException ex)
        {
            return BadRequest($"Satır {ex.LineNumber}: CSV biçimi geçersiz.");
        }

        if (rows.Count == 0) return BadRequest("Dosyada hareket bulunamadı.");
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var account = await db.BankAccounts.SingleOrDefaultAsync(a => a.Id == bankAccountId, token);
        if (account is null) return NotFound();
        var existing = await db.BankTransactions.Where(t => t.BankAccountId == bankAccountId && t.ReferenceNo != null)
            .AsNoTracking().ToListAsync(token);
        var byReference = existing.ToLookup(t => t.ReferenceNo!, StringComparer.OrdinalIgnoreCase);
        var pending = new List<BankTransaction>();
        foreach (var row in rows)
        {
            var matches = byReference[row.ReferenceNo!].ToList();
            if (matches.Count == 0) pending.Add(row);
            else if (matches.Count != 1 || matches[0].Amount != row.Amount || matches[0].Type != row.Type ||
                matches[0].TransactionDateUtc.Date != row.TransactionDateUtc.Date)
                return Conflict($"Referans {row.ReferenceNo} başka bir hareketle çakışıyor.");
        }
        var balance = account.Balance + pending.Sum(row => row.Type == BankTransactionType.Collection ? row.Amount : -row.Amount);
        if (Math.Abs(balance) > 9999999999999999.99m) return BadRequest("Aktarım sonrası hesap bakiyesi sınırı aşıyor.");
        if (preview)
            return Ok(new { pending = pending.Count, skipped = rows.Count - pending.Count, currentBalance = account.Balance, projectedBalance = balance });

        account.Balance = balance;
        db.BankTransactions.AddRange(pending);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Ok(new { imported = pending.Count, skipped = rows.Count - pending.Count });
    }
}
