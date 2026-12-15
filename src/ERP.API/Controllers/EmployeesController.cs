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
        if (!Valid(request, code))
            return BadRequest("Sicil numarası, ad soyad ve kart alanlarını kontrol edin.");
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var branch = await db.Branches.SingleOrDefaultAsync(b => b.Id == request.BranchId, token);
        if (branch is null) return BadRequest("Geçerli bir şube seçin.");
        if (await db.Employees.AnyAsync(e => e.EmployeeCode == code, token)) return Conflict("Sicil numarası kullanılıyor.");
        var employee = new Employee();
        Apply(employee, request, code, branch);
        db.Employees.Add(employee);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return StatusCode(StatusCodes.Status201Created, Map(employee));
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, EmployeeRequest request, CancellationToken token)
    {
        var code = request.EmployeeCode.Trim().ToUpperInvariant();
        if (!Valid(request, code)) return BadRequest("Sicil numarası, ad soyad ve kart alanlarını kontrol edin.");
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var employee = await db.Employees.SingleOrDefaultAsync(e => e.Id == id, token);
        if (employee is null) return NotFound();
        var branch = await db.Branches.SingleOrDefaultAsync(b => b.Id == request.BranchId, token);
        if (branch is null) return BadRequest("Geçerli bir şube seçin.");
        if (await db.Employees.AnyAsync(e => e.Id != id && e.EmployeeCode == code, token))
            return Conflict("Sicil numarası kullanılıyor.");
        Apply(employee, request, code, branch);
        employee.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Ok(Map(employee));
    }

    private static bool Valid(EmployeeRequest request, string code) =>
        code.Length is > 0 and <= 30 && request.FullName.Trim().Length is > 0 and <= 150 &&
        request.Department.Trim().Length <= 100 && request.Title.Trim().Length <= 100 && request.Phone.Trim().Length <= 30;

    private static void Apply(Employee employee, EmployeeRequest request, string code, Branch branch)
    {
        employee.EmployeeCode = code;
        employee.FullName = request.FullName.Trim();
        employee.Branch = branch;
        employee.Department = request.Department.Trim();
        employee.Title = request.Title.Trim();
        employee.Phone = request.Phone.Trim();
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
