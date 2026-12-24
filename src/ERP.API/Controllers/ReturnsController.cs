using ERP.API.Common;
using ERP.API.Contracts.Returns;
using ERP.Domain.Entities;
using ERP.Domain.Enums;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/returns")]
[RequirePolicy("TierUserOrAdmin")]
public sealed class ReturnsController(ErpDbContext dbContext) : ControllerBase
{
    public sealed record Receipt(Guid RequestId, decimal Quantity);

    [HttpPost("from-shipment-line/{lineId:guid}")]
    public async Task<IActionResult> Receive(Guid lineId, Receipt request, CancellationToken token)
    {
        if (request.RequestId == Guid.Empty || request.Quantity <= 0 || decimal.Round(request.Quantity, 3) != request.Quantity)
            return BadRequest("Geçerli bir iade miktarı ve işlem kimliği girin.");

        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        await dbContext.WaybillItems.Where(i => i.Id == lineId)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.Quantity, i => i.Quantity), token);
        var line = await dbContext.WaybillItems.SingleOrDefaultAsync(i => i.Id == lineId && i.SalesOrderItemId != null, token);
        if (line is null) return NotFound();
        var shipment = await dbContext.Waybills.SingleOrDefaultAsync(w => w.Id == line.WaybillId, token);
        if (shipment is null) return NotFound();
        if (shipment.Status != WaybillStatus.Delivered) return Conflict("Teslim edilmiş irsaliyeler iade alınabilir.");

        var existing = await dbContext.Returns.Include(r => r.Items).SingleOrDefaultAsync(r => r.Id == request.RequestId, token);
        if (existing is not null)
        {
            if (existing.Items.Count == 1 && existing.Items.Any(i => i.WaybillItemId == lineId && i.Quantity == request.Quantity))
                return Ok(existing.Id);
            return Conflict("İşlem kimliği başka bir iade için kullanılmış.");
        }

        var quantities = await dbContext.ReturnItems.Where(i => i.WaybillItemId == lineId).Select(i => i.Quantity).ToListAsync(token);
        if (request.Quantity > line.Quantity - quantities.Sum())
            return Conflict("İade miktarı teslim edilen ve henüz iade alınmamış miktarı aşıyor.");

        StockMovement? source = null;
        if (line.SourceMovementId is Guid sourceId)
        {
            source = await dbContext.StockMovements.AsNoTracking().SingleOrDefaultAsync(m => m.Id == sourceId &&
                m.SalesOrderItemId == line.SalesOrderItemId && m.WarehouseId == shipment.WarehouseId &&
                m.ProductId == line.ProductId && m.TenantAccountId == shipment.TenantAccountId, token);
            if (source is null) return Conflict("Sevkiyatın stok çıkışı bulunamadı.");
            if (source.StockLotId.HasValue)
            {
                var shelf = await dbContext.WarehouseLotBalances.SingleOrDefaultAsync(b =>
                    b.StockLotId == source.StockLotId && b.WarehouseLocationId == source.WarehouseLocationId &&
                    b.TenantAccountId == shipment.TenantAccountId, token);
                if (shelf is null) return Conflict("İade için kaynak raf ve lot bulunamadı.");
                shelf.Quantity += request.Quantity;
                shelf.UpdatedAtUtc = DateTime.UtcNow;
            }
        }
        var account = await dbContext.CariAccounts.SingleOrDefaultAsync(c => c.Id == shipment.CariAccountId, token);
        if (account is null) return Conflict("İrsaliyenin cari hesabı bulunamadı.");
        var receipt = new Return
        {
            Id = request.RequestId,
            ReturnNo = $"RT-{request.RequestId:N}",
            Type = ReturnType.Sales,
            WarehouseId = shipment.WarehouseId,
            CariAccountId = account.Id,
            Status = ReturnStatus.Approved,
            BalancePosted = true,
            Items = [new ReturnItem
            {
                WaybillItemId = line.Id, ProductId = line.ProductId, Quantity = request.Quantity, UnitPrice = line.UnitPrice
            }]
        };
        dbContext.Returns.Add(receipt);
        dbContext.StockMovements.Add(new StockMovement
        {
            ReturnItemId = receipt.Items.Single().Id,
            WarehouseLocationId = source?.WarehouseLocationId, StockLotId = source?.StockLotId,
            WarehouseId = receipt.WarehouseId, ProductId = line.ProductId, Quantity = request.Quantity,
            UnitPrice = line.UnitPrice, Type = StockMovementType.In, Reason = StockMovementReason.ReturnIn,
            ReferenceNo = receipt.ReturnNo, MovementDateUtc = receipt.ReturnDateUtc
        });
        account.CurrentBalance -= decimal.Round(request.Quantity * line.UnitPrice, 2);
        await dbContext.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Created($"/api/returns/{receipt.Id}", receipt.Id);
    }

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<ReturnListDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ReturnListDto>>> GetReturns(
        [FromQuery] string? q,
        [FromQuery] ReturnStatus? status,
        [FromQuery] ReturnType? type,
        CancellationToken cancellationToken)
    {
        var query = dbContext.Returns.AsNoTracking().Include(x => x.Items).AsQueryable();

        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim().ToLowerInvariant();
            query = query.Where(x => x.ReturnNo.ToLower().Contains(term));
        }
        if (status.HasValue) query = query.Where(x => x.Status == status.Value);
        if (type.HasValue) query = query.Where(x => x.Type == type.Value);

        var rows = await query.OrderByDescending(x => x.CreatedAtUtc).ToListAsync(cancellationToken);

        var cariIds = rows.Select(x => x.CariAccountId).Distinct().ToList();
        var cariMap = await dbContext.CariAccounts.AsNoTracking()
            .Where(x => cariIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);

        var result = rows.Select(x =>
        {
            var items = x.Items.Where(i => !i.IsDeleted).ToList();
            var total = items.Sum(i => i.Quantity * i.UnitPrice);
            return new ReturnListDto(
                x.Id, x.ReturnNo, x.Type,
                x.CariAccountId, cariMap.GetValueOrDefault(x.CariAccountId, ""),
                x.Status, x.ReturnDateUtc, items.Count, total, x.CreatedAtUtc, x.BalancePosted);
        }).ToList();

        return Ok(result);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(ReturnDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<ReturnDto>> GetReturnById(Guid id, CancellationToken cancellationToken)
    {
        var row = await dbContext.Returns.AsNoTracking()
            .Include(x => x.Items)
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null) return NotFound();

        return Ok(await MapToDto(row, cancellationToken));
    }

    [HttpPost]
    [ProducesResponseType(typeof(Guid), StatusCodes.Status201Created)]
    public async Task<ActionResult<Guid>> CreateReturn([FromBody] CreateReturnRequest request, CancellationToken cancellationToken)
    {
        if (request.Items.Count == 0) return BadRequest("At least one item is required.");
        if (!Enum.IsDefined(request.Type) || request.Items.Any(item => item.Quantity <= 0 || item.Quantity > 999999999999999.999m ||
            decimal.Round(item.Quantity, 3) != item.Quantity || item.UnitPrice < 0 || item.UnitPrice > 9999999999999999.99m ||
            decimal.Round(item.UnitPrice, 2) != item.UnitPrice || item.UnitPrice > 0 && item.Quantity > 9999999999999999.99m / item.UnitPrice) ||
            request.Items.Sum(item => item.Quantity * item.UnitPrice) > 9999999999999999.99m)
            return BadRequest("İade türü, miktarı veya birim fiyatı geçersiz.");
        var account = await dbContext.CariAccounts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.CariAccountId, cancellationToken);
        if (account is null) return NotFound("Cari hesap bulunamadı.");
        if (request.Type == ReturnType.Sales && account.Type == CariType.Supplier ||
            request.Type == ReturnType.Purchase && account.Type == CariType.BuyerBch)
            return Conflict("İade türü cari hesapla uyumlu değil.");
        if (!await dbContext.Warehouses.AnyAsync(x => x.Id == request.WarehouseId && x.TenantAccountId == account.TenantAccountId, cancellationToken))
            return NotFound("Depo bulunamadı.");
        var productIds = request.Items.Select(item => item.ProductId).Distinct().ToList();
        if (await dbContext.Products.CountAsync(x => productIds.Contains(x.Id) && x.TenantAccountId == account.TenantAccountId, cancellationToken) != productIds.Count)
            return NotFound("İade ürünlerinden biri bulunamadı.");
        var returnNo = $"RT-{Guid.NewGuid():N}";

        var row = new Return
        {
            ReturnNo = returnNo,
            Type = request.Type,
            CariAccountId = request.CariAccountId,
            WarehouseId = request.WarehouseId,
            Status = ReturnStatus.Pending,
            ReturnDateUtc = DateTime.UtcNow,
            Reason = request.Reason?.Trim()
        };

        foreach (var item in request.Items)
        {
            row.Items.Add(new ReturnItem
            {
                ReturnId = row.Id,
                ProductId = item.ProductId,
                Quantity = item.Quantity,
                UnitPrice = item.UnitPrice
            });
        }

        dbContext.Returns.Add(row);
        await dbContext.SaveChangesAsync(cancellationToken);
        return Created($"/api/returns/{row.Id}", row.Id);
    }

    [HttpPost("{id:guid}/approve")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Approve(Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var row = await dbContext.Returns.Include(x => x.Items).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null) return NotFound();
        if (row.Status == ReturnStatus.Approved && row.BalancePosted) return NoContent();
        if (row.Status != ReturnStatus.Pending) return BadRequest("Only pending returns can be approved.");
        var account = await dbContext.CariAccounts.SingleOrDefaultAsync(x => x.Id == row.CariAccountId && x.TenantAccountId == row.TenantAccountId, cancellationToken);
        if (account is null) return Conflict("İade cari hesabı bulunamadı.");
        if (row.Type == ReturnType.Sales && account.Type == CariType.Supplier ||
            row.Type == ReturnType.Purchase && account.Type == CariType.BuyerBch)
            return Conflict("İade türü cari hesapla uyumlu değil.");
        if (!Enum.IsDefined(row.Type) || row.Items.Count == 0 || row.Items.Any(item => item.Quantity <= 0 || decimal.Round(item.Quantity, 3) != item.Quantity ||
            item.UnitPrice < 0 || item.UnitPrice > 0 && item.Quantity > 9999999999999999.99m / item.UnitPrice) ||
            row.Items.Sum(item => item.Quantity * item.UnitPrice) > 9999999999999999.99m)
            return Conflict("İade kalemleri geçersiz.");
        if (!await dbContext.Warehouses.AnyAsync(x => x.Id == row.WarehouseId && x.TenantAccountId == row.TenantAccountId, cancellationToken))
            return Conflict("İade deposu bulunamadı.");
        var productIds = row.Items.Select(item => item.ProductId).Distinct().ToList();
        if (await dbContext.Products.CountAsync(x => productIds.Contains(x.Id) && x.TenantAccountId == row.TenantAccountId, cancellationToken) != productIds.Count)
            return Conflict("İade ürünlerinden biri bulunamadı.");
        if (row.Type == ReturnType.Purchase)
        {
            var balances = await dbContext.StockMovements.AsNoTracking()
                .Where(move => move.TenantAccountId == row.TenantAccountId && move.WarehouseId == row.WarehouseId && productIds.Contains(move.ProductId))
                .GroupBy(move => move.ProductId)
                .Select(group => new { ProductId = group.Key, Balance = group.Sum(move => move.Type == StockMovementType.In ? move.Quantity : -move.Quantity) })
                .ToDictionaryAsync(result => result.ProductId, result => result.Balance, cancellationToken);
            if (row.Items.GroupBy(item => item.ProductId).Any(group => group.Sum(item => item.Quantity) > balances.GetValueOrDefault(group.Key)))
                return Conflict("Alış iadesi için yeterli stok yok.");
        }
        var now = DateTime.UtcNow;
        var salesReturn = row.Type == ReturnType.Sales;
        dbContext.StockMovements.AddRange(row.Items.Select(item => new StockMovement
        {
            WarehouseId = row.WarehouseId, ProductId = item.ProductId, Quantity = item.Quantity, UnitPrice = item.UnitPrice,
            Type = salesReturn ? StockMovementType.In : StockMovementType.Out,
            Reason = salesReturn ? StockMovementReason.ReturnIn : StockMovementReason.ReturnOut,
            ReferenceNo = row.ReturnNo, MovementDateUtc = now
        }));
        var total = decimal.Round(row.Items.Sum(item => item.Quantity * item.UnitPrice), 2, MidpointRounding.AwayFromZero);
        account.CurrentBalance += salesReturn ? -total : total;
        row.Status = ReturnStatus.Approved;
        row.BalancePosted = true;
        row.UpdatedAtUtc = now;
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpPost("{id:guid}/reject")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Reject(Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var row = await dbContext.Returns.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null) return NotFound();
        if (row.Status != ReturnStatus.Pending) return BadRequest("Only pending returns can be rejected.");

        row.Status = ReturnStatus.Rejected;
        row.UpdatedAtUtc = DateTime.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> DeleteReturn(Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var row = await dbContext.Returns.Include(x => x.Items).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null) return NotFound();
        if (row.Status == ReturnStatus.Approved) return Conflict("Approved returns cannot be deleted.");

        foreach (var item in row.Items) item.MarkAsDeleted();
        row.MarkAsDeleted();
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    private async Task<ReturnDto> MapToDto(Return x, CancellationToken cancellationToken)
    {
        var cari = await dbContext.CariAccounts.AsNoTracking().FirstOrDefaultAsync(c => c.Id == x.CariAccountId, cancellationToken);
        var wh = await dbContext.Warehouses.AsNoTracking().FirstOrDefaultAsync(w => w.Id == x.WarehouseId, cancellationToken);

        var productIds = x.Items.Where(i => !i.IsDeleted).Select(i => i.ProductId).ToList();
        var productMap = await dbContext.Products.AsNoTracking()
            .Where(p => productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken);

        var items = x.Items.Where(i => !i.IsDeleted).Select(i =>
            new ReturnItemDto(i.Id, i.ProductId, productMap.GetValueOrDefault(i.ProductId, ""),
                i.Quantity, i.UnitPrice, i.Quantity * i.UnitPrice)
        ).ToList();

        var total = items.Sum(i => i.LineTotal);

        return new ReturnDto(
            x.Id, x.ReturnNo, x.Type,
            x.CariAccountId, cari?.Name ?? "",
            x.WarehouseId, wh?.Name ?? "",
            x.Status, x.ReturnDateUtc, x.Reason,
            items, total, x.CreatedAtUtc, x.BalancePosted);
    }
}
