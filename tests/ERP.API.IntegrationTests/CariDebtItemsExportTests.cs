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
