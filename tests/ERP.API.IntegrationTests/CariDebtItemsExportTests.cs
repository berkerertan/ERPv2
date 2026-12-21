using ClosedXML.Excel;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace ERP.API.IntegrationTests;

public sealed class CariDebtItemsExportTests
{
    [Fact]
    public async Task LegacyRunningBalanceChangesPreserveOperationalCollections()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var id = await CreateBuyerAsync(client);
        var path = $"/api/cari-accounts/{id}";
        var items = path + "/debt-items";
        var today = DateTime.UtcNow.Date;
        object Row(DateTime date, decimal amount) => new
        {
            transactionDate = date, materialDescription = "Veresiye", quantity = 1,
            listPrice = amount, salePrice = amount, totalAmount = amount, payment = 0m, remainingBalance = amount
        };
        async Task<Guid> Add(DateTime date, decimal amount)
        {
            using var response = await client.PostAsJsonAsync(items, Row(date, amount));
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<Guid>();
        }
        async Task<decimal> Balance()
        {
            using var response = JsonDocument.Parse(await client.GetStringAsync(path));
            return response.RootElement.GetProperty("currentBalance").GetDecimal();
        }
        var first = await Add(today.AddDays(-2), 100m);
        (await client.PostAsJsonAsync("/api/finance-movements", new { cariAccountId = id, type = 1, amount = 30m })).EnsureSuccessStatusCode();
        Assert.Equal(70m, await Balance());
        var older = await Add(today.AddDays(-5), 40m);
        Assert.Equal(70m, await Balance());
        var latest = await Add(today, 150m);
        Assert.Equal(120m, await Balance());
        (await client.PutAsJsonAsync(items + $"/{older}", Row(today.AddDays(-5), 60m))).EnsureSuccessStatusCode();
        Assert.Equal(120m, await Balance());
        (await client.DeleteAsync(items + $"/{latest}")).EnsureSuccessStatusCode();
        Assert.Equal(70m, await Balance());
        (await client.DeleteAsync(items + $"/{first}")).EnsureSuccessStatusCode();
        Assert.Equal(30m, await Balance());
        (await client.DeleteAsync(items + $"/{older}")).EnsureSuccessStatusCode();
        Assert.Equal(-30m, await Balance());

