using System.Data;
using ERP.API.Common;
using ERP.Domain.Entities;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/hr-assets/assets")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class AssetCustodiesController(ErpDbContext db) : ControllerBase
{
    public sealed record AssignRequest(Guid FixedAssetId, Guid EmployeeId, string? SerialNo);
    public sealed record StatusRequest(string Status);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken token)
    {
        var records = await Details().AsNoTracking().OrderByDescending(x => x.CreatedAtUtc).ToListAsync(token);
        return Ok(records.Select(Map));
    }

    [HttpPost]
    public async Task<IActionResult> Assign(AssignRequest request, CancellationToken token)
    {
        var serial = request.SerialNo?.Trim() ?? string.Empty;
        if (serial.Length > 100) return BadRequest("Seri numarası en fazla 100 karakter olabilir.");
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var asset = await db.FixedAssets.SingleOrDefaultAsync(a => a.Id == request.FixedAssetId, token);
        var employee = await db.Employees.SingleOrDefaultAsync(e => e.Id == request.EmployeeId && e.Status == "Active", token);
        if (asset is null || employee is null) return BadRequest("Bir sabit kıymet ve aktif personel seçin.");
        if (await db.AssetCustodies.AnyAsync(x => x.FixedAssetId == asset.Id && x.ReturnedAtUtc == null, token))
            return Conflict("Demirbaşın açık bir zimmeti var.");
        var record = new AssetCustody { FixedAsset = asset, Employee = employee, SerialNo = serial };
        db.AssetCustodies.Add(record);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return StatusCode(StatusCodes.Status201Created, Map(record));
    }

    [HttpPatch("{id:guid}/status")]
    public async Task<IActionResult> Return(Guid id, StatusRequest request, CancellationToken token)
    {
        if (request.Status != "Returned") return BadRequest("Açık zimmet için iade durumu seçilmelidir.");
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var record = await Details().SingleOrDefaultAsync(x => x.Id == id, token);
        if (record is null) return NotFound();
        if (!record.ReturnedAtUtc.HasValue)
        {
            record.ReturnedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(token);
        }
        await transaction.CommitAsync(token);
        return Ok(Map(record));
    }

    private IQueryable<AssetCustody> Details() => db.AssetCustodies.Include(x => x.FixedAsset).Include(x => x.Employee);

    private static object Map(AssetCustody record) => new
    {
        record.Id, record.FixedAssetId, record.EmployeeId, record.SerialNo, record.ReturnedAtUtc,
        assetCode = $"ZM-{record.Id:N}", assetName = record.FixedAsset.Name, record.FixedAsset.Category,
        assignedTo = record.Employee.FullName, assignedDate = DateOnly.FromDateTime(record.CreatedAtUtc),
        status = record.ReturnedAtUtc.HasValue ? "Returned" : "Assigned"
    };
}
