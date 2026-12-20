using System.Data;
using System.Security.Claims;
using ERP.API.Common;
using ERP.Application.Abstractions.Auditing;
using ERP.Application.Abstractions.Security;
using ERP.Domain.Entities;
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

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<PeriodDto>>> Get(CancellationToken token)
    {
        if (currentTenant.TenantId is not Guid tenantId) return Forbid();
        return Ok(await db.AccountingMonthLocks.AsNoTracking().Where(period => period.TenantAccountId == tenantId)
            .OrderByDescending(period => period.Year).ThenByDescending(period => period.Month)
            .Select(period => new PeriodDto(period.Year, period.Month, period.IsClosed, period.ChangedAtUtc, period.ChangedByUserName, period.Reason))
            .ToListAsync(token));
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