        await Add(today, 200m);
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Veresiye");
        sheet.Cell(1, 1).Value = "Tarih";
        sheet.Cell(1, 2).Value = "Malzeme Açıklama";
        sheet.Cell(1, 3).Value = "Kalan Bakiye";
        sheet.Cell(2, 1).Value = today;
        sheet.Cell(2, 2).Value = "Aktarılan bakiye";
        sheet.Cell(2, 3).Value = 250m;
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(stream.ToArray()), "File", "balance.xlsx");
        form.Add(new StringContent("true"), "ReplaceExisting");
        using var import = await client.PostAsync(items + "/import-excel", form);
        Assert.True(import.IsSuccessStatusCode, await import.Content.ReadAsStringAsync());
        Assert.Equal(220m, await Balance());
        using var imported = JsonDocument.Parse(await client.GetStringAsync(items));
        Assert.Single(imported.RootElement.EnumerateArray());
    }

    [Fact]
    public async Task CariContactAndCommercialTermsPersistAcrossEdits()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        using var other = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(other, "demo.tier2", "Test123!"));
        using var created = await client.PostAsJsonAsync("/api/cari-accounts", new
        {
            code = "CONTACT-1", name = "Test Cari", type = 3, riskLimit = 15000m, maturityDays = 30,
            supplierLeadTimeDays = 12, phone = "0212 123 4567", email = "billing@example.com",
            address = "Test adresi", taxNumber = "1234567890", taxOffice = "Test dairesi",
            city = "İstanbul", contactPerson = "Test yetkilisi", notes = "İlk not"
        });
        created.EnsureSuccessStatusCode();
        var id = await created.Content.ReadFromJsonAsync<Guid>();
        var path = $"/api/cari-accounts/{id}";
        using var update = await client.PutAsJsonAsync(path, new
        {
            code = "CONTACT-1", name = "Test Cari Güncel", type = 3, riskLimit = 20000m,
            maturityDays = 45, supplierLeadTimeDays = 12, phone = "0212 123 4567", notes = "Yeni not"
        });
        update.EnsureSuccessStatusCode();
        using var detail = JsonDocument.Parse(await client.GetStringAsync(path));
        var record = detail.RootElement;
        Assert.Equal("billing@example.com", record.GetProperty("email").GetString());
        Assert.Equal("Test adresi", record.GetProperty("address").GetString());
        Assert.Equal("1234567890", record.GetProperty("taxNumber").GetString());
        Assert.Equal("Test dairesi", record.GetProperty("taxOffice").GetString());
        Assert.Equal("İstanbul", record.GetProperty("city").GetString());
        Assert.Equal("Test yetkilisi", record.GetProperty("contactPerson").GetString());
        Assert.Equal("Yeni not", record.GetProperty("notes").GetString());
        Assert.Equal(20000m, record.GetProperty("riskLimit").GetDecimal());
        Assert.Equal(45, record.GetProperty("maturityDays").GetInt32());
        Assert.Equal(12, record.GetProperty("supplierLeadTimeDays").GetInt32());
        using var summary = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts/buyers/risk-summary?q=CONTACT-1"));
        Assert.Equal("billing@example.com", summary.RootElement.GetProperty("items")[0].GetProperty("email").GetString());
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.GetAsync(path)).StatusCode);
        using var invalid = await client.PutAsJsonAsync(path, new
        {
            code = "CONTACT-1", name = "Test Cari", type = 3, riskLimit = 20000m, maturityDays = 45,
            supplierLeadTimeDays = 12, email = "invalid-email", taxNumber = "123"
        });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, invalid.StatusCode);
        using var clear = await client.PutAsJsonAsync(path, new
        {
            code = "CONTACT-1", name = "Test Cari", type = 3, riskLimit = 20000m, maturityDays = 45,
            supplierLeadTimeDays = 12, phone = "0212 123 4567", email = ""
        });
        clear.EnsureSuccessStatusCode();
        using var cleared = JsonDocument.Parse(await client.GetStringAsync(path));
        Assert.Equal(JsonValueKind.Null, cleared.RootElement.GetProperty("email").ValueKind);
        Assert.Equal("Yeni not", cleared.RootElement.GetProperty("notes").GetString());
    }

    [Fact]
    public async Task BuyerRiskTotalsIncludeAccountsOutsideDisplayedLimit()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var baseline = await client.GetFromJsonAsync<ERP.API.Contracts.CariAccounts.BuyerRiskSummaryResponse>("/api/cari-accounts/buyers/risk-summary");
        Assert.NotNull(baseline);
        foreach (var (code, amount) in new[] { ("RISK-A", 1000m), ("RISK-B", 2000m) })
        {
            using var create = await client.PostAsJsonAsync("/api/cari-accounts", new { code, name = code, type = 1, riskLimit = 100m, maturityDays = 10 });
            create.EnsureSuccessStatusCode();
            var id = await create.Content.ReadFromJsonAsync<Guid>();
            using var debt = await client.PostAsJsonAsync($"/api/cari-accounts/{id}/debt-items", new
            {
                transactionDate = DateTime.UtcNow.Date.AddDays(-40), materialDescription = "Test", quantity = 1,
                listPrice = amount, salePrice = amount, totalAmount = amount, payment = 0m, remainingBalance = amount
            });
            debt.EnsureSuccessStatusCode();
        }
        var result = await client.GetFromJsonAsync<ERP.API.Contracts.CariAccounts.BuyerRiskSummaryResponse>("/api/cari-accounts/buyers/risk-summary?limit=1");
        Assert.NotNull(result);
        Assert.Single(result.Items);
        Assert.Equal(baseline.TotalBuyerCount + 2, result.TotalBuyerCount);
        Assert.Equal(baseline.RiskyBuyerCount + 2, result.RiskyBuyerCount);
        Assert.Equal(baseline.CriticalBuyerCount + 2, result.CriticalBuyerCount);
        Assert.Equal(baseline.TotalOverdueAmount + 3000m, result.TotalOverdueAmount);
        var filtered = await client.GetFromJsonAsync<ERP.API.Contracts.CariAccounts.BuyerRiskSummaryResponse>("/api/cari-accounts/buyers/risk-summary?limit=1&page=2&q=RISK-&severity=critical");
        Assert.NotNull(filtered);
        Assert.Equal(2, filtered.FilteredBuyerCount);
        Assert.Equal(2, filtered.Page);
        Assert.False(filtered.HasMore);
        Assert.Equal("RISK-A", Assert.Single(filtered.Items).CariAccountCode);
        Assert.Equal(result.TotalOverdueAmount, filtered.TotalOverdueAmount);
    }

    [Fact]
    public async Task Export_Debt_Items_As_Excel_Should_Return_Xlsx_File()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var token = await LoginAsync(client, "demo", "Test123!");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var buyerId = await CreateBuyerAsync(client);
        var response = await client.GetAsync($"/api/cari-accounts/{buyerId}/debt-items/export-excel");
        response.EnsureSuccessStatusCode();

        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", response.Content.Headers.ContentType?.MediaType);

        var bytes = await response.Content.ReadAsByteArrayAsync();
        using var stream = new MemoryStream(bytes);
        using var workbook = new XLWorkbook(stream);
        var sheet = workbook.Worksheets.First();

        Assert.Equal("TransactionDate", sheet.Cell(1, 1).GetString());
        Assert.Equal("MaterialDescription", sheet.Cell(1, 2).GetString());
    }

    [Fact]
    public async Task Export_Debt_Items_As_Pdf_Should_Return_Pdf_File()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var token = await LoginAsync(client, "demo", "Test123!");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var buyerId = await CreateBuyerAsync(client);
        var response = await client.GetAsync($"/api/cari-accounts/{buyerId}/debt-items/export-pdf");
        response.EnsureSuccessStatusCode();

        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);

        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length > 100);
        Assert.Equal("%PDF-", System.Text.Encoding.ASCII.GetString(bytes, 0, 5));
    }

    private static async Task<Guid> CreateBuyerAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync("/api/cari-accounts", new
        {
            code = "EXPORT", name = "Rapor müşterisi", type = 1, riskLimit = 0, maturityDays = 0
        });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Guid>();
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
