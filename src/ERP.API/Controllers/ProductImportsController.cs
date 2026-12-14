using ClosedXML.Excel;
using ERP.API.Common;
using ERP.Application.Abstractions.Persistence;
using ERP.Application.Common.Exceptions;
using ERP.Application.Features.Products.Commands.CreateProduct;
using ERP.Domain.Constants;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace ERP.API.Controllers;

[ApiController]
[Route("api/products/import")]
[RequirePolicy("TierUserOrAdmin")]
[RequireSubscriptionFeature(SubscriptionFeatures.ExcelImport)]
public sealed class ProductImportsController(IMediator mediator, IProductRepository products,
    IValidator<CreateProductCommand> validator) : ControllerBase
{
    public sealed record RowResult(int Row, string Code, string Name, string Status, string Message);
    private static readonly string[] Headers = ["Ürün Kodu", "Ürün Adı", "Birim", "Kategori", "Barkod", "Satış Fiyatı"];

    [HttpGet("template")]
    public IActionResult Template()
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Ürünler");
        for (var i = 0; i < Headers.Length; i++)
            sheet.Cell(1, i + 1).Value = Headers[i];
        sheet.Column(1).Style.NumberFormat.Format = "@";
        sheet.Column(5).Style.NumberFormat.Format = "@";
        sheet.Columns(1, Headers.Length).Width = 20;
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return File(stream.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "urun-kartlari.xlsx");
    }

    [HttpPost]
    [Consumes("multipart/form-data")]
    public async Task<ActionResult<List<RowResult>>> Import(IFormFile file, [FromQuery] bool apply = false,
        CancellationToken cancellationToken = default)
    {
        if (file.Length is 0 or > 10485760 || !Path.GetExtension(file.FileName).Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
            return BadRequest("En fazla 10 MB boyutunda bir XLSX dosyası seçin.");
        using var input = file.OpenReadStream();
        XLWorkbook workbook;
        try { workbook = new XLWorkbook(input); }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return BadRequest("Excel dosyası okunamadı.");
        }
        using (workbook)
        {
            var sheet = workbook.Worksheets.FirstOrDefault();
            if (sheet is null || !Headers.Select((header, i) => sheet.Cell(1, i + 1).GetString().Trim() == header).All(matches => matches))
                return BadRequest("İlk sayfadaki başlıklar ürün kartı şablonuyla eşleşmelidir.");
            var last = sheet.LastRowUsed()?.RowNumber() ?? 1;
            if (last > 2001) return BadRequest("Tek dosyada en fazla 2000 veri satırı kullanın.");
            var results = new List<RowResult>();
            var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var barcodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int row = 2; row <= last; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var cells = sheet.Row(row);
                if (cells.Cells(1, Headers.Length).All(cell => cell.IsEmpty())) continue;
                string Read(int column) => cells.Cell(column).GetString().Trim();
                var code = Read(1);
                var name = Read(2);
                var barcode = Read(5);
                void Add(string status, string message) => results.Add(new(row, code, name, status, message));
                decimal price = 0;
                if (!cells.Cell(6).IsEmpty() && (cells.Cell(6).DataType != XLDataType.Number || !cells.Cell(6).TryGetValue(out price)))
                {
                    Add("invalid", "Satış fiyatını Excel sayı biçiminde girin.");
                    continue;
                }
                if (price > 9999999999999999.99m || decimal.Round(price, 2) != price)
                {
                    Add("invalid", "Fiyat en fazla 16 tam ve 2 ondalık basamak içerebilir.");
                    continue;
                }
                if (codes.Contains(code) || await products.GetByCodeAsync(code, cancellationToken) is not null)
                {
                    Add("skipped", "Ürün kodu zaten kayıtlı veya dosyada tekrar ediyor.");
                    continue;
                }
                var command = new CreateProductCommand(Code: code, Name: name, Unit: Read(3), Category: Read(4),
                    ShortDescription: null, SubCategory: null, Brand: null, AlternativeUnits: null, BarcodeEan13: barcode,
                    AlternativeBarcodes: null, QrCode: null, ProductType: null, PurchaseVatRate: null, SalesVatRate: null,
                    IsActive: true, MinimumStockLevel: null, MaximumStockLevel: null, DefaultWarehouseId: null,
                    DefaultShelfCode: null, ImageUrl: null, TechnicalDocumentUrl: null, LastPurchasePrice: null,
                    LastSalePrice: null, DefaultSalePrice: price, CriticalStockLevel: 0);
                var validation = await validator.ValidateAsync(command, cancellationToken);
                if (!validation.IsValid)
                {
                    Add("invalid", string.Join(" ", validation.Errors.Select(error => error.ErrorMessage)));
                    continue;
                }
                if (barcode.Length > 0 && (barcodes.Contains(barcode) || await products.GetByBarcodeAsync(barcode, cancellationToken) is not null))
                {
                    Add("invalid", "Barkod başka bir ürün için kullanılıyor.");
                    continue;
                }
                try
                {
                    if (apply) await mediator.Send(command, cancellationToken);
                    codes.Add(code);
                    barcodes.Add(barcode);
                    Add(apply ? "created" : "ready", apply ? "Oluşturuldu" : "Aktarıma hazır");
                }
                catch (ConflictException ex) { Add("skipped", ex.Message); }
            }
            var action = apply ? "Ürün kartı aktarımı" : "Ürün kartı önizlemesi";
            var accepted = results.Count(x => x.Status is "created" or "ready");
            var acceptedLabel = apply ? "oluşturuldu" : "hazır";
            HttpContext.Features.Set(new ActivityLoggingMiddleware.OperationSummary(
                $"{action} • {accepted} {acceptedLabel}, {results.Count(x => x.Status == "skipped")} atlandı, {results.Count(x => x.Status == "invalid")} hatalı."));
            return Ok(results);
        }
    }
}
