using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ERP.API.IntegrationTests;

public sealed class AuthorizationAndTenantIsolationTests
{
    [Fact]
    public async Task Protected_Endpoint_Should_Return_Unauthorized_When_Auth_Is_Enforced()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/api/companies");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Protected_Endpoint_Should_Work_Without_Token_When_Auth_Is_Disabled()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: false);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/api/companies");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Tenant_User_Should_Not_Access_Platform_Admin_Endpoints()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var token = await LoginAsync(client, "demo", "Test123!");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("/api/platform-admin/subscribers");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Tenant_User_Should_Not_Access_Platform_Admin_Endpoints_When_Auth_Is_Disabled()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: false);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var token = await LoginAsync(client, "demo", "Test123!");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("/api/platform-admin/subscribers");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Platform_Admin_Endpoint_Should_Return_Unauthorized_Without_Token_When_Auth_Is_Disabled()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: false);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/api/platform-admin/subscribers");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Tenant_Isolation_Should_Prevent_Cross_Tenant_Product_Read()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var retailClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var wholesaleClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var retailToken = await LoginAsync(retailClient, "demo", "Test123!");
        var wholesaleToken = await LoginAsync(wholesaleClient, "demo.tier2", "Test123!");

        retailClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", retailToken);
        wholesaleClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", wholesaleToken);

        var createResponse = await retailClient.PostAsJsonAsync("/api/products", new
        {
            code = $"TENANT-P-{Guid.NewGuid():N}".Substring(0, 18),
            name = "Tenant Isolated Product",
            unit = "EA",
            category = "Test",
            barcodeEan13 = (string?)null,
            qrCode = (string?)null,
            defaultSalePrice = 18.75m,
            criticalStockLevel = 2m
        });

        createResponse.EnsureSuccessStatusCode();
        var createdProductId = await DeserializeGuidAsync(createResponse);

        var otherTenantRead = await wholesaleClient.GetAsync($"/api/products/{createdProductId}");
        Assert.Equal(HttpStatusCode.NotFound, otherTenantRead.StatusCode);

        wholesaleClient.DefaultRequestHeaders.Remove("X-Tenant-Code");
        wholesaleClient.DefaultRequestHeaders.Add("X-Tenant-Code", "demo-tier3");

        var bypassAttempt = await wholesaleClient.GetAsync($"/api/products/{createdProductId}");
        Assert.Equal(HttpStatusCode.NotFound, bypassAttempt.StatusCode);
    }

    [Fact]
    public async Task DailyExchangeRatesAreValidatedAndIsolatedByTenant()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var first = factory.CreateClient();
        using var second = factory.CreateClient();
        const string path = "/api/accounting/exchange-rates";
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync(path)).StatusCode);
        first.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(first, "demo", "Test123!"));
        second.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(second, "demo.tier2", "Test123!"));
        var rate = new { rateDate = "2026-12-20", sourceCurrency = "usd", targetCurrency = "try", rate = 35.12345678m };
        Assert.Equal(HttpStatusCode.BadRequest, (await first.PutAsJsonAsync(path, rate with { rate = 0m })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await first.PutAsJsonAsync(path, rate with { targetCurrency = "USD" })).StatusCode);
        (await first.PutAsJsonAsync(path, rate)).EnsureSuccessStatusCode();
        (await first.PutAsJsonAsync(path, rate with { rate = 36.125m })).EnsureSuccessStatusCode();
        using var own = JsonDocument.Parse(await first.GetStringAsync(path + "?from=2026-12-20&to=2026-12-20"));
        var row = own.RootElement.EnumerateArray().Single();
        Assert.Equal(36.125m, row.GetProperty("rate").GetDecimal());
        Assert.Equal("USD", row.GetProperty("sourceCurrency").GetString());
        using var other = JsonDocument.Parse(await second.GetStringAsync(path));
        Assert.Empty(other.RootElement.EnumerateArray());
        using var outOfDate = JsonDocument.Parse(await first.GetStringAsync(path + "?to=2026-12-19"));
        Assert.Empty(outOfDate.RootElement.EnumerateArray());
    }

    [Fact]
    public async Task OfficialExchangeRatesNormalizeUnitsAndVerifyBulletinDate()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var configured = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddHttpClient("TcmbExchangeRates")
                .ConfigurePrimaryHttpMessageHandler(() => new ExchangeRateHandler())));
        using var client = configured.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        const string path = "/api/accounting/exchange-rates/tcmb?date=";
        using var document = JsonDocument.Parse(await client.GetStringAsync(path + "2024-12-16"));
        var rate = document.RootElement.EnumerateArray().Single();
        Assert.Equal("JPY", rate.GetProperty("currency").GetString());
        Assert.Equal(0.225m, rate.GetProperty("buying").GetDecimal());
        Assert.Equal(0.23m, rate.GetProperty("selling").GetDecimal());
        Assert.Equal(HttpStatusCode.BadGateway, (await client.GetAsync(path + "2024-12-17")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path + "2024-12-18")).StatusCode);
    }

    private sealed class ExchangeRateHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("18122024.xml"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            Assert.Equal("www.tcmb.gov.tr", request.RequestUri.Host);
            Assert.StartsWith("/kurlar/202412/", request.RequestUri.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    <Tarih_Date Tarih="16.12.2024">
                        <Currency CurrencyCode="JPY"><Unit>100</Unit><ForexBuying>22.5</ForexBuying><ForexSelling>23</ForexSelling></Currency>
                    </Tarih_Date>
                    """)
            });
        }
    }

    private static async Task<string> LoginAsync(HttpClient client, string userName, string password)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new { userName, password });
        response.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("accessToken").GetString()
            ?? throw new InvalidOperationException("Access token missing in login response.");
    }

    private static async Task<Guid> DeserializeGuidAsync(HttpResponseMessage response)
    {
        var payload = await response.Content.ReadAsStringAsync();
        var value = JsonSerializer.Deserialize<Guid>(payload);
        return value == Guid.Empty ? throw new InvalidOperationException("Expected a valid Guid response.") : value;
    }
}
