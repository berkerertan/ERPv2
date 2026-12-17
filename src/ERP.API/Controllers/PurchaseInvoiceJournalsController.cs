using System.Data;
using ERP.API.Common;
using ERP.Domain.Constants;
using ERP.Domain.Entities;
using ERP.Domain.Enums;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/invoices/{id:guid}/purchase-journal")]
[RequirePolicy("TierUserOrAdmin")]
[RequireSubscriptionFeature(SubscriptionFeatures.Invoices)]
public sealed class PurchaseInvoiceJournalsController(ErpDbContext db) : ControllerBase
{
    public sealed record JournalRequest(Guid PurchaseAccountId, Guid PayableAccountId, Guid? VatAccountId);

    [HttpPost]
    public async Task<ActionResult<Guid>> Create(Guid id, JournalRequest request, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        try
        {
            var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.Id == id, token);
            if (invoice is null) return NotFound();
            if (invoice.InvoiceCategory != InvoiceCategory.Alis || invoice.Status != InvoiceStatus.Approved ||
                !string.Equals(invoice.Currency, "TRY", StringComparison.OrdinalIgnoreCase))
                return Conflict("Fiş oluşturmak için kesinleşmiş, TL cinsinden bir alış faturası seçin.");

            var net = invoice.GrandTotal - invoice.TaxTotal;
            if (net < 0 || invoice.TaxTotal < 0 || invoice.GrandTotal <= 0 ||
                net != invoice.Subtotal - invoice.DiscountTotal)
                return Conflict("Fatura tutarlarından dengeli bir alış fişi oluşturulamadı.");

            var lines = new List<JournalEntryLine>();
            if (net > 0) lines.Add(new JournalEntryLine { ChartOfAccountId = request.PurchaseAccountId, Debit = net });
            if (invoice.TaxTotal > 0)
            {
                if (request.VatAccountId is not Guid vatAccountId) return BadRequest("KDV hesabı seçin.");
                lines.Add(new JournalEntryLine { ChartOfAccountId = vatAccountId, Debit = invoice.TaxTotal });
            }
            lines.Add(new JournalEntryLine { ChartOfAccountId = request.PayableAccountId, Credit = invoice.GrandTotal });
            var accountIds = lines.Select(line => line.ChartOfAccountId).Distinct().ToArray();
            if (accountIds.Length != lines.Count || accountIds.Contains(Guid.Empty))
                return BadRequest("Alış, KDV ve tedarikçi borcu için farklı hesaplar seçin.");

            if (invoice.PurchaseJournalEntryId is Guid linkedId)
            {
                var linked = await db.JournalEntries.AsNoTracking().Include(entry => entry.Lines)
                    .SingleOrDefaultAsync(entry => entry.Id == linkedId && entry.TenantAccountId == invoice.TenantAccountId, token);
                if (linked is not null && linked.Lines.Count == lines.Count && lines.All(line => linked.Lines.Any(prior =>
                    prior.ChartOfAccountId == line.ChartOfAccountId && prior.Debit == line.Debit && prior.Credit == line.Credit)))
                    return Ok(linkedId);
                return Conflict("Bu fatura için muhasebe fişi zaten oluşturulmuş.");
            }

            var accounts = await db.ChartOfAccounts.Where(account => account.TenantAccountId == invoice.TenantAccountId &&
                account.IsActive && accountIds.Contains(account.Id)).ToDictionaryAsync(account => account.Id, token);
            if (accounts.Count != accountIds.Length || accounts[request.PayableAccountId].Type != AccountType.Liability ||
                (net > 0 && accounts[request.PurchaseAccountId].Type is not (AccountType.Asset or AccountType.Expense)) ||
                (invoice.TaxTotal > 0 && accounts[request.VatAccountId!.Value].Type != AccountType.Asset))
                return BadRequest("Aktif hesap planından uygun alış, KDV ve borç hesaplarını seçin.");

            foreach (var line in lines) line.TenantAccountId = invoice.TenantAccountId;
            var entry = new JournalEntry
            {
                TenantAccountId = invoice.TenantAccountId,
                VoucherNo = $"ALF-{invoice.Id:N}"[..30],
                EntryDateUtc = invoice.IssueDateUtc,
                Description = $"{invoice.InvoiceNumber} numaralı alış faturası",
                Lines = lines
            };
            db.JournalEntries.Add(entry);
            invoice.PurchaseJournalEntryId = entry.Id;
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return Ok(entry.Id);
        }
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 })
        {
            return Conflict("Fatura aynı anda güncellendi. Fiş oluşturmayı yeniden deneyin.");
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }
}
