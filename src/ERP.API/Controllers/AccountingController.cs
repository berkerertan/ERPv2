using ERP.API.Common;
using ERP.Application.Features.FinanceMovements;
using ERP.Application.Abstractions.Security;
using ERP.API.Contracts.Accounting;
using ERP.Domain.Entities;
using ERP.Domain.Enums;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Text;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/accounting")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class AccountingController(ErpDbContext dbContext, ICurrentTenantService currentTenant) : ControllerBase
{
    private const decimal Tolerance = 0.01m;

    public sealed record TrialBalanceRow(Guid AccountId, string Code, string Name, decimal OpeningBalance,
        decimal Debit, decimal Credit, decimal ClosingBalance, AccountType AccountType);
    public sealed record AccountLedgerLine(Guid LineId, Guid JournalEntryId, string VoucherNo, DateTime EntryDateUtc,
        JournalEntryStatus Status, string? Description, decimal Debit, decimal Credit, decimal Balance,
        Guid? PurchaseInvoiceId, InvoiceType? PurchaseInvoiceType);
    public sealed record AccountLedgerPage(decimal OpeningBalance, int Page, bool HasMore, IReadOnlyList<AccountLedgerLine> Lines);

    private sealed class PostedAccountLine
    {
        public Guid AccountId { get; init; }
        public required string Code { get; init; }
        public required string Name { get; init; }
        public AccountType AccountType { get; init; }
        public Guid LineId { get; init; }
        public Guid JournalEntryId { get; init; }
        public required string VoucherNo { get; init; }
        public DateTime EntryDateUtc { get; init; }
        public JournalEntryStatus Status { get; init; }
        public string? Description { get; init; }
        public decimal Debit { get; init; }
        public decimal Credit { get; init; }
    }

    private IQueryable<PostedAccountLine> PostedAccountLines() =>
        from line in dbContext.JournalEntryLines
        join entry in dbContext.JournalEntries on line.JournalEntryId equals entry.Id
        join account in dbContext.ChartOfAccounts on line.ChartOfAccountId equals account.Id
        where (entry.Status == JournalEntryStatus.Posted || entry.Status == JournalEntryStatus.Reversed)
            && line.TenantAccountId == entry.TenantAccountId && account.TenantAccountId == entry.TenantAccountId
        select new PostedAccountLine
        {
            AccountId = account.Id, Code = account.Code, Name = account.Name, AccountType = account.Type,
            LineId = line.Id, JournalEntryId = entry.Id,
            VoucherNo = entry.VoucherNo, EntryDateUtc = entry.EntryDateUtc, Status = entry.Status,
            Description = line.Description ?? entry.Description, Debit = line.Debit, Credit = line.Credit
        };

    private static DateTime? EndExclusive(DateOnly? to) =>
        to.HasValue && to.Value != DateOnly.MaxValue ? to.Value.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) : null;

    [HttpGet("trial-balance")]
    public async Task<ActionResult<IReadOnlyList<TrialBalanceRow>>> GetTrialBalance(
        [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, CancellationToken token)
    {
        if (from > to) return BadRequest("Başlangıç tarihi bitiş tarihinden sonra olamaz.");
        return Ok(await ReadTrialBalance(from, to, token));
    }

    private async Task<IReadOnlyList<TrialBalanceRow>> ReadTrialBalance(DateOnly? from, DateOnly? to, CancellationToken token)
    {
        var start = from?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var end = EndExclusive(to);
        var lines = PostedAccountLines().Where(line => !end.HasValue || line.EntryDateUtc < end.Value);

        var balances = await lines.GroupBy(line => new { line.AccountId, line.Code, line.Name, line.AccountType })
            .Select(account => new
            {
                Id = account.Key.AccountId, account.Key.Code, account.Key.Name, account.Key.AccountType,
                Opening = account.Sum(line => start.HasValue && line.EntryDateUtc < start.Value ? line.Debit - line.Credit : 0m),
                Debit = account.Sum(line => !start.HasValue || line.EntryDateUtc >= start.Value ? line.Debit : 0m),
                Credit = account.Sum(line => !start.HasValue || line.EntryDateUtc >= start.Value ? line.Credit : 0m)
            })
            .OrderBy(account => account.Code).ThenBy(account => account.Id)
            .ToListAsync(token);
        return balances.Select(account => new TrialBalanceRow(account.Id, account.Code, account.Name,
            account.Opening, account.Debit, account.Credit, account.Opening + account.Debit - account.Credit,
            account.AccountType)).ToList();
    }

    [HttpGet("trial-balance/export")]
    public async Task<IActionResult> ExportTrialBalance([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, CancellationToken token)
    {
        if (from > to) return BadRequest("Başlangıç tarihi bitiş tarihinden sonra olamaz.");
        var rows = await ReadTrialBalance(from, to, token);
        await using var writer = OpenAccountingCsv("mizan.csv");
        await writer.WriteLineAsync("Hesap Kodu;Hesap Adı;Hesap Türü;Devir;Borç;Alacak;Kapanış".AsMemory(), token);
        foreach (var row in rows)
        {
            var record = string.Join(';', CsvText(row.Code), CsvText(row.Name), CsvText(AccountTypeLabel(row.AccountType)),
                CsvAmount(row.OpeningBalance), CsvAmount(row.Debit), CsvAmount(row.Credit), CsvAmount(row.ClosingBalance));
            await writer.WriteLineAsync(record.AsMemory(), token);
        }
        return new EmptyResult();
    }

    [HttpGet("chart-of-accounts/{id:guid}/ledger/export")]
    public async Task<IActionResult> ExportAccountLedger(Guid id, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to,
        CancellationToken token)
    {
        if (from > to) return BadRequest("Başlangıç tarihi bitiş tarihinden sonra olamaz.");
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        var account = await dbContext.ChartOfAccounts.AsNoTracking().Where(row => row.Id == id)
            .Select(row => new { row.Code, row.Name }).SingleOrDefaultAsync(token);
        if (account is null) return NotFound();

        var start = from?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var end = EndExclusive(to);
        var lines = PostedAccountLines().Where(line => line.AccountId == id);
        var balance = start.HasValue ? await lines.Where(line => line.EntryDateUtc < start.Value)
            .SumAsync(line => (decimal?)(line.Debit - line.Credit), token) ?? 0m : 0m;
        var period = lines.Where(line => (!start.HasValue || line.EntryDateUtc >= start.Value) &&
                (!end.HasValue || line.EntryDateUtc < end.Value))
            .OrderBy(line => line.EntryDateUtc).ThenBy(line => line.JournalEntryId).ThenBy(line => line.LineId);

        await using var writer = OpenAccountingCsv($"hesap-ekstresi-{id:N}.csv");
        await writer.WriteLineAsync("Hesap Kodu;Hesap Adı;Tarih (UTC);Fiş No;Açıklama;Borç;Alacak;Bakiye".AsMemory(), token);
        await writer.WriteLineAsync(string.Join(';', CsvText(account.Code), CsvText(account.Name), "", "",
            CsvText("Devir"), CsvAmount(0m), CsvAmount(0m), CsvAmount(balance)).AsMemory(), token);
        await foreach (var line in period.AsAsyncEnumerable().WithCancellation(token))
        {
            balance += line.Debit - line.Credit;
            var record = string.Join(';', CsvText(account.Code), CsvText(account.Name),
                line.EntryDateUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                CsvText(line.VoucherNo), CsvText(line.Description), CsvAmount(line.Debit), CsvAmount(line.Credit), CsvAmount(balance));
            await writer.WriteLineAsync(record.AsMemory(), token);
        }
        await transaction.CommitAsync(token);
        return new EmptyResult();
    }

    private StreamWriter OpenAccountingCsv(string fileName)
    {
        Response.ContentType = "text/csv; charset=utf-8";
        Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
        return new StreamWriter(Response.Body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            bufferSize: 16 * 1024, leaveOpen: true);
    }

    private static string CsvAmount(decimal amount) => amount.ToString("0.00", CultureInfo.GetCultureInfo("tr-TR"));

    private static string CsvText(string? text)
    {
        var value = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        if (value.TrimStart().StartsWith('=') || value.TrimStart().StartsWith('+') ||
            value.TrimStart().StartsWith('-') || value.TrimStart().StartsWith('@'))
            value = "'" + value;
        return $"\"{value.Replace("\"", "\"\"")}\"";
    }

    private static string AccountTypeLabel(AccountType type) => type switch
    {
        AccountType.Asset => "Varlık",
        AccountType.Liability => "Borç",
        AccountType.Equity => "Özkaynak",
        AccountType.Revenue => "Gelir",
        AccountType.Expense => "Gider",
        _ => type.ToString()
    };

    [HttpGet("chart-of-accounts/{id:guid}/ledger")]
    public async Task<ActionResult<AccountLedgerPage>> GetAccountLedger(Guid id, [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to, [FromQuery] int page = 1, [FromQuery] int pageSize = 50, CancellationToken token = default)
    {
        if (from > to) return BadRequest("Başlangıç tarihi bitiş tarihinden sonra olamaz.");
        if (page < 1 || pageSize is < 1 or > 200 || (long)(page - 1) * pageSize > int.MaxValue)
            return BadRequest("Geçerli bir sayfa ve 1–200 arasında satır sayısı girin.");

        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        var account = await dbContext.ChartOfAccounts.AsNoTracking().Where(row => row.Id == id)
            .Select(row => new { row.TenantAccountId }).SingleOrDefaultAsync(token);
        if (account is null) return NotFound();

        var start = from?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var end = EndExclusive(to);
        var lines = PostedAccountLines().Where(line => line.AccountId == id);
        var opening = start.HasValue ? await lines.Where(line => line.EntryDateUtc < start.Value)
            .SumAsync(line => (decimal?)(line.Debit - line.Credit), token) ?? 0m : 0m;
        var period = lines.Where(line => (!start.HasValue || line.EntryDateUtc >= start.Value)
                && (!end.HasValue || line.EntryDateUtc < end.Value))
            .OrderBy(line => line.EntryDateUtc).ThenBy(line => line.JournalEntryId).ThenBy(line => line.LineId);
        var offset = (page - 1) * pageSize;
        var preceding = offset > 0 ? await period.Take(offset)
            .SumAsync(line => (decimal?)(line.Debit - line.Credit), token) ?? 0m : 0m;
        var batch = await period.Skip(offset).Take(pageSize + 1).ToListAsync(token);
        var entryIds = batch.Take(pageSize).Select(line => (Guid?)line.JournalEntryId).Distinct().ToArray();
        var invoices = await dbContext.Invoices.AsNoTracking().Where(invoice => invoice.PurchaseJournalEntryId.HasValue &&
                invoice.TenantAccountId == account.TenantAccountId && entryIds.Contains(invoice.PurchaseJournalEntryId))
            .Select(invoice => new { invoice.PurchaseJournalEntryId, invoice.Id, invoice.InvoiceType })
            .ToDictionaryAsync(invoice => invoice.PurchaseJournalEntryId!.Value, token);

        var balance = opening + preceding;
        var rows = new List<AccountLedgerLine>();
        foreach (var line in batch.Take(pageSize))
        {
            balance += line.Debit - line.Credit;
            var invoice = invoices.GetValueOrDefault(line.JournalEntryId);
            rows.Add(new AccountLedgerLine(line.LineId, line.JournalEntryId, line.VoucherNo,
                DateTime.SpecifyKind(line.EntryDateUtc, DateTimeKind.Utc), line.Status, line.Description,
                line.Debit, line.Credit, balance, invoice?.Id, invoice?.InvoiceType));
        }

        await transaction.CommitAsync(token);
        return Ok(new AccountLedgerPage(opening, page, batch.Count > pageSize, rows));
    }

    [HttpGet("chart-of-accounts")]
    [ProducesResponseType(typeof(IReadOnlyList<ChartOfAccountDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ChartOfAccountDto>>> GetChartOfAccounts(
        [FromQuery] string? q,
        [FromQuery] AccountType? type,
        [FromQuery] bool? isActive,
        CancellationToken cancellationToken)
    {
        var query = dbContext.ChartOfAccounts.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim().ToLower();
            query = query.Where(x => x.Code.ToLower().Contains(term) || x.Name.ToLower().Contains(term));
        }

        if (type.HasValue)
        {
            query = query.Where(x => x.Type == type.Value);
        }

        if (isActive.HasValue)
        {
            query = query.Where(x => x.IsActive == isActive.Value);
        }

        var rows = await query
            .OrderBy(x => x.Code)
            .Select(x => new ChartOfAccountDto(x.Id, x.Code, x.Name, x.Type, x.IsActive, x.CreatedAtUtc))
            .ToListAsync(cancellationToken);

        return Ok(rows);
    }

    [HttpGet("chart-of-accounts/{id:guid}")]
    [ProducesResponseType(typeof(ChartOfAccountDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<ChartOfAccountDto>> GetChartOfAccountById(Guid id, CancellationToken cancellationToken)
    {
        var entity = await dbContext.ChartOfAccounts
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (entity is null)
        {
            return NotFound();
        }

        return Ok(MapChartOfAccount(entity));
    }

    [HttpPost("chart-of-accounts")]
    [ProducesResponseType(typeof(Guid), StatusCodes.Status201Created)]
    public async Task<ActionResult<Guid>> CreateChartOfAccount([FromBody] UpsertChartOfAccountRequest request, CancellationToken cancellationToken)
    {
        var code = request.Code.Trim();
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(request.Name))
        {
            return BadRequest("Code and name are required.");
        }

        if (await dbContext.ChartOfAccounts.AnyAsync(x => x.Code.ToLower() == code.ToLower(), cancellationToken))
        {
            return Conflict("Chart of account code already exists.");
        }

        var entity = new ChartOfAccount
        {
            Code = code,
            Name = request.Name.Trim(),
            Type = request.Type,
            IsActive = request.IsActive
        };

        dbContext.ChartOfAccounts.Add(entity);
        await dbContext.SaveChangesAsync(cancellationToken);

        return Created($"/api/accounting/chart-of-accounts/{entity.Id}", entity.Id);
    }

    [HttpPut("chart-of-accounts/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> UpdateChartOfAccount(Guid id, [FromBody] UpsertChartOfAccountRequest request, CancellationToken cancellationToken)
    {
        var entity = await dbContext.ChartOfAccounts.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (entity is null)
        {
            return NotFound();
        }

        var code = request.Code.Trim();
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(request.Name))
        {
            return BadRequest("Code and name are required.");
        }

        if (await dbContext.ChartOfAccounts.AnyAsync(x => x.Id != id && x.Code.ToLower() == code.ToLower(), cancellationToken))
        {
            return Conflict("Chart of account code already exists.");
        }

        entity.Code = code;
        entity.Name = request.Name.Trim();
        entity.Type = request.Type;
        entity.IsActive = request.IsActive;
        entity.UpdatedAtUtc = DateTime.UtcNow;

        await dbContext.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    [HttpDelete("chart-of-accounts/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> DeleteChartOfAccount(Guid id, CancellationToken cancellationToken)
    {
        var inUse = await dbContext.JournalEntryLines.AnyAsync(x => x.ChartOfAccountId == id, cancellationToken);
        if (inUse)
        {
            return Conflict("This account is used in journal lines and cannot be deleted.");
        }

        var entity = await dbContext.ChartOfAccounts.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (entity is null)
        {
            return NotFound();
        }

        entity.MarkAsDeleted();
        await dbContext.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    [HttpGet("journal-entries")]
    [ProducesResponseType(typeof(IReadOnlyList<JournalEntryDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<JournalEntryDto>>> GetJournalEntries(
        [FromQuery] DateTime? startDateUtc,
        [FromQuery] DateTime? endDateUtc,
        [FromQuery] JournalEntryStatus? status,
        [FromQuery] bool includeLines,
        CancellationToken cancellationToken)
    {
        var query = dbContext.JournalEntries.AsNoTracking().AsQueryable();

        if (startDateUtc.HasValue)
        {
            query = query.Where(x => x.EntryDateUtc >= startDateUtc.Value);
        }

        if (endDateUtc.HasValue)
        {
            query = query.Where(x => x.EntryDateUtc <= endDateUtc.Value);
        }

        if (status.HasValue)
        {
            query = query.Where(x => x.Status == status.Value);
        }

        var entries = await query
            .OrderByDescending(x => x.EntryDateUtc)
            .ThenByDescending(x => x.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        var entryIds = entries.Select(x => x.Id).ToList();
        var lines = includeLines || entryIds.Count > 0
            ? await dbContext.JournalEntryLines
                .AsNoTracking()
                .Where(x => entryIds.Contains(x.JournalEntryId))
                .OrderBy(x => x.CreatedAtUtc)
                .ToListAsync(cancellationToken)
            : [];

        var accountIds = lines.Select(x => x.ChartOfAccountId).Distinct().ToList();
        var accountMap = accountIds.Count > 0
            ? await dbContext.ChartOfAccounts
                .AsNoTracking()
                .Where(x => accountIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, cancellationToken)
            : new Dictionary<Guid, ChartOfAccount>();

        var byEntry = lines.GroupBy(x => x.JournalEntryId).ToDictionary(x => x.Key, x => x.ToList());

        var result = entries
            .Select(entry => MapJournalEntry(entry, byEntry.GetValueOrDefault(entry.Id) ?? [], accountMap, includeLines))
            .ToList();

        return Ok(result);
    }

    [HttpGet("journal-entries/{id:guid}")]
    [ProducesResponseType(typeof(JournalEntryDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<JournalEntryDto>> GetJournalEntryById(Guid id, CancellationToken cancellationToken)
    {
        var entry = await dbContext.JournalEntries
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (entry is null)
        {
            return NotFound();
        }

        var lines = await dbContext.JournalEntryLines
            .AsNoTracking()
            .Where(x => x.JournalEntryId == id)
            .OrderBy(x => x.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        var accountIds = lines.Select(x => x.ChartOfAccountId).Distinct().ToList();
        var accountMap = accountIds.Count > 0
            ? await dbContext.ChartOfAccounts
                .AsNoTracking()
                .Where(x => accountIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, cancellationToken)
            : new Dictionary<Guid, ChartOfAccount>();

        return Ok(MapJournalEntry(entry, lines, accountMap, includeLines: true));
    }

    [HttpPost("journal-entries")]
    [ProducesResponseType(typeof(Guid), StatusCodes.Status201Created)]
    public async Task<ActionResult<Guid>> CreateJournalEntry([FromBody] UpsertJournalEntryRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var entryDate = request.EntryDateUtc == default ? DateTime.UtcNow : request.EntryDateUtc;
        if (request.PostOnCreate)
        {
            if (currentTenant.TenantId is not Guid tenantId) return Forbid();
            if (await IsClosedPeriod(tenantId, entryDate, cancellationToken))
                return Conflict("Muhasebe dönemi kapalı. Bu tarihe fiş işlenemez.");
        }
        var validate = await ValidateJournalLinesAsync(request.Lines, cancellationToken);
        if (!validate.IsValid)
        {
            return BadRequest(validate.Error);
        }

        var voucherNo = string.IsNullOrWhiteSpace(request.VoucherNo)
            ? await GenerateVoucherNoAsync(cancellationToken)
            : request.VoucherNo.Trim();

        if (await dbContext.JournalEntries.AnyAsync(x => x.VoucherNo.ToLower() == voucherNo.ToLower(), cancellationToken))
        {
            return Conflict("Voucher number already exists.");
        }

        var status = request.PostOnCreate ? JournalEntryStatus.Posted : JournalEntryStatus.Draft;
        if (status == JournalEntryStatus.Posted && Math.Abs(validate.TotalDebit - validate.TotalCredit) > Tolerance)
        {
            return BadRequest("Posted journal entry must be balanced.");
        }

        var entry = new JournalEntry
        {
            VoucherNo = voucherNo,
            EntryDateUtc = entryDate,
            Status = status,
            Description = request.Description,
            Lines = request.Lines.Select(x => new JournalEntryLine
            {
                ChartOfAccountId = x.ChartOfAccountId,
                Debit = x.Debit,
                Credit = x.Credit,
                Description = x.Description
            }).ToList()
        };

        dbContext.JournalEntries.Add(entry);
        return await CommitJournalChange(transaction, cancellationToken,
            Created($"/api/accounting/journal-entries/{entry.Id}", entry.Id));
    }

    [HttpPut("journal-entries/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> UpdateJournalEntry(Guid id, [FromBody] UpsertJournalEntryRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var entry = await dbContext.JournalEntries
            .Include(x => x.Lines)
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (entry is null)
        {
            return NotFound();
        }

        if (entry.Status != JournalEntryStatus.Draft)
        {
            return BadRequest("Only draft journal entries can be updated.");
        }
        if (await dbContext.Set<FixedAssetDepreciation>().AnyAsync(p => p.JournalEntryId == id, cancellationToken))
            return Conflict("Amortisman fişinin hesaplarını değiştirmek için taslağı silip yeniden oluşturun.");
        if (await dbContext.CariOpenItemSettlements.AnyAsync(x => x.JournalEntryId == id, cancellationToken))
            return Conflict("Kur farkı fişini değiştirmek için taslağı silip yeniden oluşturun.");
        if (await dbContext.Invoices.AnyAsync(invoice => invoice.PurchaseJournalEntryId == id, cancellationToken))
            return Conflict("Alış faturası fişinin hesaplarını değiştirmek için taslağı silip yeniden oluşturun.");

        var validate = await ValidateJournalLinesAsync(request.Lines, cancellationToken);
        if (!validate.IsValid)
        {
            return BadRequest(validate.Error);
        }

        var voucherNo = string.IsNullOrWhiteSpace(request.VoucherNo)
            ? entry.VoucherNo
            : request.VoucherNo.Trim();

        if (await dbContext.JournalEntries.AnyAsync(x => x.Id != id && x.VoucherNo.ToLower() == voucherNo.ToLower(), cancellationToken))
        {
            return Conflict("Voucher number already exists.");
        }

        entry.VoucherNo = voucherNo;
        entry.EntryDateUtc = request.EntryDateUtc == default ? entry.EntryDateUtc : request.EntryDateUtc;
        entry.Description = request.Description;
        entry.UpdatedAtUtc = DateTime.UtcNow;

        foreach (var line in entry.Lines)
        {
            line.MarkAsDeleted();
        }

        var newLines = request.Lines.Select(x => new JournalEntryLine
        {
            JournalEntryId = entry.Id,
            ChartOfAccountId = x.ChartOfAccountId,
            Debit = x.Debit,
            Credit = x.Credit,
            Description = x.Description
        }).ToList();

        dbContext.JournalEntryLines.AddRange(newLines);

        return await CommitJournalChange(transaction, cancellationToken);
    }

    [HttpPost("journal-entries/{id:guid}/post")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> PostJournalEntry(Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var entry = await dbContext.JournalEntries
            .Include(x => x.Lines)
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (entry is null)
        {
            return NotFound();
        }

        if (entry.Status != JournalEntryStatus.Draft)
        {
            return BadRequest("Only draft journal entries can be posted.");
        }
        if (await IsClosedPeriod(entry.TenantAccountId, entry.EntryDateUtc, cancellationToken))
            return Conflict("Muhasebe dönemi kapalı. Bu tarihe fiş işlenemez.");

        if (entry.Lines.Count == 0)
        {
            return BadRequest("Journal entry must have at least one line.");
        }

        var totalDebit = entry.Lines.Sum(x => x.Debit);
        var totalCredit = entry.Lines.Sum(x => x.Credit);

        if (Math.Abs(totalDebit - totalCredit) > Tolerance)
        {
            return BadRequest("Journal entry is not balanced.");
        }

        entry.Status = JournalEntryStatus.Posted;
        entry.UpdatedAtUtc = DateTime.UtcNow;

        return await CommitJournalChange(transaction, cancellationToken);
    }

    [HttpPost("journal-entries/{id:guid}/reverse")]
    [ProducesResponseType(typeof(Guid), StatusCodes.Status201Created)]
    public async Task<ActionResult<Guid>> ReverseJournalEntry(Guid id, [FromBody] ReverseJournalEntryRequest? request, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var entry = await dbContext.JournalEntries
            .Include(x => x.Lines)
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (entry is null)
        {
            return NotFound();
        }

        if (entry.Status != JournalEntryStatus.Posted)
        {
            return BadRequest("Only posted journal entries can be reversed.");
        }
        var reversalDate = DateTime.UtcNow;
        if (await IsClosedPeriod(entry.TenantAccountId, reversalDate, cancellationToken))
            return Conflict("Muhasebe dönemi kapalı. Ters fiş işlenemez.");

        var voucherNo = string.IsNullOrWhiteSpace(request?.VoucherNo)
            ? await GenerateReverseVoucherNoAsync(entry.VoucherNo, cancellationToken)
            : request.VoucherNo.Trim();
        if (voucherNo.Length > 30) return BadRequest("Ters fiş numarası en fazla 30 karakter olabilir.");

        if (await dbContext.JournalEntries.AnyAsync(x => x.VoucherNo.ToLower() == voucherNo.ToLower(), cancellationToken))
        {
            return Conflict("Reverse voucher number already exists.");
        }

        var reverseEntry = new JournalEntry
        {
            TenantAccountId = entry.TenantAccountId,
            VoucherNo = voucherNo,
            EntryDateUtc = reversalDate,
            Status = JournalEntryStatus.Posted,
            Description = string.IsNullOrWhiteSpace(request?.Description)
                ? $"Reversal of {entry.VoucherNo}"
                : request!.Description!.Trim(),
            Lines = entry.Lines.Select(x => new JournalEntryLine
            {
                TenantAccountId = entry.TenantAccountId,
                ChartOfAccountId = x.ChartOfAccountId,
                Debit = x.Credit,
                Credit = x.Debit,
                Description = x.Description
            }).ToList()
        };

        entry.Status = JournalEntryStatus.Reversed;
        entry.UpdatedAtUtc = DateTime.UtcNow;

        dbContext.JournalEntries.Add(reverseEntry);
        return await CommitJournalChange(transaction, cancellationToken,
            Created($"/api/accounting/journal-entries/{reverseEntry.Id}", reverseEntry.Id));
    }

    [HttpDelete("journal-entries/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> DeleteJournalEntry(Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var entry = await dbContext.JournalEntries
            .Include(x => x.Lines)
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (entry is null)
        {
            return NotFound();
        }

        if (entry.Status != JournalEntryStatus.Draft)
        {
            return BadRequest("Only draft journal entries can be deleted.");
        }

        var depreciation = await dbContext.Set<FixedAssetDepreciation>().SingleOrDefaultAsync(p => p.JournalEntryId == id, cancellationToken);
        if (depreciation is not null) depreciation.JournalEntryId = null;
        var settlement = await dbContext.CariOpenItemSettlements.SingleOrDefaultAsync(x => x.JournalEntryId == id, cancellationToken);
        if (settlement is not null) settlement.JournalEntryId = null;
        var invoice = await dbContext.Invoices.SingleOrDefaultAsync(x => x.PurchaseJournalEntryId == id, cancellationToken);
        if (invoice is not null) invoice.PurchaseJournalEntryId = null;
        entry.MarkAsDeleted();
        foreach (var line in entry.Lines)
        {
            line.MarkAsDeleted();
        }

        return await CommitJournalChange(transaction, cancellationToken);
    }

    private Task<bool> IsClosedPeriod(Guid tenantId, DateTime date, CancellationToken token) =>
        dbContext.AccountingMonthLocks.AnyAsync(period => period.TenantAccountId == tenantId &&
            period.Year == date.Year && period.Month == date.Month && period.IsClosed, token);

    private async Task<ActionResult> CommitJournalChange(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        CancellationToken token, ActionResult? result = null)
    {
        try
        {
            await dbContext.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return result ?? NoContent();
        }
        catch (Exception exception) when (exception.GetBaseException() is Microsoft.Data.SqlClient.SqlException { Number: 1205 })
        {
            return Conflict("Muhasebe fişi aynı anda güncellendi. İşlemi yeniden deneyin.");
        }
        finally
        {
            dbContext.ChangeTracker.Clear();
        }
    }

    [HttpGet("cash-accounts")]
    [ProducesResponseType(typeof(IReadOnlyList<CashAccountDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<CashAccountDto>>> GetCashAccounts(CancellationToken cancellationToken)
    {
        var rows = await dbContext.CashAccounts
            .AsNoTracking()
            .OrderBy(x => x.Code)
            .Select(x => new CashAccountDto(x.Id, x.Code, x.Name, x.Currency, x.Balance, x.CreatedAtUtc))
            .ToListAsync(cancellationToken);

        return Ok(rows);
    }

    [HttpGet("cash-accounts/{id:guid}")]
    [ProducesResponseType(typeof(CashAccountDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<CashAccountDto>> GetCashAccountById(Guid id, CancellationToken cancellationToken)
    {
        var row = await dbContext.CashAccounts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null)
        {
            return NotFound();
        }

        return Ok(MapCashAccount(row));
    }

    [HttpPost("cash-accounts")]
    [ProducesResponseType(typeof(Guid), StatusCodes.Status201Created)]
    public async Task<ActionResult<Guid>> CreateCashAccount([FromBody] UpsertCashAccountRequest request, CancellationToken cancellationToken)
    {
        var code = request.Code.Trim();
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(request.Name))
        {
            return BadRequest("Code and name are required.");
        }

        if (await dbContext.CashAccounts.AnyAsync(x => x.Code.ToLower() == code.ToLower(), cancellationToken))
        {
            return Conflict("Cash account code already exists.");
        }

        var row = new CashAccount
        {
            Code = code,
            Name = request.Name.Trim(),
            Currency = NormalizeCurrency(request.Currency),
            Balance = 0m
        };

        dbContext.CashAccounts.Add(row);
        await dbContext.SaveChangesAsync(cancellationToken);

        return Created($"/api/accounting/cash-accounts/{row.Id}", row.Id);
    }

    [HttpPut("cash-accounts/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> UpdateCashAccount(Guid id, [FromBody] UpsertCashAccountRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var accountQuery = dbContext.CashAccounts.Where(x => x.Id == id);
        await accountQuery.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Balance, x => x.Balance), cancellationToken);
        var row = await accountQuery.FirstOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return NotFound();
        }

        var code = request.Code.Trim();
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(request.Name))
        {
            return BadRequest("Code and name are required.");
        }

        if (await dbContext.CashAccounts.AnyAsync(x => x.Id != id && x.Code.ToLower() == code.ToLower(), cancellationToken))
        {
            return Conflict("Cash account code already exists.");
        }

        row.Code = code;
        row.Name = request.Name.Trim();
        var currency = NormalizeCurrency(request.Currency);
        if (currency != row.Currency && (row.Balance != 0 ||
            await dbContext.CashTransactions.IgnoreQueryFilters().AnyAsync(x => x.CashAccountId == id && x.TenantAccountId == row.TenantAccountId, cancellationToken)))
            return Conflict("Hareketi bulunan hesabın para birimi değiştirilemez.");
        row.Currency = currency;
        row.UpdatedAtUtc = DateTime.UtcNow;

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpDelete("cash-accounts/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> DeleteCashAccount(Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var accountQuery = dbContext.CashAccounts.Where(x => x.Id == id);
        await accountQuery.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Balance, x => x.Balance), cancellationToken);
        var row = await accountQuery.SingleOrDefaultAsync(cancellationToken);
        if (row is null) return NotFound();

        if (row.Balance != 0 || await dbContext.CashTransactions.AnyAsync(x => x.CashAccountId == id && x.TenantAccountId == row.TenantAccountId, cancellationToken))
            return Conflict("Hareketi veya bakiyesi bulunan hesap silinemez.");

        row.MarkAsDeleted();
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpGet("cash-transactions")]
    [ProducesResponseType(typeof(IReadOnlyList<CashTransactionDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<CashTransactionDto>>> GetCashTransactions(
        [FromQuery] Guid? cashAccountId,
        [FromQuery] Guid? cariAccountId,
        [FromQuery] DateTime? startDateUtc,
        [FromQuery] DateTime? endDateUtc,
        CancellationToken cancellationToken)
    {
        var query = dbContext.CashTransactions.AsNoTracking().AsQueryable();

        if (cashAccountId.HasValue)
        {
            query = query.Where(x => x.CashAccountId == cashAccountId.Value);
        }

        if (cariAccountId.HasValue)
        {
            query = query.Where(x => x.CariAccountId == cariAccountId.Value);
        }

        if (startDateUtc.HasValue)
        {
            query = query.Where(x => x.TransactionDateUtc >= startDateUtc.Value);
        }

        if (endDateUtc.HasValue)
        {
            query = query.Where(x => x.TransactionDateUtc <= endDateUtc.Value);
        }

        var rows = await query
            .OrderByDescending(x => x.TransactionDateUtc)
            .Select(x => new CashTransactionDto(x.Id, x.CashAccountId, x.CariAccountId, x.FinanceMovementId, x.Type, x.Amount, x.TransactionDateUtc, x.Description, x.ReferenceNo, x.CreatedAtUtc, x.IsReconciliationLink, x.TreasuryTransferId, x.TreasuryExchangeRate, x.TreasurySourceCurrency, x.TreasuryTargetCurrency))
            .ToListAsync(cancellationToken);

        return Ok(rows);
    }

    [HttpPost("cash-accounts/{cashAccountId:guid}/transactions")]
    [ProducesResponseType(typeof(Guid), StatusCodes.Status201Created)]
    public async Task<ActionResult<Guid>> CreateCashTransaction(Guid cashAccountId, [FromBody] CreateCashTransactionRequest request, CancellationToken cancellationToken)
    {
        if (request.Amount <= 0 || request.Amount > 9999999999999999.99m ||
            decimal.Round(request.Amount, 2) != request.Amount || !Enum.IsDefined(request.Type))
        {
            return BadRequest("Geçerli işlem türü ve iki ondalık basamaklı pozitif tutar girin.");
        }

        if (request.Type is CashTransactionType.TransferIn or CashTransactionType.TransferOut)
            return BadRequest("Virman için kaynak ve hedef hesap birlikte belirtilmelidir.");

        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var accountQuery = dbContext.CashAccounts.Where(x => x.Id == cashAccountId);
        await accountQuery.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Balance, x => x.Balance), cancellationToken);
        var account = await accountQuery.FirstOrDefaultAsync(cancellationToken);
        if (account is null)
        {
            return NotFound("Cash account not found.");
        }

        if (request.CariAccountId.HasValue)
        {
            var cariExists = await dbContext.CariAccounts.AnyAsync(x => x.Id == request.CariAccountId.Value && x.TenantAccountId == account.TenantAccountId, cancellationToken);
            if (!cariExists)
            {
                return BadRequest("Cari account not found.");
            }
        }

        FinanceMovement? movement = null;
        if (request.FinanceMovementId.HasValue)
        {
            movement = await dbContext.FinanceMovements.FirstOrDefaultAsync(x =>
                x.Id == request.FinanceMovementId.Value && x.TenantAccountId == account.TenantAccountId, cancellationToken);
            if (movement is null)
                return BadRequest("Cari hareket bulunamadı.");

            if (account.Currency != "TRY" || movement.Currency != "TRY" || movement.Amount != request.Amount ||
                (request.CariAccountId.HasValue && request.CariAccountId != movement.CariAccountId) ||
                (request.Type, movement.Type) is not ((CashTransactionType.Collection, FinanceMovementType.Collection) or
                    (CashTransactionType.Payment, FinanceMovementType.Payment)))
                return BadRequest("Tutar, para birimi, yön ve varsa cari hesap eşleşmelidir.");

            if (await dbContext.BankTransactions.AnyAsync(x => x.FinanceMovementId == movement.Id, cancellationToken) ||
                await dbContext.CashTransactions.AnyAsync(x => x.FinanceMovementId == movement.Id, cancellationToken) ||
                await dbContext.CheckNotes.AnyAsync(x => x.RelatedFinanceMovementId == movement.Id, cancellationToken))
                return Conflict("Cari hareket başka bir finans işlemine bağlı.");
        }

        account.Balance += GetCashBalanceEffect(request.Type, request.Amount);

        var tx = new CashTransaction
        {
            TenantAccountId = account.TenantAccountId,
            CashAccountId = cashAccountId,
            CariAccountId = movement?.CariAccountId ?? request.CariAccountId,
            FinanceMovementId = request.FinanceMovementId,
            IsReconciliationLink = movement is not null,
            Type = request.Type,
            Amount = request.Amount,
            TransactionDateUtc = request.TransactionDateUtc ?? DateTime.UtcNow,
            Description = request.Description,
            ReferenceNo = request.ReferenceNo
        };

        dbContext.CashTransactions.Add(tx);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return Created($"/api/accounting/cash-transactions/{tx.Id}", tx.Id);
    }

    [HttpDelete("cash-transactions/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> DeleteCashTransaction(Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var tx = await dbContext.CashTransactions.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (tx is null)
        {
            return NotFound();
        }
        if (tx.TreasuryTransferId.HasValue) return Conflict("Virman işlemi tek taraflı silinemez.");
        if (tx.IsReconciliationLink) return Conflict("Önce kasa eşleştirmesini kaldırın.");
        if (tx.FinanceMovementId.HasValue && await dbContext.CariOpenItemSettlements.AnyAsync(x => x.FinanceMovementId == tx.FinanceMovementId, cancellationToken))
            return Conflict("Önce cari belge kapatmalarını geri alın.");
        if (tx.FinanceMovementId.HasValue && await dbContext.CheckNotes.AnyAsync(x => x.RelatedFinanceMovementId == tx.FinanceMovementId, cancellationToken))
            return Conflict("Çek veya senet tahsilatına bağlı kasa işlemi silinemez.");

        var account = await dbContext.CashAccounts.FirstOrDefaultAsync(x => x.Id == tx.CashAccountId, cancellationToken);
        if (account is not null)
        {
            account.Balance -= GetCashBalanceEffect(tx.Type, tx.Amount);
        }

        if (tx.FinanceMovementId.HasValue)
        {
            await TryRollbackLinkedFinanceMovementAsync(tx.FinanceMovementId.Value, tx.Id, cancellationToken);
        }

        tx.MarkAsDeleted();
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpPost("cash-transactions/{cashTransactionId:guid}/match-finance-movement/{financeMovementId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> MatchCashTransaction(Guid cashTransactionId, Guid financeMovementId, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var tx = await dbContext.CashTransactions.FirstOrDefaultAsync(x => x.Id == cashTransactionId, cancellationToken);
        if (tx is null)
        {
            return NotFound("Cash transaction not found.");
        }

        var movement = await dbContext.FinanceMovements.FirstOrDefaultAsync(x => x.Id == financeMovementId, cancellationToken);
        if (movement is null)
        {
            return NotFound("Finance movement not found.");
        }

        if (tx.TenantAccountId != movement.TenantAccountId) return NotFound();
        if (tx.FinanceMovementId == movement.Id) return NoContent();
        if (tx.FinanceMovementId.HasValue) return Conflict("Kasa işlemi zaten eşleştirilmiş.");
        var currency = await dbContext.CashAccounts.Where(x => x.Id == tx.CashAccountId && x.TenantAccountId == tx.TenantAccountId).Select(x => x.Currency).SingleOrDefaultAsync(cancellationToken);
        if (currency != movement.Currency || tx.Amount != (movement.OriginalAmount ?? movement.Amount) || (tx.CariAccountId.HasValue && tx.CariAccountId != movement.CariAccountId) ||
            (tx.Type, movement.Type) is not ((CashTransactionType.Collection, FinanceMovementType.Collection) or
                (CashTransactionType.Payment, FinanceMovementType.Payment)))
        {
            return BadRequest("Tutar, yön ve varsa cari hesap eşleşmelidir.");
        }
        if (await dbContext.BankTransactions.AnyAsync(x => x.FinanceMovementId == movement.Id, cancellationToken) ||
            await dbContext.CashTransactions.AnyAsync(x => x.FinanceMovementId == movement.Id, cancellationToken) ||
            await dbContext.CheckNotes.AnyAsync(x => x.RelatedFinanceMovementId == movement.Id, cancellationToken))
            return Conflict("Cari hareket bir kasa veya banka işlemine bağlı.");

        tx.FinanceMovementId = movement.Id;
        tx.IsReconciliationLink = true;
        tx.UpdatedAtUtc = DateTime.UtcNow;

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpDelete("cash-transactions/{cashTransactionId:guid}/match-finance-movement")]
    public async Task<IActionResult> UnmatchCashTransaction(Guid cashTransactionId, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var tx = await dbContext.CashTransactions.SingleOrDefaultAsync(x => x.Id == cashTransactionId, cancellationToken);
        if (tx is null) return NotFound();
        if (!tx.FinanceMovementId.HasValue) return NoContent();
        if (!tx.IsReconciliationLink) return Conflict("Bu bağlantı tahsilat veya ödeme kaydının parçasıdır.");
        tx.FinanceMovementId = null;
        tx.IsReconciliationLink = false;
        tx.UpdatedAtUtc = DateTime.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpGet("cash-transactions/{cashTransactionId:guid}/match-candidates")]
    public async Task<IActionResult> GetCashMatchCandidates(Guid cashTransactionId, CancellationToken cancellationToken)
    {
        var tx = await dbContext.CashTransactions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == cashTransactionId, cancellationToken);
        if (tx is null) return NotFound();
        if (tx.FinanceMovementId.HasValue || tx.Type is not (CashTransactionType.Collection or CashTransactionType.Payment))
            return Ok(Array.Empty<object>());

        var currency = await dbContext.CashAccounts.Where(x => x.Id == tx.CashAccountId && x.TenantAccountId == tx.TenantAccountId).Select(x => x.Currency).SingleOrDefaultAsync(cancellationToken);
        var type = tx.Type == CashTransactionType.Collection ? FinanceMovementType.Collection : FinanceMovementType.Payment;
        var candidates = await (
            from movement in dbContext.FinanceMovements.AsNoTracking()
            join cari in dbContext.CariAccounts on movement.CariAccountId equals cari.Id
            where movement.TenantAccountId == tx.TenantAccountId &&
                movement.Currency == currency && movement.Type == type && (movement.OriginalAmount ?? movement.Amount) == tx.Amount &&
                (!tx.CariAccountId.HasValue || tx.CariAccountId == movement.CariAccountId) &&
                !dbContext.BankTransactions.Any(x => x.FinanceMovementId == movement.Id) &&
                !dbContext.CashTransactions.Any(x => x.FinanceMovementId == movement.Id) &&
                !dbContext.CheckNotes.Any(x => x.RelatedFinanceMovementId == movement.Id)
            orderby movement.MovementDateUtc descending, movement.Id
            select new { movement.Id, cariName = cari.Name, movement.MovementDateUtc, movement.ReferenceNo }
        ).Take(50).ToListAsync(cancellationToken);
        return Ok(candidates);
    }

    [HttpGet("bank-accounts")]
    [ProducesResponseType(typeof(IReadOnlyList<BankAccountDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<BankAccountDto>>> GetBankAccounts(CancellationToken cancellationToken)
    {
        var rows = await dbContext.BankAccounts
            .AsNoTracking()
            .OrderBy(x => x.BankName)
            .ThenBy(x => x.Iban)
            .Select(x => new BankAccountDto(x.Id, x.BankName, x.BranchName, x.Iban, x.Currency, x.Balance, x.CreatedAtUtc))
            .ToListAsync(cancellationToken);

        return Ok(rows);
    }

    [HttpGet("bank-accounts/{id:guid}")]
    [ProducesResponseType(typeof(BankAccountDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<BankAccountDto>> GetBankAccountById(Guid id, CancellationToken cancellationToken)
    {
        var row = await dbContext.BankAccounts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null)
        {
            return NotFound();
        }

        return Ok(MapBankAccount(row));
    }

    [HttpPost("bank-accounts")]
    [ProducesResponseType(typeof(Guid), StatusCodes.Status201Created)]
    public async Task<ActionResult<Guid>> CreateBankAccount([FromBody] UpsertBankAccountRequest request, CancellationToken cancellationToken)
    {
        var iban = NormalizeIban(request.Iban);
        if (string.IsNullOrWhiteSpace(request.BankName) || string.IsNullOrWhiteSpace(iban))
        {
            return BadRequest("Bank name and IBAN are required.");
        }

        if (await dbContext.BankAccounts.AnyAsync(x => x.Iban.ToUpper() == iban, cancellationToken))
        {
            return Conflict("IBAN already exists.");
        }

        var row = new BankAccount
        {
            BankName = request.BankName.Trim(),
            BranchName = request.BranchName.Trim(),
            Iban = iban,
            Currency = NormalizeCurrency(request.Currency),
            Balance = 0m
        };

        dbContext.BankAccounts.Add(row);
        await dbContext.SaveChangesAsync(cancellationToken);

        return Created($"/api/accounting/bank-accounts/{row.Id}", row.Id);
    }

    [HttpPut("bank-accounts/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> UpdateBankAccount(Guid id, [FromBody] UpsertBankAccountRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var accountQuery = dbContext.BankAccounts.Where(x => x.Id == id);
        await accountQuery.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Balance, x => x.Balance), cancellationToken);
        var row = await accountQuery.FirstOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return NotFound();
        }

        var iban = NormalizeIban(request.Iban);
        if (string.IsNullOrWhiteSpace(request.BankName) || string.IsNullOrWhiteSpace(iban))
        {
            return BadRequest("Bank name and IBAN are required.");
        }

        if (await dbContext.BankAccounts.AnyAsync(x => x.Id != id && x.Iban.ToUpper() == iban, cancellationToken))
        {
            return Conflict("IBAN already exists.");
        }

        row.BankName = request.BankName.Trim();
        row.BranchName = request.BranchName.Trim();
        row.Iban = iban;
        var currency = NormalizeCurrency(request.Currency);
        if (currency != row.Currency && (row.Balance != 0 ||
            await dbContext.BankTransactions.IgnoreQueryFilters().AnyAsync(x => x.BankAccountId == id && x.TenantAccountId == row.TenantAccountId, cancellationToken)))
            return Conflict("Hareketi bulunan hesabın para birimi değiştirilemez.");
        row.Currency = currency;
        row.UpdatedAtUtc = DateTime.UtcNow;

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpDelete("bank-accounts/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> DeleteBankAccount(Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var accountQuery = dbContext.BankAccounts.Where(x => x.Id == id);
        await accountQuery.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Balance, x => x.Balance), cancellationToken);
        var row = await accountQuery.SingleOrDefaultAsync(cancellationToken);
        if (row is null) return NotFound();

        if (row.Balance != 0 || await dbContext.BankTransactions.AnyAsync(x => x.BankAccountId == id && x.TenantAccountId == row.TenantAccountId, cancellationToken))
            return Conflict("Hareketi veya bakiyesi bulunan hesap silinemez.");

        row.MarkAsDeleted();
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpGet("bank-transactions")]
    [ProducesResponseType(typeof(IReadOnlyList<BankTransactionDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<BankTransactionDto>>> GetBankTransactions(
        [FromQuery] Guid? bankAccountId,
        [FromQuery] Guid? cariAccountId,
        [FromQuery] DateTime? startDateUtc,
        [FromQuery] DateTime? endDateUtc,
        CancellationToken cancellationToken)
    {
        var query = dbContext.BankTransactions.AsNoTracking().AsQueryable();

        if (bankAccountId.HasValue)
        {
            query = query.Where(x => x.BankAccountId == bankAccountId.Value);
        }

        if (cariAccountId.HasValue)
        {
            query = query.Where(x => x.CariAccountId == cariAccountId.Value);
        }

        if (startDateUtc.HasValue)
        {
            query = query.Where(x => x.TransactionDateUtc >= startDateUtc.Value);
        }

        if (endDateUtc.HasValue)
        {
            query = query.Where(x => x.TransactionDateUtc <= endDateUtc.Value);
        }

        var rows = await query
            .OrderByDescending(x => x.TransactionDateUtc)
            .Select(x => new BankTransactionDto(x.Id, x.BankAccountId, x.CariAccountId, x.FinanceMovementId, x.Type, x.Amount, x.TransactionDateUtc, x.Description, x.ReferenceNo, x.CreatedAtUtc, x.IsStatementMatch, x.TreasuryTransferId, x.TreasuryExchangeRate, x.TreasurySourceCurrency, x.TreasuryTargetCurrency))
            .ToListAsync(cancellationToken);

        return Ok(rows);
    }

    [HttpPost("bank-accounts/{bankAccountId:guid}/transactions")]
    [ProducesResponseType(typeof(Guid), StatusCodes.Status201Created)]
    public async Task<ActionResult<Guid>> CreateBankTransaction(Guid bankAccountId, [FromBody] CreateBankTransactionRequest request, CancellationToken cancellationToken)
    {
        if (request.Amount <= 0 || request.Amount > 9999999999999999.99m ||
            decimal.Round(request.Amount, 2) != request.Amount || !Enum.IsDefined(request.Type))
        {
            return BadRequest("Geçerli işlem türü ve iki ondalık basamaklı pozitif tutar girin.");
        }

        if (request.Type is BankTransactionType.TransferIn or BankTransactionType.TransferOut)
            return BadRequest("Virman için kaynak ve hedef hesap birlikte belirtilmelidir.");

        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var accountQuery = dbContext.BankAccounts.Where(x => x.Id == bankAccountId);
        await accountQuery.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Balance, x => x.Balance), cancellationToken);
        var account = await accountQuery.FirstOrDefaultAsync(cancellationToken);
        if (account is null)
        {
            return NotFound("Bank account not found.");
        }

        if (request.CariAccountId.HasValue)
        {
            var cariExists = await dbContext.CariAccounts.AnyAsync(x => x.Id == request.CariAccountId.Value && x.TenantAccountId == account.TenantAccountId, cancellationToken);
            if (!cariExists)
            {
                return BadRequest("Cari account not found.");
            }
        }

        FinanceMovement? movement = null;
        if (request.FinanceMovementId.HasValue)
        {
            movement = await dbContext.FinanceMovements.FirstOrDefaultAsync(x =>
                x.Id == request.FinanceMovementId.Value && x.TenantAccountId == account.TenantAccountId, cancellationToken);
            if (movement is null)
                return BadRequest("Cari hareket bulunamadı.");

            if (account.Currency != "TRY" || movement.Currency != "TRY" || movement.Amount != request.Amount ||
                (request.CariAccountId.HasValue && request.CariAccountId != movement.CariAccountId) ||
                (request.Type, movement.Type) is not ((BankTransactionType.Collection, FinanceMovementType.Collection) or
                    (BankTransactionType.Payment, FinanceMovementType.Payment)))
                return BadRequest("Tutar, para birimi, yön ve varsa cari hesap eşleşmelidir.");

            if (await dbContext.BankTransactions.AnyAsync(x => x.FinanceMovementId == movement.Id, cancellationToken) ||
                await dbContext.CashTransactions.AnyAsync(x => x.FinanceMovementId == movement.Id, cancellationToken) ||
                await dbContext.CheckNotes.AnyAsync(x => x.RelatedFinanceMovementId == movement.Id, cancellationToken))
                return Conflict("Cari hareket başka bir finans işlemine bağlı.");
        }

        account.Balance += GetBankBalanceEffect(request.Type, request.Amount);

        var tx = new BankTransaction
        {
            TenantAccountId = account.TenantAccountId,
            BankAccountId = bankAccountId,
            CariAccountId = movement?.CariAccountId ?? request.CariAccountId,
            FinanceMovementId = request.FinanceMovementId,
            IsStatementMatch = movement is not null,
            Type = request.Type,
            Amount = request.Amount,
            TransactionDateUtc = request.TransactionDateUtc ?? DateTime.UtcNow,
            Description = request.Description,
            ReferenceNo = request.ReferenceNo
        };

        dbContext.BankTransactions.Add(tx);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return Created($"/api/accounting/bank-transactions/{tx.Id}", tx.Id);
    }

    [HttpDelete("bank-transactions/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> DeleteBankTransaction(Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var tx = await dbContext.BankTransactions.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (tx is null)
        {
            return NotFound();
        }
        if (tx.TreasuryTransferId.HasValue) return Conflict("Virman işlemi tek taraflı silinemez.");
        if (tx.IsStatementMatch) return Conflict("Önce banka eşleştirmesini kaldırın.");
        if (tx.FinanceMovementId.HasValue && await dbContext.CariOpenItemSettlements.AnyAsync(x => x.FinanceMovementId == tx.FinanceMovementId, cancellationToken))
            return Conflict("Önce cari belge kapatmalarını geri alın.");
        if (tx.FinanceMovementId.HasValue && await dbContext.CheckNotes.AnyAsync(x => x.RelatedFinanceMovementId == tx.FinanceMovementId, cancellationToken))
            return Conflict("Çek veya senet tahsilatına bağlı banka işlemi silinemez.");

        var account = await dbContext.BankAccounts.FirstOrDefaultAsync(x => x.Id == tx.BankAccountId, cancellationToken);
        if (account is not null)
        {
            account.Balance -= GetBankBalanceEffect(tx.Type, tx.Amount);
        }

        if (tx.FinanceMovementId.HasValue)
        {
            await TryRollbackLinkedFinanceMovementAsync(tx.FinanceMovementId.Value, tx.Id, cancellationToken);
        }

        tx.MarkAsDeleted();
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpGet("bank-transactions/{bankTransactionId:guid}/match-candidates")]
    public async Task<IActionResult> GetBankMatchCandidates(Guid bankTransactionId, CancellationToken cancellationToken)
    {
        var tx = await dbContext.BankTransactions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == bankTransactionId, cancellationToken);
        if (tx is null) return NotFound();
        if (tx.FinanceMovementId.HasValue || tx.Type is not (BankTransactionType.Collection or BankTransactionType.Payment))
            return Ok(Array.Empty<object>());
        var currency = await dbContext.BankAccounts.Where(x => x.Id == tx.BankAccountId && x.TenantAccountId == tx.TenantAccountId).Select(x => x.Currency).SingleOrDefaultAsync(cancellationToken);
        var type = tx.Type == BankTransactionType.Collection ? FinanceMovementType.Collection : FinanceMovementType.Payment;
        var candidates = await (
            from movement in dbContext.FinanceMovements.AsNoTracking()
            join cari in dbContext.CariAccounts on movement.CariAccountId equals cari.Id
            where movement.TenantAccountId == tx.TenantAccountId && movement.Currency == currency && movement.Type == type && (movement.OriginalAmount ?? movement.Amount) == tx.Amount &&
                (!tx.CariAccountId.HasValue || tx.CariAccountId == movement.CariAccountId) &&
                !dbContext.BankTransactions.Any(x => x.FinanceMovementId == movement.Id) &&
                !dbContext.CashTransactions.Any(x => x.FinanceMovementId == movement.Id)
            orderby movement.MovementDateUtc descending, movement.Id
            select new { movement.Id, cariName = cari.Name, movement.MovementDateUtc, movement.ReferenceNo }
        ).Take(50).ToListAsync(cancellationToken);
        return Ok(candidates);
    }

    [HttpPost("bank-transactions/{bankTransactionId:guid}/match-finance-movement/{financeMovementId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> MatchBankTransaction(Guid bankTransactionId, Guid financeMovementId, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var tx = await dbContext.BankTransactions.FirstOrDefaultAsync(x => x.Id == bankTransactionId, cancellationToken);
        if (tx is null)
        {
            return NotFound("Bank transaction not found.");
        }

        var movement = await dbContext.FinanceMovements.FirstOrDefaultAsync(x => x.Id == financeMovementId, cancellationToken);
        if (movement is null)
        {
            return NotFound("Finance movement not found.");
        }

        if (tx.TenantAccountId != movement.TenantAccountId) return NotFound();
        if (tx.FinanceMovementId == movement.Id) return NoContent();
        if (tx.FinanceMovementId.HasValue) return Conflict("Banka işlemi zaten eşleştirilmiş.");
        var currency = await dbContext.BankAccounts.Where(x => x.Id == tx.BankAccountId && x.TenantAccountId == tx.TenantAccountId).Select(x => x.Currency).SingleOrDefaultAsync(cancellationToken);
        if (currency != movement.Currency || tx.Amount != (movement.OriginalAmount ?? movement.Amount) ||
            (tx.CariAccountId.HasValue && tx.CariAccountId != movement.CariAccountId) ||
            (tx.Type, movement.Type) is not ((BankTransactionType.Collection, FinanceMovementType.Collection) or
                (BankTransactionType.Payment, FinanceMovementType.Payment)))
        {
            return BadRequest("Tutar, yön ve varsa cari hesap eşleşmelidir.");
        }
        if (await dbContext.BankTransactions.AnyAsync(x => x.FinanceMovementId == movement.Id, cancellationToken) ||
            await dbContext.CashTransactions.AnyAsync(x => x.FinanceMovementId == movement.Id, cancellationToken))
            return Conflict("Cari hareket bir kasa veya banka işlemine bağlı.");

        tx.FinanceMovementId = movement.Id;
        tx.IsStatementMatch = true;
        tx.UpdatedAtUtc = DateTime.UtcNow;

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpDelete("bank-transactions/{bankTransactionId:guid}/match-finance-movement")]
    public async Task<IActionResult> UnmatchBankTransaction(Guid bankTransactionId, CancellationToken cancellationToken)
    {
        var tx = await dbContext.BankTransactions.SingleOrDefaultAsync(x => x.Id == bankTransactionId, cancellationToken);
        if (tx is null) return NotFound();
        if (!tx.FinanceMovementId.HasValue) return NoContent();
        if (!tx.IsStatementMatch) return Conflict("Bu bağlantı tahsilat veya ödeme kaydının parçasıdır.");
        tx.FinanceMovementId = null;
        tx.IsStatementMatch = false;
        tx.UpdatedAtUtc = DateTime.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    [HttpPost("treasury-transfers")]
    public async Task<ActionResult<Guid>> CreateTreasuryTransfer([FromBody] CreateTreasuryTransferRequest request, CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId) return Forbid();
        if (request.TransferId == Guid.Empty || request.SourceAccountId == Guid.Empty || request.TargetAccountId == Guid.Empty ||
            !Enum.IsDefined(request.SourceChannel) || !Enum.IsDefined(request.TargetChannel) ||
            (request.SourceChannel == request.TargetChannel && request.SourceAccountId == request.TargetAccountId) ||
            request.Amount <= 0 || request.Amount > 9999999999999999.99m || decimal.Round(request.Amount, 2) != request.Amount ||
            request.Description?.Length > 300)
            return BadRequest("Geçerli kaynak, hedef ve tutar girin.");

        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);

        var endpoints = new[] { (request.SourceChannel, request.SourceAccountId, Outgoing: true),
            (request.TargetChannel, request.TargetAccountId, Outgoing: false) };
        var cashAccounts = new Dictionary<Guid, CashAccount>();
        var bankAccounts = new Dictionary<Guid, BankAccount>();
        foreach (var (channel, id, _) in endpoints.OrderBy(x => x.Item1).ThenBy(x => x.Item2))
        {
            if (channel == TreasuryChannel.Cash)
            {
                var query = dbContext.CashAccounts.Where(x => x.Id == id && x.TenantAccountId == tenantId);
                await query.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Balance, x => x.Balance), cancellationToken);
                var account = await query.SingleOrDefaultAsync(cancellationToken);
                if (account is null) return NotFound("Kasa hesabı bulunamadı.");
                cashAccounts.Add(id, account);
            }
            else
            {
                var query = dbContext.BankAccounts.Where(x => x.Id == id && x.TenantAccountId == tenantId);
                await query.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Balance, x => x.Balance), cancellationToken);
                var account = await query.SingleOrDefaultAsync(cancellationToken);
                if (account is null) return NotFound("Banka hesabı bulunamadı.");
                bankAccounts.Add(id, account);
            }
        }

        string Currency(TreasuryChannel channel, Guid id) => channel == TreasuryChannel.Cash ? cashAccounts[id].Currency : bankAccounts[id].Currency;
        var sourceCurrency = Currency(request.SourceChannel, request.SourceAccountId);
        var targetCurrency = Currency(request.TargetChannel, request.TargetAccountId);
        var sameCurrency = sourceCurrency == targetCurrency;
        if (sameCurrency && request.ExchangeRate.HasValue && request.ExchangeRate != 1m)
            return BadRequest("Aynı para biriminde kur 1 olmalıdır.");
        if (!sameCurrency && !request.ExchangeRate.HasValue)
            return BadRequest("Farklı para birimleri için hedef para birimi cinsinden kur girin.");

        var exchangeRate = request.ExchangeRate ?? 1m;
        if (exchangeRate <= 0 || exchangeRate > 9999999999.99999999m || decimal.Round(exchangeRate, 8) != exchangeRate)
            return BadRequest("Kur pozitif olmalı ve en fazla sekiz ondalık basamak içermelidir.");

        var targetAmount = decimal.Round(request.Amount * exchangeRate, 2, MidpointRounding.AwayFromZero);
        if (targetAmount <= 0 || targetAmount > 9999999999999999.99m)
            return BadRequest("Hedef tutar geçerli bir para tutarı olmalıdır.");

        var oldCash = await dbContext.CashTransactions.IgnoreQueryFilters().Where(x => x.TenantAccountId == tenantId && x.TreasuryTransferId == request.TransferId).ToListAsync(cancellationToken);
        var oldBank = await dbContext.BankTransactions.IgnoreQueryFilters().Where(x => x.TenantAccountId == tenantId && x.TreasuryTransferId == request.TransferId).ToListAsync(cancellationToken);
        if (oldCash.Count + oldBank.Count > 0)
        {
            if (oldCash.Any(x => x.IsDeleted) || oldBank.Any(x => x.IsDeleted)) return Conflict("Virman iptal edilmiş.");
            var same = oldCash.Count + oldBank.Count == 2 && endpoints.All(endpoint =>
                endpoint.Item1 == TreasuryChannel.Cash
                    ? oldCash.Any(x => x.CashAccountId == endpoint.Item2 && x.Amount == (endpoint.Outgoing ? request.Amount : targetAmount) && (x.TreasuryExchangeRate ?? 1m) == exchangeRate &&
                        x.Type == (endpoint.Outgoing ? CashTransactionType.TransferOut : CashTransactionType.TransferIn) &&
                        x.Description == request.Description && (!request.TransactionDateUtc.HasValue || x.TransactionDateUtc == request.TransactionDateUtc))
                    : oldBank.Any(x => x.BankAccountId == endpoint.Item2 && x.Amount == (endpoint.Outgoing ? request.Amount : targetAmount) && (x.TreasuryExchangeRate ?? 1m) == exchangeRate &&
                        x.Type == (endpoint.Outgoing ? BankTransactionType.TransferOut : BankTransactionType.TransferIn) &&
                        x.Description == request.Description && (!request.TransactionDateUtc.HasValue || x.TransactionDateUtc == request.TransactionDateUtc)));
            return same ? Ok(request.TransferId) : Conflict("Virman numarası başka bir işlemin parçasıdır.");
        }

        var date = request.TransactionDateUtc ?? DateTime.UtcNow;
        foreach (var (channel, id, outgoing) in endpoints)
        {
            var amount = outgoing ? request.Amount : targetAmount;
            var effect = outgoing ? -amount : amount;
            if (channel == TreasuryChannel.Cash)
            {
                cashAccounts[id].Balance += effect;
                dbContext.CashTransactions.Add(new CashTransaction
                {
                    TenantAccountId = tenantId, TreasuryTransferId = request.TransferId, CashAccountId = id,
                    Type = outgoing ? CashTransactionType.TransferOut : CashTransactionType.TransferIn,
                    Amount = amount, TransactionDateUtc = date, Description = request.Description,
                    TreasuryExchangeRate = exchangeRate, TreasurySourceCurrency = sourceCurrency, TreasuryTargetCurrency = targetCurrency,
                    ReferenceNo = $"VIR-{request.TransferId:N}"
                });
            }
            else
            {
                bankAccounts[id].Balance += effect;
                dbContext.BankTransactions.Add(new BankTransaction
                {
                    TenantAccountId = tenantId, TreasuryTransferId = request.TransferId, BankAccountId = id,
                    Type = outgoing ? BankTransactionType.TransferOut : BankTransactionType.TransferIn,
                    Amount = amount, TransactionDateUtc = date, Description = request.Description,
                    TreasuryExchangeRate = exchangeRate, TreasurySourceCurrency = sourceCurrency, TreasuryTargetCurrency = targetCurrency,
                    ReferenceNo = $"VIR-{request.TransferId:N}"
                });
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Ok(request.TransferId);
    }

    [HttpDelete("treasury-transfers/{id:guid}")]
    public async Task<IActionResult> CancelTreasuryTransfer(Guid id, CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId) return Forbid();
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var cashRows = await dbContext.CashTransactions.Where(x => x.TenantAccountId == tenantId && x.TreasuryTransferId == id).ToListAsync(cancellationToken);
        var bankRows = await dbContext.BankTransactions.Where(x => x.TenantAccountId == tenantId && x.TreasuryTransferId == id).ToListAsync(cancellationToken);
        if (cashRows.Count + bankRows.Count == 0)
        {
            var cancelled = await dbContext.CashTransactions.IgnoreQueryFilters().AnyAsync(x => x.TenantAccountId == tenantId && x.TreasuryTransferId == id && x.IsDeleted, cancellationToken) ||
                await dbContext.BankTransactions.IgnoreQueryFilters().AnyAsync(x => x.TenantAccountId == tenantId && x.TreasuryTransferId == id && x.IsDeleted, cancellationToken);
            return cancelled ? NoContent() : NotFound();
        }
        if (cashRows.Count + bankRows.Count != 2) return Conflict("Virman kayıtları tutarsız.");

        foreach (var row in cashRows.OrderBy(x => x.CashAccountId))
        {
            var query = dbContext.CashAccounts.Where(x => x.Id == row.CashAccountId && x.TenantAccountId == tenantId);
            await query.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Balance, x => x.Balance), cancellationToken);
            var account = await query.SingleOrDefaultAsync(cancellationToken);
            if (account is null) return Conflict("Virman hesabı bulunamadı.");
            account.Balance -= GetCashBalanceEffect(row.Type, row.Amount);
            row.MarkAsDeleted();
        }
        foreach (var row in bankRows.OrderBy(x => x.BankAccountId))
        {
            var query = dbContext.BankAccounts.Where(x => x.Id == row.BankAccountId && x.TenantAccountId == tenantId);
            await query.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Balance, x => x.Balance), cancellationToken);
            var account = await query.SingleOrDefaultAsync(cancellationToken);
            if (account is null) return Conflict("Virman hesabı bulunamadı.");
            account.Balance -= GetBankBalanceEffect(row.Type, row.Amount);
            row.MarkAsDeleted();
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpPost("collections-payments")]
    [ProducesResponseType(typeof(CollectionPaymentResultDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<CollectionPaymentResultDto>> CreateCollectionPayment([FromBody] CreateCollectionPaymentRequest request, CancellationToken cancellationToken)
    {
        if (request.Amount <= 0 || request.Amount > 9999999999999999.99m || decimal.Round(request.Amount, 2) != request.Amount ||
            !Enum.IsDefined(request.Type) || !Enum.IsDefined(request.Channel))
        {
            return BadRequest("Geçerli tahsilat veya ödeme türü ve kuruş hassasiyetinde pozitif tutar girin.");
        }
        await using var trx = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        await dbContext.CariAccounts.Where(x => x.Id == request.CariAccountId).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.CurrentBalance, x => x.CurrentBalance), cancellationToken);
        var cari = await dbContext.CariAccounts.FirstOrDefaultAsync(x => x.Id == request.CariAccountId, cancellationToken);
        if (cari is null)
        {
            return NotFound("Cari account not found.");
        }

        if (request.Type == FinanceMovementType.Collection && cari.Type == CariType.Supplier)
        {
            return Conflict("Collection can only be used for buyer/BCH or both cari types.");
        }

        if (request.Type == FinanceMovementType.Payment && cari.Type == CariType.BuyerBch)
        {
            return Conflict("Payment can only be used for supplier/both cari types.");
        }

        var conversion = FinanceMovementCurrency.Convert(request.Amount, request.Currency, request.ExchangeRate);
        var movement = new FinanceMovement
        {
            TenantAccountId = cari.TenantAccountId,
            CariAccountId = cari.Id,
            Type = request.Type,
            Amount = conversion.Amount, Currency = conversion.Currency, OriginalAmount = conversion.OriginalAmount, ExchangeRate = conversion.Rate,
            MovementDateUtc = request.TransactionDateUtc ?? DateTime.UtcNow,
            Description = request.Description,
            ReferenceNo = request.ReferenceNo
        };

        Guid? cashTxId = null;
        Guid? bankTxId = null;
        decimal treasuryBalance;

        if (request.Channel == TreasuryChannel.Cash)
        {
            var cashQuery = dbContext.CashAccounts.Where(x => x.Id == request.TreasuryAccountId && x.TenantAccountId == cari.TenantAccountId);
            await cashQuery.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Balance, x => x.Balance), cancellationToken);
            var cashAccount = await cashQuery.FirstOrDefaultAsync(cancellationToken);
            if (cashAccount is null)
            {
                return BadRequest("Cash account not found.");
            }
            if (cashAccount.Currency != conversion.Currency) return BadRequest("Hesap para birimi ile işlem para birimi aynı olmalıdır.");

            var txType = request.Type == FinanceMovementType.Collection
                ? CashTransactionType.Collection
                : CashTransactionType.Payment;

            cashAccount.Balance += GetCashBalanceEffect(txType, request.Amount);

            var tx = new CashTransaction
            {
                TenantAccountId = cari.TenantAccountId,
                CashAccountId = cashAccount.Id,
                CariAccountId = cari.Id,
                FinanceMovementId = movement.Id,
                Type = txType,
                Amount = request.Amount,
                TransactionDateUtc = movement.MovementDateUtc,
                Description = request.Description,
                ReferenceNo = request.ReferenceNo
            };

            dbContext.CashTransactions.Add(tx);
            cashTxId = tx.Id;
            treasuryBalance = cashAccount.Balance;
        }
        else
        {
            var bankQuery = dbContext.BankAccounts.Where(x => x.Id == request.TreasuryAccountId && x.TenantAccountId == cari.TenantAccountId);
            await bankQuery.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Balance, x => x.Balance), cancellationToken);
            var bankAccount = await bankQuery.FirstOrDefaultAsync(cancellationToken);
            if (bankAccount is null)
            {
                return BadRequest("Bank account not found.");
            }
            if (bankAccount.Currency != conversion.Currency) return BadRequest("Hesap para birimi ile işlem para birimi aynı olmalıdır.");

            var txType = request.Type == FinanceMovementType.Collection
                ? BankTransactionType.Collection
                : BankTransactionType.Payment;

            bankAccount.Balance += GetBankBalanceEffect(txType, request.Amount);

            var tx = new BankTransaction
            {
                TenantAccountId = cari.TenantAccountId,
                BankAccountId = bankAccount.Id,
                CariAccountId = cari.Id,
                FinanceMovementId = movement.Id,
                Type = txType,
                Amount = request.Amount,
                TransactionDateUtc = movement.MovementDateUtc,
                Description = request.Description,
                ReferenceNo = request.ReferenceNo
            };

            dbContext.BankTransactions.Add(tx);
            bankTxId = tx.Id;
            treasuryBalance = bankAccount.Balance;
        }

        dbContext.FinanceMovements.Add(movement);

        if (request.Type == FinanceMovementType.Collection)
        {
            cari.CurrentBalance -= conversion.Amount;
        }
        else
        {
            cari.CurrentBalance += conversion.Amount;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await trx.CommitAsync(cancellationToken);

        return Ok(new CollectionPaymentResultDto(
            movement.Id,
            cashTxId,
            bankTxId,
            cari.CurrentBalance,
            treasuryBalance));
    }

    private static ChartOfAccountDto MapChartOfAccount(ChartOfAccount x)
        => new(x.Id, x.Code, x.Name, x.Type, x.IsActive, x.CreatedAtUtc);

    private static JournalEntryDto MapJournalEntry(
        JournalEntry entry,
        IReadOnlyList<JournalEntryLine> lines,
        IReadOnlyDictionary<Guid, ChartOfAccount> accountMap,
        bool includeLines)
    {
        var mappedLines = includeLines
            ? lines.Select(x => MapJournalLine(x, accountMap.GetValueOrDefault(x.ChartOfAccountId))).ToList()
            : [];

        return new JournalEntryDto(
            entry.Id,
            entry.VoucherNo,
            entry.EntryDateUtc,
            entry.Status,
            entry.Description,
            lines.Sum(x => x.Debit),
            lines.Sum(x => x.Credit),
            mappedLines,
            entry.CreatedAtUtc);
    }

    private static JournalEntryLineDto MapJournalLine(JournalEntryLine line, ChartOfAccount? account)
        => new(
            line.Id,
            line.ChartOfAccountId,
            account?.Code ?? string.Empty,
            account?.Name ?? string.Empty,
            line.Debit,
            line.Credit,
            line.Description);

    private static CashAccountDto MapCashAccount(CashAccount x)
        => new(x.Id, x.Code, x.Name, x.Currency, x.Balance, x.CreatedAtUtc);

    private static CashTransactionDto MapCashTransaction(CashTransaction x)
        => new(
            x.Id,
            x.CashAccountId,
            x.CariAccountId,
            x.FinanceMovementId,
            x.Type,
            x.Amount,
            x.TransactionDateUtc,
            x.Description,
            x.ReferenceNo,
            x.CreatedAtUtc, x.IsReconciliationLink, x.TreasuryTransferId, x.TreasuryExchangeRate, x.TreasurySourceCurrency, x.TreasuryTargetCurrency);

    private static BankAccountDto MapBankAccount(BankAccount x)
        => new(x.Id, x.BankName, x.BranchName, x.Iban, x.Currency, x.Balance, x.CreatedAtUtc);

    private static BankTransactionDto MapBankTransaction(BankTransaction x)
        => new(
            x.Id,
            x.BankAccountId,
            x.CariAccountId,
            x.FinanceMovementId,
            x.Type,
            x.Amount,
            x.TransactionDateUtc,
            x.Description,
            x.ReferenceNo,
            x.CreatedAtUtc, x.IsStatementMatch, x.TreasuryTransferId, x.TreasuryExchangeRate, x.TreasurySourceCurrency, x.TreasuryTargetCurrency);

    private async Task<(bool IsValid, string? Error, decimal TotalDebit, decimal TotalCredit)> ValidateJournalLinesAsync(
        IReadOnlyList<UpsertJournalEntryLineRequest> lines,
        CancellationToken cancellationToken)
    {
        if (lines.Count == 0)
        {
            return (false, "Journal entry must have at least one line.", 0m, 0m);
        }

        var accountIds = lines.Select(x => x.ChartOfAccountId).Distinct().ToList();
        var accountCount = await dbContext.ChartOfAccounts.CountAsync(x => accountIds.Contains(x.Id), cancellationToken);
        if (accountCount != accountIds.Count)
        {
            return (false, "One or more chart of accounts were not found.", 0m, 0m);
        }

        foreach (var line in lines)
        {
            if (line.Debit < 0 || line.Credit < 0)
            {
                return (false, "Debit/Credit cannot be negative.", 0m, 0m);
            }

            if ((line.Debit <= 0 && line.Credit <= 0) || (line.Debit > 0 && line.Credit > 0))
            {
                return (false, "Each line must have only debit or only credit.", 0m, 0m);
            }
        }

        var totalDebit = lines.Sum(x => x.Debit);
        var totalCredit = lines.Sum(x => x.Credit);
        return (true, null, totalDebit, totalCredit);
    }

    private async Task<string> GenerateVoucherNoAsync(CancellationToken cancellationToken)
    {
        var stamp = DateTime.UtcNow;
        var prefix = $"JV-{stamp:yyyyMMdd}";

        for (var i = 1; i <= 9999; i++)
        {
            var candidate = $"{prefix}-{i:0000}";
            var exists = await dbContext.JournalEntries.AnyAsync(x => x.VoucherNo == candidate, cancellationToken);
            if (!exists)
            {
                return candidate;
            }
        }

        return $"JV-{stamp:yyyyMMddHHmmss}";
    }

    private async Task<string> GenerateReverseVoucherNoAsync(string baseVoucher, CancellationToken cancellationToken)
    {
        var normalized = string.IsNullOrWhiteSpace(baseVoucher) ? "REV" : baseVoucher.Trim();

        for (var i = 1; i <= 999; i++)
        {
            var suffix = $"-REV{i:000}";
            var prefix = normalized[..Math.Min(normalized.Length, 30 - suffix.Length)];
            var candidate = prefix + suffix;
            var exists = await dbContext.JournalEntries.AnyAsync(x => x.VoucherNo == candidate, cancellationToken);
            if (!exists)
            {
                return candidate;
            }
        }

        return $"REV-{Guid.NewGuid():N}"[..30];
    }

    private async Task TryRollbackLinkedFinanceMovementAsync(Guid financeMovementId, Guid transactionId, CancellationToken cancellationToken)
    {
        var linkedInOtherCash = await dbContext.CashTransactions
            .AnyAsync(x => x.FinanceMovementId == financeMovementId && x.Id != transactionId, cancellationToken);
        var linkedInOtherBank = await dbContext.BankTransactions
            .AnyAsync(x => x.FinanceMovementId == financeMovementId && x.Id != transactionId, cancellationToken);

        if (linkedInOtherCash || linkedInOtherBank)
        {
            return;
        }

        var movement = await dbContext.FinanceMovements.FirstOrDefaultAsync(x => x.Id == financeMovementId, cancellationToken);
        if (movement is null)
        {
            return;
        }

        var cari = await dbContext.CariAccounts.FirstOrDefaultAsync(x => x.Id == movement.CariAccountId, cancellationToken);
        if (cari is not null)
        {
            if (movement.Type == FinanceMovementType.Collection)
            {
                cari.CurrentBalance += movement.Amount;
            }
            else
            {
                cari.CurrentBalance -= movement.Amount;
            }
        }

        movement.MarkAsDeleted();
        movement.UpdatedAtUtc = DateTime.UtcNow;
    }

    private static decimal GetCashBalanceEffect(CashTransactionType type, decimal amount)
        => type == CashTransactionType.Collection || type == CashTransactionType.TransferIn
            ? amount
            : -amount;

    private static decimal GetBankBalanceEffect(BankTransactionType type, decimal amount)
        => type == BankTransactionType.Collection || type == BankTransactionType.TransferIn
            ? amount
            : -amount;

    private static string NormalizeCurrency(string? currency)
        => string.IsNullOrWhiteSpace(currency)
            ? "TRY"
            : currency.Trim().ToUpperInvariant();

    private static string NormalizeIban(string? iban)
        => string.IsNullOrWhiteSpace(iban)
            ? string.Empty
            : iban.Replace(" ", string.Empty).Trim().ToUpperInvariant();
}




