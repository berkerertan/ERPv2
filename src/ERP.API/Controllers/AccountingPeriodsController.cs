using System.Data;
using System.Security.Claims;
using ERP.API.Common;
using ERP.Application.Abstractions.Auditing;
using ERP.Application.Abstractions.Security;
using ERP.Domain.Entities;
using ERP.Domain.Enums;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/accounting/periods")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class AccountingPeriodsController(ErpDbContext db, ICurrentTenantService currentTenant, IBusinessActivityService activity) : ControllerBase
{
    public sealed record PeriodDto(int Year, int Month, bool IsClosed, DateTime ChangedAtUtc, string? ChangedByUserName, string Reason);
    public sealed record ChangePeriodRequest(bool IsClosed, string Reason);
    public sealed record PendingJournal(Guid Id, string VoucherNo, DateTime EntryDateUtc, string? Description);
    public sealed record PendingInvoice(Guid Id, string InvoiceNumber, string SupplierName, InvoiceType InvoiceType,
        DateTime IssueDateUtc, decimal GrandTotal, string Currency, JournalEntryStatus? JournalStatus);
    public sealed record PeriodChecklist(int DraftJournalCount, int PendingInvoiceCount,
        IReadOnlyList<PendingJournal> DraftJournals, IReadOnlyList<PendingInvoice> PendingInvoices);

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<PeriodDto>>> Get(CancellationToken token)
    {
        if (currentTenant.TenantId is not Guid tenantId) return Forbid();
        return Ok(await db.AccountingMonthLocks.AsNoTracking().Where(period => period.TenantAccountId == tenantId)
            .OrderByDescending(period => period.Year).ThenByDescending(period => period.Month)
            .Select(period => new PeriodDto(period.Year, period.Month, period.IsClosed, period.ChangedAtUtc, period.ChangedByUserName, period.Reason))
            .ToListAsync(token));
    }

    [HttpGet("{year:int}/{month:int}/checklist")]
    public async Task<ActionResult<PeriodChecklist>> GetChecklist(int year, int month, CancellationToken token)
    {
        if (currentTenant.TenantId is not Guid tenantId) return Forbid();
        if (year is < 1 or > 9999 || month is < 1 or > 12) return BadRequest("Geçerli bir ay seçin.");

        var start = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime? end = year == 9999 && month == 12 ? null : start.AddMonths(1);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var drafts = db.JournalEntries.AsNoTracking().Where(entry => entry.TenantAccountId == tenantId &&
            entry.Status == JournalEntryStatus.Draft && entry.EntryDateUtc >= start &&
            (!end.HasValue || entry.EntryDateUtc < end.Value));
        var pendingInvoices = from invoice in db.Invoices.AsNoTracking()
                              join journal in db.JournalEntries.AsNoTracking() on invoice.PurchaseJournalEntryId equals (Guid?)journal.Id into journals
                              from journal in journals.DefaultIfEmpty()
                              where invoice.TenantAccountId == tenantId &&
                                  invoice.InvoiceCategory == InvoiceCategory.Alis && invoice.Status == InvoiceStatus.Approved &&
                                  invoice.IssueDateUtc >= start && (!end.HasValue || invoice.IssueDateUtc < end.Value) &&
                                  (journal == null || journal.Status != JournalEntryStatus.Posted || journal.TenantAccountId != tenantId)
                              select new
                              {
                                  invoice.Id, invoice.InvoiceNumber, invoice.CariAccountName, invoice.InvoiceType,
                                  invoice.IssueDateUtc, invoice.GrandTotal, invoice.Currency,
                                  JournalStatus = journal != null && journal.TenantAccountId == tenantId
                                      ? (JournalEntryStatus?)journal.Status : null
                              };

        var draftCount = await drafts.CountAsync(token);
        var invoiceCount = await pendingInvoices.CountAsync(token);
        var draftRows = await drafts.OrderBy(entry => entry.EntryDateUtc).ThenBy(entry => entry.Id).Take(50)
            .Select(entry => new PendingJournal(entry.Id, entry.VoucherNo, entry.EntryDateUtc, entry.Description)).ToListAsync(token);
        var invoiceRows = await pendingInvoices.OrderBy(invoice => invoice.IssueDateUtc).ThenBy(invoice => invoice.Id).Take(50)
            .Select(invoice => new PendingInvoice(invoice.Id, invoice.InvoiceNumber, invoice.CariAccountName, invoice.InvoiceType,
                invoice.IssueDateUtc, invoice.GrandTotal, invoice.Currency, invoice.JournalStatus)).ToListAsync(token);
        await transaction.CommitAsync(token);
        return Ok(new PeriodChecklist(draftCount, invoiceCount, draftRows, invoiceRows));
    }

    [HttpPut("{year:int}/{month:int}")]
    public async Task<IActionResult> Change(int year, int month, ChangePeriodRequest request, CancellationToken token)
    {
        if (currentTenant.TenantId is not Guid tenantId) return Forbid();
        var reason = request.Reason?.Trim();
        if (year is < 1 or > 9999 || month is < 1 or > 12 || string.IsNullOrEmpty(reason) || reason.Length > 350)
            return BadRequest("Geçerli bir ay ve en fazla 350 karakterlik gerekçe girin.");
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        try
        {
            var period = await db.AccountingMonthLocks.SingleOrDefaultAsync(row =>
                row.TenantAccountId == tenantId && row.Year == year && row.Month == month, token);
            if (period is null && !request.IsClosed) return NoContent();
            if (period?.IsClosed == request.IsClosed) return NoContent();
            if (period is null)
            {
                period = new AccountingMonthLock { TenantAccountId = tenantId, Year = year, Month = month };
                db.AccountingMonthLocks.Add(period);
            }

            period.IsClosed = request.IsClosed;
            period.Reason = reason;
            period.ChangedAtUtc = DateTime.UtcNow;
            var name = User.Identity?.Name;
            period.ChangedByUserName = name is { Length: > 100 } ? name[..100] : name;
            var userId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? (Guid?)id : null;
            await activity.LogAsync(new BusinessActivityLogEntry(tenantId, userId, name,
                request.IsClosed ? "CLOSE" : "REOPEN", $"/accounting/periods/{year}/{month}",
                $"{year:D4}-{month:D2} muhasebe dönemi {(request.IsClosed ? "kapatıldı" : "açıldı")}. Gerekçe: {reason}"), token);
            await transaction.CommitAsync(token);
            return NoContent();
        }
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 })
        {
            return Conflict("Dönem aynı anda değiştirildi. İşlemi yeniden deneyin.");
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }
}
