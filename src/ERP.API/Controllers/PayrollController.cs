using System.Data;
using ERP.API.Common;
using ERP.Domain.Entities;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/payroll")]
[RequirePayrollPermission]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PayrollController(ErpDbContext db) : ControllerBase
{
    public sealed record PayrollRequest(DateOnly Period, decimal GrossAmount, decimal Deductions);

    [HttpGet("access")]
    public IActionResult Access() => NoContent();

    [HttpGet("employees/{employeeId:guid}")]
    public async Task<IActionResult> List(Guid employeeId, CancellationToken token)
    {
        if (!await db.Employees.AnyAsync(e => e.Id == employeeId, token)) return NotFound();
        var records = await db.PayrollRecords.AsNoTracking().Where(r => r.EmployeeId == employeeId)
            .OrderByDescending(r => r.Period).ToListAsync(token);
        return Ok(records.Select(Map));
    }

    [HttpPut("employees/{employeeId:guid}")]
    public async Task<IActionResult> Save(Guid employeeId, PayrollRequest request, CancellationToken token)
    {
        if (request.Period == default || request.Period.Day != 1 || request.GrossAmount <= 0 ||
            request.GrossAmount > 9999999999999999.99m || request.Deductions < 0 || request.Deductions > request.GrossAmount ||
            decimal.Round(request.GrossAmount, 2) != request.GrossAmount || decimal.Round(request.Deductions, 2) != request.Deductions)
            return BadRequest("Bordro ayı, brüt tutar ve kesintiyi kontrol edin.");
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        if (!await db.Employees.AnyAsync(e => e.Id == employeeId, token)) return NotFound();
        var record = await db.PayrollRecords.SingleOrDefaultAsync(r => r.EmployeeId == employeeId && r.Period == request.Period, token);
        if (record is null)
        {
            record = new PayrollRecord { EmployeeId = employeeId, Period = request.Period };
            db.PayrollRecords.Add(record);
        }
        else if (record.GrossAmount == request.GrossAmount && record.Deductions == request.Deductions)
        {
            return Ok(Map(record));
        }
        else
        {
            record.UpdatedAtUtc = DateTime.UtcNow;
        }
        record.GrossAmount = request.GrossAmount;
        record.Deductions = request.Deductions;
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Ok(Map(record));
    }

    private static object Map(PayrollRecord record) => new
    {
        record.Id, record.Period, record.GrossAmount, record.Deductions,
        netAmount = record.GrossAmount - record.Deductions
    };
}
