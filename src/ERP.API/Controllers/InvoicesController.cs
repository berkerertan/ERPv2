using ERP.API.Common;
using ERP.Application.Features.FinanceMovements;
using ERP.API.Contracts.Invoices;
using ERP.Application.Abstractions.Auditing;
using ERP.Domain.Entities;
using ERP.Domain.Constants;
using ERP.Domain.Enums;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data;
using System.Security.Claims;
using System.Text;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/invoices")]
[RequirePolicy("TierUserOrAdmin")]
[RequireSubscriptionFeature(SubscriptionFeatures.Invoices)]
public sealed class InvoicesController(ErpDbContext dbContext, IBusinessActivityService activity) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<InvoiceDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<InvoiceDto>>> GetAll(
        [FromQuery] InvoiceType? invoiceType,
        [FromQuery] InvoiceCategory? invoiceCategory,
        [FromQuery] InvoiceStatus? status,
        CancellationToken cancellationToken)
    {
        var query = ApplyFilters(dbContext.Invoices.AsNoTracking(), invoiceType, invoiceCategory, status);

        var invoices = await query
            .OrderByDescending(x => x.IssueDateUtc)
            .ThenByDescending(x => x.CreatedAtUtc)
            .Select(x => MapInvoice(x))
            .ToListAsync(cancellationToken);

        return Ok(invoices);
    }

    [HttpGet("e-fatura")]
    [ProducesResponseType(typeof(IReadOnlyList<InvoiceListItemDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<InvoiceListItemDto>>> GetEFaturaList(
        [FromQuery] InvoiceCategory? invoiceCategory,
        [FromQuery] InvoiceStatus? status,
        CancellationToken cancellationToken)
    {
        var query = ApplyFilters(dbContext.Invoices.AsNoTracking(), InvoiceType.EFatura, invoiceCategory, status);
        var invoices = await query
            .OrderByDescending(x => x.IssueDateUtc)
            .ThenByDescending(x => x.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        return Ok(invoices.Select(MapListItem).ToList());
    }

    [HttpGet("e-arsiv")]
    [ProducesResponseType(typeof(IReadOnlyList<InvoiceListItemDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<InvoiceListItemDto>>> GetEArsivList(
        [FromQuery] InvoiceCategory? invoiceCategory,
        [FromQuery] InvoiceStatus? status,
        CancellationToken cancellationToken)
    {
        var query = ApplyFilters(dbContext.Invoices.AsNoTracking(), InvoiceType.EArsiv, invoiceCategory, status);
        var invoices = await query
            .OrderByDescending(x => x.IssueDateUtc)
            .ThenByDescending(x => x.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        return Ok(invoices.Select(MapListItem).ToList());
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(InvoiceDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<InvoiceDto>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var invoice = await dbContext.Invoices
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (invoice is null)
        {
            return NotFound();
        }

        return Ok(MapInvoice(invoice));
    }

    [HttpGet("{id:guid}/detail")]
    [ProducesResponseType(typeof(InvoiceDetailDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<InvoiceDetailDto>> GetDetail(Guid id, CancellationToken cancellationToken)
    {
        var invoice = await dbContext.Invoices
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (invoice is null)
        {
            return NotFound();
        }

        var items = await dbContext.InvoiceItems
            .AsNoTracking()
            .Where(x => x.InvoiceId == id)
            .OrderBy(x => x.CreatedAtUtc)
            .Select(x => MapItem(x))
            .ToListAsync(cancellationToken);

        var isSupplierInvoice = invoice.InvoiceCategory == InvoiceCategory.Alis;
        var locallyRecorded = invoice.Status == InvoiceStatus.Approved && IsLocalPurchase(invoice) &&
            await GetLastPurchaseAction(invoice, cancellationToken) == "REGISTER";
        var canReopenPurchase = locallyRecorded && !invoice.PurchaseJournalEntryId.HasValue;
        var response = new InvoiceDetailDto(
            MapInvoice(invoice),
            items,
            isSupplierInvoice ? null : invoice.CariAccountId,
            isSupplierInvoice ? null : invoice.CariAccountName,
            isSupplierInvoice ? invoice.CariAccountId : null,
            isSupplierInvoice ? invoice.CariAccountName : null,
            canReopenPurchase,
            invoice.PurchaseJournalEntryId,
            locallyRecorded && IsLinkedTryPurchase(invoice) && !invoice.PurchasePayableReconciled);

        return Ok(response);
    }

    [HttpGet("{id:guid}/items")]
    [ProducesResponseType(typeof(IReadOnlyList<InvoiceItemDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<InvoiceItemDto>>> GetItems(Guid id, CancellationToken cancellationToken)
    {
        var exists = await dbContext.Invoices.AnyAsync(x => x.Id == id, cancellationToken);
        if (!exists)
        {
            return NotFound();
        }

        var items = await dbContext.InvoiceItems
            .AsNoTracking()
            .Where(x => x.InvoiceId == id)
            .OrderBy(x => x.CreatedAtUtc)
            .Select(x => MapItem(x))
            .ToListAsync(cancellationToken);

        return Ok(items);
    }

    [HttpGet("summary")]
    [ProducesResponseType(typeof(InvoiceSummaryDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<InvoiceSummaryDto>> GetSummary(CancellationToken cancellationToken)
    {
        var invoices = await dbContext.Invoices.AsNoTracking().ToListAsync(cancellationToken);

        var summary = new InvoiceSummaryDto(
            invoices.Count,
            invoices.Count(x => x.Status == InvoiceStatus.Draft),
            invoices.Count(x => x.Status == InvoiceStatus.Sent),
            invoices.Count(x => x.Status == InvoiceStatus.Approved),
            invoices.Count(x => x.Status == InvoiceStatus.Rejected),
            invoices.Sum(x => x.GrandTotal));

        return Ok(summary);
    }

    [HttpPost]
    [ProducesResponseType(typeof(InvoiceDto), StatusCodes.Status201Created)]
    public async Task<ActionResult<InvoiceDto>> Create([FromBody] CreateInvoiceRequest request, CancellationToken cancellationToken)
    {
        if (request.Items.Count == 0)
        {
            return BadRequest("Invoice must contain at least one item.");
        }

        var cari = await dbContext.CariAccounts.FirstOrDefaultAsync(x => x.Id == request.CariAccountId, cancellationToken);
        if (cari is null)
        {
            return BadRequest("Cari account not found.");
        }

        var products = await dbContext.Products
            .Where(x => request.Items.Select(i => i.ProductId).Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        if (products.Count != request.Items.Count)
        {
            return BadRequest("One or more products were not found.");
        }

        var invoice = new Invoice
        {
            InvoiceNumber = NormalizeInvoiceNumber(request.InvoiceNumber),
            InvoiceType = request.InvoiceType,
            InvoiceCategory = request.InvoiceCategory,
            Status = InvoiceStatus.Draft,
            CariAccountId = cari.Id,
            CariAccountName = cari.Name,
            TaxNumber = NormalizeTaxNumber(request.TaxNumber),
            IssueDateUtc = request.IssueDate,
            DueDateUtc = request.DueDate,
            Currency = string.IsNullOrWhiteSpace(request.Currency) ? "TRY" : request.Currency.Trim().ToUpperInvariant(),
            ExchangeRate = request.ExchangeRate,
            Notes = request.Notes
        };

        invoice.Items = BuildItems(invoice.Id, request.Items, products, out var subtotal, out var taxTotal, out var discountTotal, out var grandTotal);
        invoice.Subtotal = subtotal;
        invoice.TaxTotal = taxTotal;
        invoice.DiscountTotal = discountTotal;
        invoice.GrandTotal = grandTotal;

        dbContext.Invoices.Add(invoice);
        await dbContext.SaveChangesAsync(cancellationToken);

        return Created($"/api/invoices/{invoice.Id}", MapInvoice(invoice));
    }


    [HttpPost("from-sales-order/{salesOrderId:guid}")]
    [ProducesResponseType(typeof(InvoiceDto), StatusCodes.Status201Created)]
    public async Task<ActionResult<InvoiceDto>> CreateFromSalesOrder(
        Guid salesOrderId,
        [FromBody] CreateInvoiceFromOrderRequest request,
        [FromQuery] Guid? waybillId,
        CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var order = await dbContext.SalesOrders
            .Include(x => x.Items)
            .FirstOrDefaultAsync(x => x.Id == salesOrderId, cancellationToken);

        if (order is null)
        {
            return NotFound("Sales order not found.");
        }

        if (order.Status != OrderStatus.Approved)
        {
            return BadRequest("Only approved sales orders can be invoiced.");
        }

        var alreadyExists = await dbContext.Invoices.AnyAsync(x => x.SalesOrderId == salesOrderId &&
            x.Status != InvoiceStatus.Cancelled && (waybillId == null || x.WaybillId == null || x.WaybillId == waybillId), cancellationToken);
        if (alreadyExists)
        {
            return Conflict("An invoice for this sales order already exists.");
        }

        var cari = await dbContext.CariAccounts.FirstOrDefaultAsync(x => x.Id == order.CustomerCariAccountId, cancellationToken);
        if (cari is null)
        {
            return BadRequest("Customer cari account not found.");
        }

        var lines = order.Items.Select(i => (i.ProductId, i.Quantity, i.UnitPrice)).ToList();
        if (waybillId.HasValue)
        {
            var shipment = await dbContext.Waybills.Include(w => w.Items).SingleOrDefaultAsync(w => w.Id == waybillId.Value, cancellationToken);
            if (shipment is null) return NotFound();
            var orderLines = order.Items.Select(i => i.Id).ToHashSet();
            if (shipment.Status is not (WaybillStatus.Shipped or WaybillStatus.Delivered) || shipment.Items.Count == 0 ||
                shipment.Items.Any(i => !i.SalesOrderItemId.HasValue || !orderLines.Contains(i.SalesOrderItemId.Value)))
                return Conflict("Bu irsaliye siparişten faturalanamaz.");
            lines = shipment.Items.GroupBy(i => new { i.SalesOrderItemId, i.ProductId, i.UnitPrice })
                .Select(g => (g.Key.ProductId, g.Sum(i => i.Quantity), g.Key.UnitPrice)).ToList();
        }
        var productIds = lines.Select(x => x.ProductId).Distinct().ToList();
        var products = await dbContext.Products
            .Where(x => productIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        if (products.Count != productIds.Count)
        {
            return BadRequest("One or more products could not be resolved from sales order.");
        }

        var invoice = new Invoice
        {
            InvoiceNumber = NormalizeInvoiceNumber(request.InvoiceNumber),
            InvoiceType = request.InvoiceType,
            InvoiceCategory = InvoiceCategory.Satis,
            Status = InvoiceStatus.Draft,
            SalesOrderId = order.Id,
            WaybillId = waybillId,
            CariAccountId = cari.Id,
            CariAccountName = cari.Name,
            TaxNumber = NormalizeTaxNumber(request.TaxNumber),
            IssueDateUtc = request.IssueDate ?? DateTime.UtcNow,
            DueDateUtc = request.DueDate,
            Currency = string.IsNullOrWhiteSpace(request.Currency) ? "TRY" : request.Currency.Trim().ToUpperInvariant(),
            ExchangeRate = request.ExchangeRate,
            Notes = request.Notes
        };

        invoice.Items = BuildItemsFromOrder(invoice.Id, lines, products, x => x.ProductId, x => x.Quantity, x => x.UnitPrice, out var subtotal, out var taxTotal, out var discountTotal, out var grandTotal);
        invoice.Subtotal = subtotal;
        invoice.TaxTotal = taxTotal;
        invoice.DiscountTotal = discountTotal;
        invoice.GrandTotal = grandTotal;

        dbContext.Invoices.Add(invoice);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Created($"/api/invoices/{invoice.Id}", MapInvoice(invoice));
    }

    [HttpPost("from-purchase-order/{purchaseOrderId:guid}")]
    [ProducesResponseType(typeof(InvoiceDto), StatusCodes.Status201Created)]
    public async Task<ActionResult<InvoiceDto>> CreateFromPurchaseOrder(
        Guid purchaseOrderId,
        [FromBody] CreateInvoiceFromOrderRequest request,
        [FromQuery] Guid? receiptId,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(request.InvoiceType)) return BadRequest("Geçerli bir fatura tipi seçin.");
        if (request.SupplierLines is { } supplied && (!receiptId.HasValue || supplied.Count == 0 ||
            supplied.Any(line => line is null || line.OrderLineId == Guid.Empty || line.Quantity <= 0 ||
                line.UnitPrice < 0 || decimal.Round(line.Quantity, 3) != line.Quantity ||
                decimal.Round(line.UnitPrice, 2) != line.UnitPrice || line.DiscountRate is < 0 or > 100 ||
                decimal.Round(line.DiscountRate, 2) != line.DiscountRate) ||
            supplied.DistinctBy(line => line.OrderLineId).Count() != supplied.Count ||
            !string.Equals(request.Currency?.Trim(), "TRY", StringComparison.OrdinalIgnoreCase)))
            return BadRequest("Karşılaştırma için her mal kabulü kalemini geçerli miktar ve TL birim fiyatıyla bir kez girin.");
        if (request.SupplierTotals is { } totals && (request.SupplierLines is null ||
            new[] { totals.Subtotal, totals.DiscountTotal, totals.TaxTotal, totals.GrandTotal }
                .Any(amount => amount < 0 || decimal.Round(amount, 2) != amount)))
            return BadRequest("Belge toplamları için mal kabulü kalemlerini ve iki ondalığa kadar geçerli TL tutarlarını girin.");
        if (request.SupplierTotals is null && request.SupplierLines?.Any(line => line.DiscountRate > 0) == true)
            return BadRequest("İskontolu satırlar için belge toplamlarını girin.");
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var order = await dbContext.PurchaseOrders
            .Include(x => x.Items)
            .FirstOrDefaultAsync(x => x.Id == purchaseOrderId, cancellationToken);

        if (order is null)
        {
            return NotFound("Purchase order not found.");
        }

        if (order.Status != OrderStatus.Approved)
        {
            return BadRequest("Only approved purchase orders can be invoiced.");
        }

        if (!receiptId.HasValue && order.ReceiveSeparately && order.Items.Any(item => item.ReceivedQuantity < item.Quantity))
        {
            return Conflict("Siparişin tamamı teslim alındığında sipariş üzerinden fatura oluşturulabilir.");
        }

        var alreadyExists = await dbContext.Invoices.AnyAsync(x => x.PurchaseOrderId == purchaseOrderId &&
            x.TenantAccountId == order.TenantAccountId && x.Status != InvoiceStatus.Cancelled &&
            (receiptId == null || x.PurchaseReceiptId == null || x.PurchaseReceiptId == receiptId), cancellationToken);
        if (alreadyExists)
        {
            return Conflict("Sipariş veya teslimat kalemleri zaten faturalanmış.");
        }

        var cari = await dbContext.CariAccounts.FirstOrDefaultAsync(x => x.Id == order.SupplierCariAccountId, cancellationToken);
        if (cari is null)
        {
            return BadRequest("Supplier cari account not found.");
        }

        var lines = order.Items.Select(item => new { item.ProductId, item.Quantity, item.UnitPrice, DiscountRate = 0m }).ToList();
        if (receiptId.HasValue)
        {
            var itemIds = order.Items.Select(item => item.Id).ToArray();
            var moves = await dbContext.StockMovements.AsNoTracking()
                .Where(move => move.TenantAccountId == order.TenantAccountId && move.PurchaseReceiptId == receiptId &&
                    move.PurchaseOrderItemId.HasValue && itemIds.Contains(move.PurchaseOrderItemId.Value))
                .ToListAsync(cancellationToken);
            if (moves.Count == 0) return NotFound("Mal kabulü bulunamadı.");
            if (moves.Any(move => move.Type == StockMovementType.Out)) return Conflict("Geri alınan mal kabulü faturalanamaz.");
            if (request.SupplierLines is { } supplierLines)
            {
                var expected = moves.ToDictionary(move => move.PurchaseOrderItemId!.Value);
                if (supplierLines.Count != expected.Count || supplierLines.Any(line => !expected.ContainsKey(line.OrderLineId)))
                    return Conflict("Fatura kalemleri seçili mal kabulünün satırlarıyla eşleşmiyor.");

                var differences = supplierLines.Where(line =>
                        line.Quantity != expected[line.OrderLineId].Quantity ||
                        line.UnitPrice != expected[line.OrderLineId].UnitPrice)
                    .Select(line => new
                    {
                        line.OrderLineId,
                        expectedQuantity = expected[line.OrderLineId].Quantity,
                        invoicedQuantity = line.Quantity,
                        expectedUnitPrice = expected[line.OrderLineId].UnitPrice,
                        invoicedUnitPrice = line.UnitPrice
                    }).ToList();
                if (differences.Count > 0)
                    return Conflict(new
                    {
                        detail = "Fatura miktarı veya birim fiyatı mal kabulüyle eşleşmiyor.",
                        differences
                    });
            }
            var discounts = request.SupplierLines?.ToDictionary(line => line.OrderLineId, line => line.DiscountRate);
            lines = moves.Select(move => new
            {
                move.ProductId,
                move.Quantity,
                move.UnitPrice,
                DiscountRate = discounts?.GetValueOrDefault(move.PurchaseOrderItemId!.Value) ?? 0m
            }).ToList();
        }

        var productIds = lines.Select(x => x.ProductId).Distinct().ToList();
        var products = await dbContext.Products
            .Where(x => productIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        if (products.Count != productIds.Count)
        {
            return BadRequest("One or more products could not be resolved from purchase order.");
        }

        var invoice = new Invoice
        {
            InvoiceNumber = NormalizeInvoiceNumber(request.InvoiceNumber),
            InvoiceType = request.InvoiceType,
            InvoiceCategory = InvoiceCategory.Alis,
            Status = InvoiceStatus.Draft,
            PurchaseOrderId = order.Id,
            PurchaseReceiptId = receiptId,
            CariAccountId = cari.Id,
            CariAccountName = cari.Name,
            TaxNumber = NormalizeTaxNumber(request.TaxNumber),
            IssueDateUtc = request.IssueDate ?? DateTime.UtcNow,
            DueDateUtc = request.DueDate,
            Currency = string.IsNullOrWhiteSpace(request.Currency) ? "TRY" : request.Currency.Trim().ToUpperInvariant(),
            ExchangeRate = request.ExchangeRate,
            Notes = request.Notes
        };

        invoice.Items = BuildItemsFromOrder(invoice.Id, lines, products, x => x.ProductId, x => x.Quantity, x => x.UnitPrice,
            out var subtotal, out var taxTotal, out var discountTotal, out var grandTotal,
            receiptId.HasValue ? product => product.PurchaseVatRate ?? 0m : null,
            line => line.DiscountRate);
        var expectedTotals = new SupplierInvoiceTotals(subtotal, taxTotal, grandTotal, discountTotal);
        if (request.SupplierTotals is { } reportedTotals && reportedTotals != expectedTotals)
            return Conflict(new
            {
                detail = "Fatura toplamları mal kabulünden hesaplanan tutarlarla eşleşmiyor.",
                expectedTotals
            });
        invoice.Subtotal = subtotal;
        invoice.TaxTotal = taxTotal;
        invoice.DiscountTotal = discountTotal;
        invoice.GrandTotal = grandTotal;

        try
        {
            dbContext.Invoices.Add(invoice);
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Created($"/api/invoices/{invoice.Id}", MapInvoice(invoice));
        }
        finally
        {
            dbContext.ChangeTracker.Clear();
        }
    }
    [HttpPost("from-return/{returnId:guid}")]
    public async Task<ActionResult<InvoiceDto>> CreateFromReturn(Guid returnId,
        [FromBody] CreateInvoiceFromOrderRequest request, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(request.InvoiceType)) return BadRequest("Geçerli bir fatura tipi seçin.");
        await using var transaction = await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var receipt = await dbContext.Returns.Include(r => r.Items).SingleOrDefaultAsync(r => r.Id == returnId, cancellationToken);
        if (receipt is null) return NotFound();
        if (receipt.Status != ReturnStatus.Approved || receipt.Type != ReturnType.Sales ||
            receipt.Items.Count == 0 || receipt.Items.Any(i => !i.WaybillItemId.HasValue))
            return Conflict("Teslim edilmiş satış irsaliyesine bağlı bir iade seçin.");
        if (await dbContext.Invoices.AnyAsync(i => i.ReturnId == returnId && i.Status != InvoiceStatus.Cancelled, cancellationToken))
            return Conflict("Bu iadeye bağlı fatura zaten var.");

        var account = await dbContext.CariAccounts.SingleOrDefaultAsync(c => c.Id == receipt.CariAccountId, cancellationToken);
        var ids = receipt.Items.Select(i => i.ProductId).Distinct().ToList();
        var products = await dbContext.Products.Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        if (account is null || products.Count != ids.Count) return Conflict("İadenin cari hesabı veya ürünleri bulunamadı.");

        var invoice = new Invoice
        {
            ReturnId = receipt.Id,
            InvoiceNumber = NormalizeInvoiceNumber(request.InvoiceNumber),
            InvoiceType = request.InvoiceType,
            InvoiceCategory = InvoiceCategory.Iade,
            CariAccountId = account.Id,
            CariAccountName = account.Name,
            TaxNumber = NormalizeTaxNumber(request.TaxNumber),
            IssueDateUtc = request.IssueDate ?? DateTime.UtcNow,
            Notes = request.Notes
        };
        invoice.Items = BuildItemsFromOrder(invoice.Id, receipt.Items, products, i => i.ProductId, i => i.Quantity,
            i => i.UnitPrice, out var subtotal, out var taxTotal, out var discountTotal, out var grandTotal);
        invoice.Subtotal = subtotal;
        invoice.TaxTotal = taxTotal;
        invoice.DiscountTotal = discountTotal;
        invoice.GrandTotal = grandTotal;
        dbContext.Invoices.Add(invoice);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Created($"/api/invoices/{invoice.Id}", MapInvoice(invoice));
    }

    [HttpPut("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateInvoiceRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var invoice = await dbContext.Invoices
            .Include(x => x.Items)
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (invoice is null)
        {
            return NotFound();
        }

        if (invoice.WaybillId.HasValue || invoice.ReturnId.HasValue || invoice.PurchaseReceiptId.HasValue)
            return Conflict("Kaynak belgeye bağlı taslağı değiştirmek için taslağı silip yeniden oluşturun.");
        if (invoice.Status != InvoiceStatus.Draft)
        {
            return BadRequest("Only draft invoices can be updated.");
        }

        var products = await dbContext.Products
            .Where(x => request.Items.Select(i => i.ProductId).Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        if (products.Count != request.Items.Count)
        {
            return BadRequest("One or more products were not found.");
        }

        invoice.InvoiceType = request.InvoiceType;
        invoice.InvoiceCategory = request.InvoiceCategory;
        invoice.InvoiceNumber = NormalizeInvoiceNumber(request.InvoiceNumber);
        invoice.TaxNumber = NormalizeTaxNumber(request.TaxNumber);
        invoice.IssueDateUtc = request.IssueDate;
        invoice.DueDateUtc = request.DueDate;
        invoice.Currency = string.IsNullOrWhiteSpace(request.Currency) ? "TRY" : request.Currency.Trim().ToUpperInvariant();
        invoice.ExchangeRate = request.ExchangeRate;
        invoice.Notes = request.Notes;
        invoice.UpdatedAtUtc = DateTime.UtcNow;

        foreach (var oldItem in invoice.Items)
        {
            oldItem.MarkAsDeleted();
        }

        invoice.Items = BuildItems(invoice.Id, request.Items, products, out var subtotal, out var taxTotal, out var discountTotal, out var grandTotal);
        invoice.Subtotal = subtotal;
        invoice.TaxTotal = taxTotal;
        invoice.DiscountTotal = discountTotal;
        invoice.GrandTotal = grandTotal;

        return await SaveInvoiceChange(transaction, NoContent(), cancellationToken);
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var invoice = await dbContext.Invoices
            .Include(x => x.Items)
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (invoice is null)
        {
            return NotFound();
        }

        if (invoice.Status != InvoiceStatus.Draft)
        {
            return BadRequest("Only draft invoices can be deleted.");
        }

        invoice.MarkAsDeleted();
        foreach (var item in invoice.Items)
        {
            item.MarkAsDeleted();
        }

        return await SaveInvoiceChange(transaction, NoContent(), cancellationToken);
    }

    [HttpPost("{id:guid}/send")]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<InvoiceDto>> Send(Guid id, CancellationToken cancellationToken)
    {
        var invoice = await dbContext.Invoices.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (invoice is null)
        {
            return NotFound();
        }

        if (invoice.Status != InvoiceStatus.Draft)
        {
            return BadRequest("Only draft invoices can be sent.");
        }

        if (invoice.InvoiceCategory == InvoiceCategory.Alis)
            return Conflict("Tedarikçiden gelen alış faturası, alış kaydı olarak kesinleştirilir.");

        return Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
            detail: "E-belge gönderimi için entegratör bağlantısı henüz yapılandırılmadı.");
    }

    [HttpPost("{id:guid}/record-purchase")]
    public async Task<ActionResult<InvoiceDto>> RecordPurchase(Guid id, CancellationToken token)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        try
        {
            var invoice = await dbContext.Invoices.SingleOrDefaultAsync(x => x.Id == id, token);
            if (invoice is null) return NotFound();
            if (invoice.InvoiceCategory != InvoiceCategory.Alis)
                return Conflict("Bu işlem yalnız alış faturaları için kullanılabilir.");
            if (invoice.Status == InvoiceStatus.Approved) return Ok(MapInvoice(invoice));
            if (invoice.Status != InvoiceStatus.Draft)
                return Conflict("Yalnız taslak alış faturası kesinleştirilebilir.");
            if (string.IsNullOrWhiteSpace(invoice.InvoiceNumber))
                return BadRequest("Kesinleştirmek için tedarikçi fatura numarası gereklidir.");

            var matchingNumber = invoice.InvoiceNumber.Trim().ToUpperInvariant();
            if (await dbContext.Invoices.AnyAsync(existing => existing.Id != id &&
                existing.TenantAccountId == invoice.TenantAccountId && existing.CariAccountId == invoice.CariAccountId &&
                existing.InvoiceCategory == InvoiceCategory.Alis && existing.Status == InvoiceStatus.Approved &&
                existing.InvoiceNumber.Trim().ToUpper() == matchingNumber, token))
                return Conflict("Bu tedarikçinin aynı numaralı alış faturası daha önce kesinleştirilmiş.");

            decimal foreignBalanceDelta = 0m;
            if (!string.Equals(invoice.Currency, "TRY", StringComparison.OrdinalIgnoreCase))
            {
                if (invoice.PurchaseOrderId.HasValue)
                    return Conflict("Dövizli sipariş fiyatı ve cari borç uzlaştırması tamamlanmadan bu fatura kesinleştirilemez.");
                if (invoice.GrandTotal <= 0 || invoice.GrandTotal >= 10_000_000_000_000_000m)
                    return BadRequest("Geçerli fatura toplamı girin.");
                var converted = FinanceMovementCurrency.Convert(invoice.GrandTotal, invoice.Currency, invoice.ExchangeRate);
                await dbContext.CariAccounts.Where(x => x.Id == invoice.CariAccountId && x.TenantAccountId == invoice.TenantAccountId)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.CurrentBalance, x => x.CurrentBalance), token);
                var account = await dbContext.CariAccounts.SingleOrDefaultAsync(x => x.Id == invoice.CariAccountId &&
                    x.TenantAccountId == invoice.TenantAccountId, token);
                if (account is null || account.Type == CariType.BuyerBch)
                    return Conflict("Alış faturası tedarikçi cari hesabına bağlı olmalıdır.");
                var issueDate = DateOnly.FromDateTime(invoice.IssueDateUtc);
                var dueDate = DateOnly.FromDateTime(invoice.DueDateUtc ?? invoice.IssueDateUtc);
                if (dueDate < issueDate) return BadRequest("Vade tarihi fatura tarihinden önce olamaz.");
                if (invoice.InvoiceNumber.Length > 100) return BadRequest("Fatura numarası en fazla 100 karakter olabilir.");
                if (await dbContext.CariOpenItems.AnyAsync(x => x.CariAccountId == account.Id &&
                    x.SettlementType == FinanceMovementType.Payment && x.DocumentNo == invoice.InvoiceNumber, token))
                    return Conflict("Bu fatura numarasıyla açık cari kalem mevcut.");
                dbContext.CariOpenItems.Add(new CariOpenItem
                {
                    TenantAccountId = invoice.TenantAccountId, CariAccountId = account.Id, InvoiceId = invoice.Id,
                    SettlementType = FinanceMovementType.Payment, DocumentNo = invoice.InvoiceNumber,
                    DocumentDate = issueDate, DueDate = dueDate, Currency = converted.Currency,
                    OriginalAmount = invoice.GrandTotal, ExchangeRate = converted.Rate!.Value, TryAmount = converted.Amount
                });
                account.CurrentBalance -= converted.Amount;
                foreignBalanceDelta = -converted.Amount;
            }

            invoice.Status = InvoiceStatus.Approved;
            invoice.UpdatedAtUtc = DateTime.UtcNow;
            var balanceDelta = foreignBalanceDelta;
            if (IsLinkedTryPurchase(invoice))
            {
                invoice.PurchasePayableReconciled = true;
                await dbContext.SaveChangesAsync(token);
                balanceDelta = await PurchasePayableReconciliation.ApplyInvoiceAsync(dbContext, invoice, token);
            }
            await LogPurchaseAction(invoice, "REGISTER",
                $"{invoice.InvoiceNumber} numaralı alış faturası kesinleştirildi. Cari borç farkı: {balanceDelta:N2} TL.", token);
            await transaction.CommitAsync(token);
            return Ok(MapInvoice(invoice));
        }
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 })
        {
            return Conflict("Fatura aynı anda güncellendi. İşlemi yeniden deneyin.");
        }
        finally
        {
            dbContext.ChangeTracker.Clear();
        }
    }

    public sealed record ReopenPurchaseRequest(string Reason);

    [HttpPost("{id:guid}/reopen-purchase")]
    public async Task<ActionResult<InvoiceDto>> ReopenPurchase(Guid id, ReopenPurchaseRequest request, CancellationToken token)
    {
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > 350)
            return BadRequest("Taslağa dönüş için en fazla 350 karakterlik bir gerekçe girin.");

        await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        try
        {
            var invoice = await dbContext.Invoices.SingleOrDefaultAsync(x => x.Id == id, token);
            if (invoice is null) return NotFound();
            if (!IsLocalPurchase(invoice)) return Conflict("Yalnız ERP içinde kesinleştirilen alış faturaları taslağa dönebilir.");
            if (invoice.PurchaseJournalEntryId.HasValue)
                return Conflict("Muhasebe fişi bağlı alış faturası taslağa döndürülemez.");

            var lastAction = await GetLastPurchaseAction(invoice, token);
            if (invoice.Status == InvoiceStatus.Draft && lastAction == "REOPEN") return Ok(MapInvoice(invoice));
            if (invoice.Status != InvoiceStatus.Approved || lastAction != "REGISTER")
                return Conflict("Yalnız ERP içinde kesinleştirilen alış faturaları taslağa dönebilir.");

            var openItem = await dbContext.CariOpenItems.SingleOrDefaultAsync(x => x.InvoiceId == invoice.Id &&
                x.TenantAccountId == invoice.TenantAccountId, token);
            if (openItem is not null)
            {
                await dbContext.CariAccounts.Where(x => x.Id == invoice.CariAccountId && x.TenantAccountId == invoice.TenantAccountId)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.CurrentBalance, x => x.CurrentBalance), token);
                if (openItem.SettledAmount != 0 || await dbContext.CariOpenItemSettlements.AnyAsync(x => x.OpenItemId == openItem.Id, token))
                    return Conflict("Önce fatura açık kalem kapatmalarını geri alın.");
                var account = await dbContext.CariAccounts.SingleOrDefaultAsync(x => x.Id == invoice.CariAccountId &&
                    x.TenantAccountId == invoice.TenantAccountId, token);
                if (account is null) return Conflict("Cari hesap bulunamadı.");
                account.CurrentBalance += openItem.TryAmount;
                openItem.MarkAsDeleted();
            }

            invoice.Status = InvoiceStatus.Draft;
            invoice.UpdatedAtUtc = DateTime.UtcNow;
            var balanceDelta = openItem?.TryAmount ?? 0m;
            if (invoice.PurchasePayableReconciled)
            {
                invoice.PurchasePayableReconciled = false;
                await dbContext.SaveChangesAsync(token);
                balanceDelta = await PurchasePayableReconciliation.ApplyInvoiceAsync(dbContext, invoice, token);
            }
            await LogPurchaseAction(invoice, "REOPEN",
                $"{invoice.InvoiceNumber} numaralı alış faturası taslağa alındı. Cari borç farkı: {balanceDelta:N2} TL. Gerekçe: {reason}", token);
            await transaction.CommitAsync(token);
            return Ok(MapInvoice(invoice));
        }
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 })
        {
            return Conflict("Fatura aynı anda güncellendi. İşlemi yeniden deneyin.");
        }
        finally
        {
            dbContext.ChangeTracker.Clear();
        }
    }

    [HttpPost("{id:guid}/reconcile-purchase-payable")]
    public async Task<ActionResult<InvoiceDto>> ReconcilePurchasePayable(Guid id, CancellationToken token)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        try
        {
            var invoice = await dbContext.Invoices.SingleOrDefaultAsync(x => x.Id == id, token);
            if (invoice is null) return NotFound();
            if (!IsLocalPurchase(invoice) || !IsLinkedTryPurchase(invoice) || invoice.Status != InvoiceStatus.Approved ||
                await GetLastPurchaseAction(invoice, token) != "REGISTER")
                return Conflict("Kesinleşmiş ve siparişe bağlı TL alış faturası seçin.");
            if (invoice.PurchasePayableReconciled) return Ok(MapInvoice(invoice));

            invoice.PurchasePayableReconciled = true;
            invoice.UpdatedAtUtc = DateTime.UtcNow;
            await dbContext.SaveChangesAsync(token);
            var delta = await PurchasePayableReconciliation.ApplyInvoiceAsync(dbContext, invoice, token);
            await LogPurchaseAction(invoice, "PAYABLE",
                $"{invoice.InvoiceNumber} numaralı alış faturası cari hesapla uzlaştırıldı. Cari borç farkı: {delta:N2} TL.", token);
            await transaction.CommitAsync(token);
            return Ok(MapInvoice(invoice));
        }
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 })
        {
            return Conflict("Fatura aynı anda güncellendi. İşlemi yeniden deneyin.");
        }
        finally
        {
            dbContext.ChangeTracker.Clear();
        }
    }

    private static bool IsLinkedTryPurchase(Invoice invoice) =>
        invoice.PurchaseOrderId.HasValue && string.Equals(invoice.Currency, "TRY", StringComparison.OrdinalIgnoreCase);

    private static bool IsLocalPurchase(Invoice invoice) =>
        invoice.InvoiceCategory == InvoiceCategory.Alis && string.IsNullOrWhiteSpace(invoice.Uuid) &&
        string.IsNullOrWhiteSpace(invoice.Ettn) && string.IsNullOrWhiteSpace(invoice.GibResponseCode);

    private Task<string?> GetLastPurchaseAction(Invoice invoice, CancellationToken token)
    {
        var path = $"/invoices/{invoice.Id}";
        return dbContext.SystemActivityLogs.AsNoTracking().Where(log =>
                log.TenantAccountId == invoice.TenantAccountId && log.Path == path &&
                (log.HttpMethod == "REGISTER" || log.HttpMethod == "REOPEN"))
            .OrderByDescending(log => log.OccurredAtUtc).ThenByDescending(log => log.Id)
            .Select(log => (string?)log.HttpMethod).FirstOrDefaultAsync(token);
    }

    private Task LogPurchaseAction(Invoice invoice, string action, string description, CancellationToken token)
    {
        var userId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var actorId) ? (Guid?)actorId : null;
        return activity.LogAsync(new BusinessActivityLogEntry(invoice.TenantAccountId, userId, User.Identity?.Name,
            action, $"/invoices/{invoice.Id}", description), token);
    }

    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType(typeof(InvoiceDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<InvoiceDto>> Cancel(Guid id, [FromBody] CancelInvoiceRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var invoice = await dbContext.Invoices.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (invoice is null)
        {
            return NotFound();
        }

        if (invoice.Status == InvoiceStatus.Cancelled) return Ok(MapInvoice(invoice));
        if (invoice.Status != InvoiceStatus.Draft)
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                detail: "Bu belgenin iptali için entegratör bağlantısı gerekir.");

        invoice.Status = InvoiceStatus.Cancelled;
        if (!string.IsNullOrWhiteSpace(request.Reason))
        {
            invoice.Notes = string.IsNullOrWhiteSpace(invoice.Notes)
                ? $"Cancel reason: {request.Reason}"
                : $"{invoice.Notes}\nCancel reason: {request.Reason}";
        }

        invoice.UpdatedAtUtc = DateTime.UtcNow;

        return await SaveInvoiceChange(transaction, Ok(MapInvoice(invoice)), cancellationToken);
    }

    private async Task<ActionResult> SaveInvoiceChange(IDbContextTransaction transaction, ActionResult result, CancellationToken token)
    {
        try
        {
            await dbContext.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return result;
        }
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 })
        {
            return Conflict("Fatura aynı anda güncellendi. İşlemi yeniden deneyin.");
        }
        finally
        {
            dbContext.ChangeTracker.Clear();
        }
    }

    [HttpGet("{id:guid}/pdf")]
    [Produces("application/pdf")]
    public async Task<IActionResult> GetPdf(Guid id, CancellationToken cancellationToken)
    {
        var invoice = await dbContext.Invoices.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (invoice is null)
        {
            return NotFound();
        }

        var content = $"Invoice: {invoice.InvoiceNumber}\nCari: {invoice.CariAccountName}\nTotal: {invoice.GrandTotal:F2} {invoice.Currency}";
        var bytes = Encoding.UTF8.GetBytes(content);

        return File(bytes, "application/pdf", $"{GetSafeInvoiceNo(invoice)}.pdf");
    }

    [HttpGet("{id:guid}/xml")]
    [Produces("application/xml")]
    public async Task<IActionResult> GetXml(Guid id, CancellationToken cancellationToken)
    {
        var invoice = await dbContext.Invoices.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (invoice is null)
        {
            return NotFound();
        }

        var xml = $"<Invoice><Id>{invoice.Id}</Id><InvoiceNumber>{invoice.InvoiceNumber}</InvoiceNumber><Status>{invoice.Status}</Status><GrandTotal>{invoice.GrandTotal:F2}</GrandTotal><Currency>{invoice.Currency}</Currency></Invoice>";
        var bytes = Encoding.UTF8.GetBytes(xml);

        return File(bytes, "application/xml", $"{GetSafeInvoiceNo(invoice)}.xml");
    }

    [HttpGet("{id:guid}/preview-html")]
    [Produces("text/html")]
    public async Task<IActionResult> GetPreviewHtml(Guid id, CancellationToken cancellationToken)
    {
        var invoice = await dbContext.Invoices.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (invoice is null)
        {
            return NotFound();
        }

        var items = await dbContext.InvoiceItems
            .AsNoTracking()
            .Where(x => x.InvoiceId == id)
            .OrderBy(x => x.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        var html = BuildPreviewHtml(invoice, items);
        return Content(html, "text/html; charset=utf-8");
    }

    private static string GetSafeInvoiceNo(Invoice invoice)
        => string.IsNullOrWhiteSpace(invoice.InvoiceNumber) ? invoice.Id.ToString("N") : invoice.InvoiceNumber;

    private static List<InvoiceItem> BuildItems(
        Guid invoiceId,
        IEnumerable<CreateInvoiceItemRequest> items,
        IReadOnlyDictionary<Guid, Product> products,
        out decimal subtotal,
        out decimal taxTotal,
        out decimal discountTotal,
        out decimal grandTotal)
    {
        var createdItems = new List<InvoiceItem>();
        subtotal = 0m;
        taxTotal = 0m;
        discountTotal = 0m;
        grandTotal = 0m;

        foreach (var item in items)
        {
            var product = products[item.ProductId];
            var gross = item.Quantity * item.UnitPrice;
            var discountAmount = Math.Round(gross * (item.DiscountRate / 100m), 2);
            var net = gross - discountAmount;
            var taxAmount = Math.Round(net * (item.TaxRate / 100m), 2);
            var lineTotal = net + taxAmount;

            subtotal += gross;
            taxTotal += taxAmount;
            discountTotal += discountAmount;
            grandTotal += lineTotal;

            createdItems.Add(new InvoiceItem
            {
                InvoiceId = invoiceId,
                ProductId = item.ProductId,
                ProductName = product.Name,
                Barcode = product.BarcodeEan13 ?? string.Empty,
                Quantity = item.Quantity,
                Unit = product.Unit,
                UnitPrice = item.UnitPrice,
                DiscountRate = item.DiscountRate,
                DiscountAmount = discountAmount,
                TaxRate = item.TaxRate,
                TaxAmount = taxAmount,
                LineTotal = lineTotal
            });
        }

        subtotal = Math.Round(subtotal, 2);
        taxTotal = Math.Round(taxTotal, 2);
        discountTotal = Math.Round(discountTotal, 2);
        grandTotal = Math.Round(grandTotal, 2);

        return createdItems;
    }


    private static List<InvoiceItem> BuildItemsFromOrder<TItem>(
        Guid invoiceId,
        IEnumerable<TItem> orderItems,
        IReadOnlyDictionary<Guid, Product> products,
        Func<TItem, Guid> productIdSelector,
        Func<TItem, decimal> quantitySelector,
        Func<TItem, decimal> unitPriceSelector,
        out decimal subtotal,
        out decimal taxTotal,
        out decimal discountTotal,
        out decimal grandTotal,
        Func<Product, decimal>? selectTaxRate = null,
        Func<TItem, decimal>? selectDiscountRate = null)
    {
        var createdItems = new List<InvoiceItem>();
        subtotal = 0m;
        taxTotal = 0m;
        discountTotal = 0m;
        grandTotal = 0m;

        foreach (var item in orderItems)
        {
            var productId = productIdSelector(item);
            var quantity = quantitySelector(item);
            var unitPrice = unitPriceSelector(item);

            var product = products[productId];
            var gross = quantity * unitPrice;
            var roundedGross = Math.Round(gross, 2);
            var discountRate = selectDiscountRate?.Invoke(item) ?? 0m;
            var discountAmount = Math.Round(roundedGross * discountRate / 100m, 2);
            var net = roundedGross - discountAmount;
            var taxRate = selectTaxRate?.Invoke(product) ?? 0m;
            var taxAmount = Math.Round(net * taxRate / 100m, 2);
            var lineTotal = net + taxAmount;

            subtotal += roundedGross;
            discountTotal += discountAmount;
            taxTotal += taxAmount;
            grandTotal += lineTotal;

            createdItems.Add(new InvoiceItem
            {
                InvoiceId = invoiceId,
                ProductId = productId,
                ProductName = product.Name,
                Barcode = product.BarcodeEan13 ?? string.Empty,
                Quantity = quantity,
                Unit = product.Unit,
                UnitPrice = unitPrice,
                DiscountRate = discountRate,
                DiscountAmount = discountAmount,
                TaxRate = taxRate,
                TaxAmount = taxAmount,
                LineTotal = lineTotal
            });
        }

        subtotal = Math.Round(subtotal, 2);
        grandTotal = Math.Round(grandTotal, 2);

        return createdItems;
    }

    private static IQueryable<Invoice> ApplyFilters(
        IQueryable<Invoice> query,
        InvoiceType? invoiceType,
        InvoiceCategory? invoiceCategory,
        InvoiceStatus? status)
    {
        if (invoiceType.HasValue)
        {
            query = query.Where(x => x.InvoiceType == invoiceType.Value);
        }

        if (invoiceCategory.HasValue)
        {
            query = query.Where(x => x.InvoiceCategory == invoiceCategory.Value);
        }

        if (status.HasValue)
        {
            query = query.Where(x => x.Status == status.Value);
        }

        return query;
    }

    private static InvoiceListItemDto MapListItem(Invoice invoice)
    {
        var isSupplierInvoice = invoice.InvoiceCategory == InvoiceCategory.Alis;

        return new InvoiceListItemDto(
            invoice.Id,
            string.IsNullOrWhiteSpace(invoice.InvoiceNumber) ? "-" : invoice.InvoiceNumber,
            invoice.InvoiceType,
            invoice.InvoiceCategory,
            isSupplierInvoice ? null : invoice.CariAccountId,
            isSupplierInvoice ? null : invoice.CariAccountName,
            isSupplierInvoice ? invoice.CariAccountId : null,
            isSupplierInvoice ? invoice.CariAccountName : null,
            invoice.TaxNumber,
            invoice.GrandTotal,
            invoice.TaxTotal,
            invoice.Status,
            MapStatusText(invoice.Status),
            invoice.IssueDateUtc);
    }

    private static string MapStatusText(InvoiceStatus status)
    {
        return status switch
        {
            InvoiceStatus.Approved => "Onaylandi",
            InvoiceStatus.Rejected => "Red",
            InvoiceStatus.Cancelled => "Red",
            InvoiceStatus.Draft => "Bekliyor",
            InvoiceStatus.Sent => "Bekliyor",
            _ => "Bekliyor"
        };
    }

    private static string NormalizeInvoiceNumber(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Trim();
        return normalized.Length <= 40 ? normalized : normalized[..40];
    }

    private static string NormalizeTaxNumber(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Trim();
        return normalized.Length <= 20 ? normalized : normalized[..20];
    }

    private static string BuildPreviewHtml(Invoice invoice, IReadOnlyList<InvoiceItem> items)
    {
        static string Esc(string? value) => System.Net.WebUtility.HtmlEncode(value ?? string.Empty);

        var rows = string.Join(string.Empty, items.Select((item, i) =>
            $"<tr><td>{i + 1}</td><td>{Esc(item.ProductName)}</td><td>{item.Quantity:N2}</td><td>{Esc(item.Unit)}</td><td>{item.UnitPrice:N2}</td><td>{item.TaxRate:N2}</td><td>{item.LineTotal:N2}</td></tr>"));

        var title = invoice.InvoiceType == InvoiceType.EFatura ? "E-FATURA" : "E-ARSIV FATURA";
        var kind = invoice.InvoiceCategory switch
        {
            InvoiceCategory.Satis => "SATIS",
            InvoiceCategory.Alis => "ALIS",
            InvoiceCategory.Iade => "IADE",
            _ => "DIGER"
        };

        return $$"""
<!doctype html>
<html lang="tr">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>{{Esc(invoice.InvoiceNumber)}} - {{title}}</title>
  <style>
    body { font-family: Arial, sans-serif; margin: 24px; color:#222; }
    .head { display:flex; justify-content:space-between; margin-bottom:16px; }
    .box { border:1px solid #ccc; padding:12px; border-radius:8px; margin-bottom:12px; }
    h1 { margin:0; font-size:20px; }
    .muted { color:#666; font-size:12px; }
    table { width:100%; border-collapse:collapse; margin-top:8px; }
    th, td { border:1px solid #ddd; padding:8px; font-size:12px; text-align:left; }
    th { background:#f6f6f6; }
    .right { text-align:right; }
  </style>
</head>
<body>
  <div class="head">
    <div>
      <h1>{{title}}</h1>
      <div class="muted">Bu onizleme dokumani resmi GIB ciktisi degildir.</div>
    </div>
    <div class="right">
      <div><b>Fatura No:</b> {{Esc(string.IsNullOrWhiteSpace(invoice.InvoiceNumber) ? "-" : invoice.InvoiceNumber)}}</div>
      <div><b>Tur:</b> {{kind}}</div>
      <div><b>Tarih:</b> {{invoice.IssueDateUtc:dd.MM.yyyy}}</div>
      <div><b>Durum:</b> {{Esc(invoice.Status.ToString())}}</div>
    </div>
  </div>

  <div class="box">
    <div><b>Cari:</b> {{Esc(invoice.CariAccountName)}}</div>
    <div><b>VKN:</b> {{Esc(invoice.TaxNumber)}}</div>
    <div><b>Para Birimi:</b> {{Esc(invoice.Currency)}}</div>
  </div>

  <table>
    <thead>
      <tr>
        <th>#</th>
        <th>Urun</th>
        <th>Miktar</th>
        <th>Birim</th>
        <th>Birim Fiyat</th>
        <th>KDV %</th>
        <th>Tutar</th>
      </tr>
    </thead>
    <tbody>
      {{rows}}
    </tbody>
  </table>

  <div class="box right">
    <div><b>Ara Toplam:</b> {{invoice.Subtotal:N2}}</div>
    <div><b>KDV:</b> {{invoice.TaxTotal:N2}}</div>
    <div><b>Indirim:</b> {{invoice.DiscountTotal:N2}}</div>
    <div><b>Genel Toplam:</b> {{invoice.GrandTotal:N2}} {{Esc(invoice.Currency)}}</div>
  </div>
</body>
</html>
""";
    }

    private static InvoiceDto MapInvoice(Invoice invoice)
        => new(
            invoice.Id,
            invoice.InvoiceNumber,
            invoice.InvoiceType,
            invoice.InvoiceCategory,
            invoice.Status,
            invoice.CariAccountId,
            invoice.CariAccountName,
            invoice.TaxNumber,
            invoice.IssueDateUtc,
            invoice.DueDateUtc,
            invoice.Subtotal,
            invoice.TaxTotal,
            invoice.DiscountTotal,
            invoice.GrandTotal,
            invoice.Currency,
            invoice.Uuid,
            invoice.Ettn,
            invoice.GibResponseCode,
            invoice.GibResponseDescription,
            invoice.Notes,
            invoice.CreatedAtUtc,
            invoice.SalesOrderId,
            invoice.PurchaseOrderId,
            invoice.WaybillId,
            invoice.ReturnId,
            invoice.PurchaseReceiptId,
            invoice.PurchasePayableReconciled, invoice.ExchangeRate);
    private static InvoiceItemDto MapItem(InvoiceItem item)
        => new(
            item.Id,
            item.InvoiceId,
            item.ProductId,
            item.ProductName,
            item.Barcode,
            item.Quantity,
            item.Unit,
            item.UnitPrice,
            item.DiscountRate,
            item.DiscountAmount,
            item.TaxRate,
            item.TaxAmount,
            item.LineTotal);
}






