using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace ERP.API.IntegrationTests;

public sealed class BuyersBulkExcelImportTests
{
    [Fact]
    public async Task ProductImport_PreviewsWithoutWritingAndSkipsOnRetry()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        using var template = new MemoryStream(await client.GetByteArrayAsync("/api/products/import/template"));
        using var workbook = new XLWorkbook(template);
        var sheet = workbook.Worksheet(1);
        var code = Guid.NewGuid().ToString("N")[..12];
        sheet.Cell("A2").Value = code;
        sheet.Cell("B2").Value = "Deneme";
        sheet.Cell("C2").Value = "Adet";
        sheet.Cell("F2").Value = 12.50;
        sheet.Cell("A3").Value = code + "X";
        using var data = new MemoryStream();
        workbook.SaveAs(data);
        foreach (var (apply, status) in new[] { (false, "ready"), (true, "created"), (true, "skipped") })
        {
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(data.ToArray()), "file", "urunler.xlsx");
            using var response = await client.PostAsync("/api/products/import?apply=" + apply, form);
            response.EnsureSuccessStatusCode();
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(status, result.RootElement[0].GetProperty("status").GetString());
            Assert.Equal("invalid", result.RootElement[1].GetProperty("status").GetString());
        }
        using var history = JsonDocument.Parse(await client.GetStringAsync("/api/activity-logs/me?module=import"));
        var descriptions = history.RootElement.EnumerateArray().Select(log => log.GetProperty("description").GetString()).ToList();
        Assert.Contains("Ürün kartı önizlemesi • 1 hazır, 0 atlandı, 1 hatalı.", descriptions);
        Assert.Contains("Ürün kartı aktarımı • 1 oluşturuldu, 0 atlandı, 1 hatalı.", descriptions);
        Assert.Contains("Ürün kartı aktarımı • 0 oluşturuldu, 1 atlandı, 1 hatalı.", descriptions);
    }

    [Fact]
    public async Task ImportCards_ReportsInvalidRowsAndSkipsExistingCodesOnRetry()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Cariler");
        sheet.Cell("A1").Value = "Cari Kodu";
        sheet.Cell("B1").Value = "Cari Unvanı";
        sheet.Cell("C1").Value = "Risk Limiti";
        var code = Guid.NewGuid().ToString("N")[..12];
        sheet.Cell("A2").Value = code;
        sheet.Cell("B2").Value = "Test firma";
        sheet.Cell("C2").Value = "12,50";
        sheet.Cell("B3").Value = "Kodsuz";
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(stream.ToArray()), "File", "cariler.xlsx");
            using var response = await client.PostAsync("/api/cari-accounts/import-cards", form);
            response.EnsureSuccessStatusCode();
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(1 - attempt, result.RootElement.GetProperty("createdCount").GetInt32());
            Assert.Equal(attempt, result.RootElement.GetProperty("skippedCount").GetInt32());
            Assert.Equal(1, result.RootElement.GetProperty("failedCount").GetInt32());
        }
        using var records = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts?q=" + code));
        Assert.Equal(12.50m, records.RootElement[0].GetProperty("riskLimit").GetDecimal());
    }

    [Fact]
    public async Task ImportCardTemplateSupportsContactStatusAndPreviewWithoutMutation()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        using var template = await client.GetAsync("/api/cari-accounts/import-cards/template");
        template.EnsureSuccessStatusCode();
        using var templateStream = new MemoryStream(await template.Content.ReadAsByteArrayAsync());
        using var workbook = new XLWorkbook(templateStream);
        var sheet = workbook.Worksheet(1);
        var values = new[] { "001-CARI", "Örnek tedarikçi", "02121234567", "Tedarikçi", "2200,50", "45",
            "contact@example.com", "Örnek adres", "0123456789", "Test dairesi", "Ankara", "Yetkili", "Not", "9", "Pasif" };
        for (var index = 0; index < values.Length; index++) sheet.Cell(2, index + 1).Value = values[index];
        sheet.Cell(3, 1).Value = "BAD-CARI";
        sheet.Cell(3, 2).Value = "Hatalı cari";
        sheet.Cell(3, 7).Value = "invalid-email";
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);

        async Task<JsonDocument> Import(byte[] bytes, bool preview, bool upsert)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(bytes), "File", "cards.xlsx");
            form.Add(new StringContent("Supplier"), "DefaultType");
            form.Add(new StringContent(preview.ToString()), "PreviewOnly");
            form.Add(new StringContent(upsert.ToString()), "UpsertExisting");
            using var response = await client.PostAsync("/api/cari-accounts/import-cards", form);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, body);
            return JsonDocument.Parse(body);
        }

        using var preview = await Import(stream.ToArray(), true, false);
        Assert.Equal(1, preview.RootElement.GetProperty("createdCount").GetInt32());
        Assert.Equal(1, preview.RootElement.GetProperty("failedCount").GetInt32());
        using var before = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts?q=001-CARI"));
        Assert.Empty(before.RootElement.EnumerateArray());
        using var imported = await Import(stream.ToArray(), false, false);
        Assert.Equal(1, imported.RootElement.GetProperty("createdCount").GetInt32());
        Assert.Equal(1, imported.RootElement.GetProperty("failedCount").GetInt32());
        using var records = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts?q=001-CARI"));
        var record = Assert.Single(records.RootElement.EnumerateArray());
        Assert.Equal("0123456789", record.GetProperty("taxNumber").GetString());
        Assert.Equal("02121234567", record.GetProperty("phone").GetString());
        Assert.Equal("contact@example.com", record.GetProperty("email").GetString());
        Assert.Equal(2200.50m, record.GetProperty("riskLimit").GetDecimal());
        Assert.Equal(45, record.GetProperty("maturityDays").GetInt32());
        Assert.Equal(9, record.GetProperty("supplierLeadTimeDays").GetInt32());
        Assert.Equal(2, record.GetProperty("type").GetInt32());
        Assert.False(record.GetProperty("isActive").GetBoolean());

        using var patchWorkbook = new XLWorkbook();
        var patch = patchWorkbook.AddWorksheet("Partial");
        patch.Cell(1, 1).Value = "Cari Kodu";
        patch.Cell(1, 2).Value = "Cari Unvanı";
        patch.Cell(1, 3).Value = "Notlar";
        patch.Cell(2, 1).Value = "001-CARI";
        patch.Cell(2, 2).Value = "Yeni unvan";
        patch.Cell(2, 3).Value = "Güncel not";
        using var patchStream = new MemoryStream();
        patchWorkbook.SaveAs(patchStream);
        using var update = await Import(patchStream.ToArray(), false, true);
        Assert.Equal(1, update.RootElement.GetProperty("updatedCount").GetInt32());
        using var updated = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts?q=001-CARI"));
        var updatedRecord = Assert.Single(updated.RootElement.EnumerateArray());
        Assert.Equal("Yeni unvan", updatedRecord.GetProperty("name").GetString());
        Assert.Equal("Güncel not", updatedRecord.GetProperty("notes").GetString());
        Assert.Equal("contact@example.com", updatedRecord.GetProperty("email").GetString());
        Assert.Equal(9, updatedRecord.GetProperty("supplierLeadTimeDays").GetInt32());
        Assert.Equal(2200.50m, updatedRecord.GetProperty("riskLimit").GetDecimal());
        Assert.False(updatedRecord.GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public async Task Buyers_Bulk_Excel_Import_Should_Create_Accounts_From_File_Names()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var token = await LoginAsync(client, "demo", "Test123!");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var suffix = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var firstBuyerName = $"Ali Veli {suffix}";
        var secondBuyerName = $"Berker Ertan {suffix}";

        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent("false"), "ReplaceExisting");
        multipart.Add(new ByteArrayContent(BuildDebtExcelBytes()), "Files", $"{firstBuyerName}.xlsx");
        multipart.Add(new ByteArrayContent(BuildDebtExcelBytes()), "Files", $"{secondBuyerName}.xlsx");

        var response = await client.PostAsync("/api/cari-accounts/buyers/import-excel", multipart);
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        Assert.Equal(2, root.GetProperty("totalFiles").GetInt32());
        Assert.Equal(2, root.GetProperty("processedFiles").GetInt32());
        Assert.True(root.GetProperty("createdCariCount").GetInt32() >= 2);
        Assert.True(root.GetProperty("totalCreatedCount").GetInt32() >= 2);

        var files = root.GetProperty("files").EnumerateArray().ToList();
        Assert.Equal(2, files.Count);
        Assert.Contains(files, x => x.GetProperty("cariAccountName").GetString() == firstBuyerName);
        Assert.Contains(files, x => x.GetProperty("cariAccountName").GetString() == secondBuyerName);
    }

    private static byte[] BuildDebtExcelBytes()
    {
        using var workbook = new XLWorkbook();
        var ws = workbook.Worksheets.Add("Sheet1");
        ws.Cell(1, 1).Value = "Tarih";
        ws.Cell(1, 2).Value = "Malzeme Aciklama";
        ws.Cell(1, 3).Value = "Adet";
        ws.Cell(1, 4).Value = "Satis Fiyati";
        ws.Cell(1, 5).Value = "Toplam Tutar";
        ws.Cell(1, 6).Value = "Odeme";
        ws.Cell(1, 7).Value = "Kalan Bakiye";

        ws.Cell(2, 1).Value = DateTime.UtcNow.Date;
        ws.Cell(2, 2).Value = "Bulgur";
        ws.Cell(2, 3).Value = 2;
        ws.Cell(2, 4).Value = 15;
        ws.Cell(2, 5).Value = 30;
        ws.Cell(2, 6).Value = 10;
        ws.Cell(2, 7).Value = 20;

        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        return ms.ToArray();
    }

    private static async Task<string> LoginAsync(HttpClient client, string userName, string password)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new { userName, password });
        response.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("accessToken").GetString()
            ?? throw new InvalidOperationException("Access token missing in login response.");
    }
}
