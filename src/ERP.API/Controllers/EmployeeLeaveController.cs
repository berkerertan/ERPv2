using System.Data;
using ERP.API.Common;
using ERP.Domain.Entities;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/hr-assets/employees/{employeeId:guid}/leave")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class EmployeeLeaveController(ErpDbContext db) : ControllerBase
{
    public sealed record GrantRequest(int Year, decimal Days);
    public sealed record LeaveRequest(DateOnly StartDate, DateOnly EndDate, decimal Days);
    public sealed record DecisionRequest(string Status);

    [HttpGet]
    public async Task<IActionResult> Overview(Guid employeeId, CancellationToken token)
    {
        if (!await db.Employees.AnyAsync(e => e.Id == employeeId, token)) return NotFound();
        var entries = await Entries(employeeId, token);
        return Ok(new { balance = Balance(entries), entries = entries.OrderByDescending(e => e.CreatedAtUtc).Select(Map) });
    }

    [HttpPost("grants")]
    public async Task<IActionResult> Grant(Guid employeeId, GrantRequest request, CancellationToken token)
    {
        if (request.Year is < 1900 || request.Year > DateTime.UtcNow.Year || !ValidDays(request.Days))
            return BadRequest("Geçerli bir hak ediş yılı ve gün sayısı girin.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        if (!await db.Employees.AnyAsync(e => e.Id == employeeId, token)) return NotFound();
        var existing = await db.EmployeeLeaveEntries.SingleOrDefaultAsync(e => e.EmployeeId == employeeId && e.GrantYear == request.Year, token);
        if (existing is not null)
            return existing.Days == request.Days ? Ok(Map(existing)) : Conflict("Bu yıl için hak ediş zaten kayıtlı.");
        var entry = new EmployeeLeaveEntry { EmployeeId = employeeId, GrantYear = request.Year, Days = request.Days, Status = "Granted" };
        db.EmployeeLeaveEntries.Add(entry);
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        return StatusCode(StatusCodes.Status201Created, Map(entry));
    }

    [HttpPost("requests")]
    public async Task<IActionResult> RequestLeave(Guid employeeId, LeaveRequest request, CancellationToken token)
    {
        if (request.StartDate == default || request.EndDate < request.StartDate || !ValidDays(request.Days) ||
            request.Days > request.EndDate.DayNumber - request.StartDate.DayNumber + 1)
            return BadRequest("İzin tarihlerini ve kullanılacak gün sayısını kontrol edin.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        if (!await db.Employees.AnyAsync(e => e.Id == employeeId && e.Status != "Inactive", token)) return NotFound();
        if ((await Entries(employeeId, token)).Any(e => e.Status is "Pending" or "Approved" &&
            e.StartDate <= request.EndDate && e.EndDate >= request.StartDate))
            return Conflict("Seçilen tarihler mevcut bir izinle çakışıyor.");
        var entry = new EmployeeLeaveEntry
        {
            EmployeeId = employeeId, StartDate = request.StartDate, EndDate = request.EndDate, Days = request.Days
        };
        db.EmployeeLeaveEntries.Add(entry);
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        return StatusCode(StatusCodes.Status201Created, Map(entry));
    }

    [HttpPatch("requests/{id:guid}")]
    public async Task<IActionResult> Decide(Guid employeeId, Guid id, DecisionRequest request, CancellationToken token)
    {
        if (request.Status is not ("Approved" or "Rejected" or "Cancelled")) return BadRequest("Onay, ret veya iptal seçin.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var entries = await Entries(employeeId, token);
        var entry = entries.SingleOrDefault(e => e.Id == id && e.GrantYear == null);
        if (entry is null) return NotFound();
        if (entry.Status == request.Status) return Ok(Map(entry));
        if (entry.Status != "Pending" && (entry.Status != "Approved" || request.Status != "Cancelled"))
            return Conflict("Talep bu duruma geçirilemez.");
        if (request.Status == "Approved" && entry.Days > Balance(entries)) return Conflict("İzin bakiyesi yetersiz.");
        entry.Status = request.Status;
        entry.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        return Ok(Map(entry));
    }

    private Task<List<EmployeeLeaveEntry>> Entries(Guid employeeId, CancellationToken token) =>
        db.EmployeeLeaveEntries.Where(e => e.EmployeeId == employeeId).ToListAsync(token);

    private static bool ValidDays(decimal days) => days is > 0 and <= 366 && decimal.Round(days, 2) == days;

    private static decimal Balance(IEnumerable<EmployeeLeaveEntry> entries) =>
        entries.Sum(e => e.Status == "Granted" ? e.Days : e.Status == "Approved" ? -e.Days : 0m);

    private static object Map(EmployeeLeaveEntry entry) => new
    {
        entry.Id, entry.GrantYear, entry.StartDate, entry.EndDate, entry.Days, entry.Status, entry.CreatedAtUtc
    };
}
