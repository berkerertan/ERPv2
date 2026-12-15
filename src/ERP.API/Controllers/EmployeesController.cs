using System.Data;
using ERP.API.Common;
using ERP.Domain.Entities;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/hr-assets/employees")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class EmployeesController(ErpDbContext db) : ControllerBase
{
    public sealed record EmployeeRequest(string EmployeeCode, string FullName, string Department, string Title, string Phone, Guid BranchId);
    public sealed record StatusRequest(string Status);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken token)
    {
        var employees = await db.Employees.AsNoTracking().Include(e => e.Branch).OrderBy(e => e.FullName).ToListAsync(token);
        return Ok(employees.Select(Map));
    }

    [HttpPost]
    public async Task<IActionResult> Create(EmployeeRequest request, CancellationToken token)
    {
        var code = request.EmployeeCode.Trim().ToUpperInvariant();
        if (code.Length is 0 or > 30 || request.FullName.Trim().Length is 0 or > 150 ||
            request.Department.Trim().Length > 100 || request.Title.Trim().Length > 100 || request.Phone.Trim().Length > 30)
            return BadRequest("Sicil numarası, ad soyad ve kart alanlarını kontrol edin.");
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var branch = await db.Branches.SingleOrDefaultAsync(b => b.Id == request.BranchId, token);
        if (branch is null) return BadRequest("Geçerli bir şube seçin.");
        if (await db.Employees.AnyAsync(e => e.EmployeeCode == code, token)) return Conflict("Sicil numarası kullanılıyor.");
        var employee = new Employee
        {
            EmployeeCode = code, FullName = request.FullName.Trim(), Branch = branch,
            Department = request.Department.Trim(), Title = request.Title.Trim(), Phone = request.Phone.Trim()
        };
        db.Employees.Add(employee);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return StatusCode(StatusCodes.Status201Created, Map(employee));
    }

    [HttpPatch("{id:guid}/status")]
    public async Task<IActionResult> ChangeStatus(Guid id, StatusRequest request, CancellationToken token)
    {
        if (request.Status is not ("Active" or "OnLeave" or "Inactive")) return BadRequest("Personel durumu geçersiz.");
        var employee = await db.Employees.Include(e => e.Branch).SingleOrDefaultAsync(e => e.Id == id, token);
        if (employee is null) return NotFound();
        employee.Status = request.Status;
        employee.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(token);
        return Ok(Map(employee));
    }

    private static object Map(Employee employee) => new
    {
        employee.Id, employee.EmployeeCode, employee.FullName, employee.Department, employee.Title,
        employee.Phone, employee.Status, employee.BranchId, branchName = employee.Branch.Name
    };
}
