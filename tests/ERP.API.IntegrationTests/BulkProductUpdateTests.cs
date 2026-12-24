using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Diagnostics;
using ERP.API.Contracts.StockMovements;
using ERP.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;
using Xunit.Abstractions;

namespace ERP.API.IntegrationTests;

public sealed class BulkProductUpdateTests(ITestOutputHelper output)
{
    [StockBenchmark]
    public async Task FilteredStockMovementLatency()
    {
        const int rowCount = 100_000;
        const int concurrency = 8;
        const int requestsPerClient = 20;
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        using var user = JsonDocument.Parse(await client.GetStringAsync("/api/auth/me"));
        var tenantId = user.RootElement.GetProperty("tenantId").GetGuid();
        var warehouseId = await CreateWarehouseAsync(client, await CreateBranchAsync(client, await CreateCompanyAsync(client)));
        var productId = await CreateProductAsync(client, "PERF-P01", "Test ürünü");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ErpDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH Digits AS (SELECT n FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) AS V(n)),
                Numbers AS (
                    SELECT a.n + b.n*10 + c.n*100 + d.n*1000 + e.n*10000 AS n
                    FROM Digits a CROSS JOIN Digits b CROSS JOIN Digits c CROSS JOIN Digits d CROSS JOIN Digits e
                )
                INSERT INTO StockMovements
                    (Id, TenantAccountId, WarehouseId, ProductId, Type, Reason, Quantity, UnitPrice, MovementDateUtc, ReferenceNo, CreatedAtUtc)
                SELECT NEWID(), {tenantId}, {warehouseId}, {productId}, 1, 1, 1, 5,
                    DATEADD(second, -n, SYSUTCDATETIME()), CONCAT('PERF-', n), SYSUTCDATETIME()
                FROM Numbers WHERE n < {rowCount}
                """);
        }

        var path = $"/api/stock-movements?warehouseId={warehouseId}&productId={productId}&q=perf&pageSize=50";
        async Task<double> ReadPage()
        {
            var started = Stopwatch.GetTimestamp();
            var page = await client.GetFromJsonAsync<ApplyStockMovementPage[]>(path);
            Assert.Equal(50, page?.Length);
            return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        async Task<double> ReadBalances()
        {
            var started = Stopwatch.GetTimestamp();
            var balances = await client.GetFromJsonAsync<StockBalanceSample[]>("/api/stock-movements/balances");
            Assert.Equal(rowCount, balances!.Single(row => row.ProductId == productId).Balance);
            return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        async Task Measure(string endpoint, Func<Task<double>> read)
        {
            for (var warmup = 0; warmup < concurrency; warmup++) await read();
            var concurrentClients = Enumerable.Range(0, concurrency).Select(async _ =>
            {
                var samples = new double[requestsPerClient];
                for (var index = 0; index < samples.Length; index++) samples[index] = await read();
                return samples;
            });
            var elapsed = (await Task.WhenAll(concurrentClients)).SelectMany(samples => samples).Order().ToArray();
            double Percentile(double percentile) => elapsed[(int)Math.Ceiling(elapsed.Length * percentile) - 1];
            output.WriteLine(FormattableString.Invariant(
                $"SQL Server LocalDB | Endpoint={endpoint} | Rows={rowCount} | Concurrency={concurrency} | Requests={elapsed.Length} | p50={Percentile(0.50):F1} ms | p95={Percentile(0.95):F1} ms | max={elapsed[^1]:F1} ms"));
        }

        await Measure("movements", ReadPage);
        await Measure("balances", ReadBalances);
    }

    private sealed record ApplyStockMovementPage(Guid Id);
    private sealed record StockBalanceSample(Guid ProductId, decimal Balance);

    [Fact]
    public async Task InactiveCariAccountsBlockNewTradeAndPreserveExistingOrders()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        using var other = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(other, "demo.tier2", "Test123!"));
        var warehouseId = await CreateWarehouseAsync(client, await CreateBranchAsync(client, await CreateCompanyAsync(client)));
        var productId = await CreateProductAsync(client, "STATUS-P", "Test ürün");
        using var create = await client.PostAsJsonAsync("/api/cari-accounts", new { code = "STATUS-C", name = "Test cari", type = 3 });
        create.EnsureSuccessStatusCode();
        var accountId = await DeserializeGuidAsync(create);
        var path = $"/api/cari-accounts/{accountId}";
        using var active = JsonDocument.Parse(await client.GetStringAsync(path));
        Assert.True(active.RootElement.GetProperty("isActive").GetBoolean());

        Task<HttpResponseMessage> Purchase(string orderNo) => client.PostAsJsonAsync("/api/purchase-orders", new
        {
            orderNo, warehouseId, supplierCariAccountId = accountId, items = new[] { new { productId, quantity = 10, unitPrice = 5 } }
        });
        Task<HttpResponseMessage> Sale(string orderNo) => client.PostAsJsonAsync("/api/sales-orders", new
        {
            orderNo, warehouseId, customerCariAccountId = accountId, items = new[] { new { productId, quantity = 1, unitPrice = 10 } }
        });
        using var existing = await Purchase("STATUS-EXISTING");
        existing.EnsureSuccessStatusCode();
        var orderId = await DeserializeGuidAsync(existing);
        var quotePayload = new
        {
            quoteNumber = "STATUS-Q", cariAccountId = accountId, customerName = "Test cari",
            validUntilUtc = DateTime.UtcNow.AddDays(7), items = new[] { new { productId, productName = "Test ürün", quantity = 1, unitPrice = 10 } }
        };
        using var existingQuote = await client.PostAsJsonAsync("/api/quotes", quotePayload);
        existingQuote.EnsureSuccessStatusCode();
        var quoteId = await DeserializeGuidAsync(existingQuote);

        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.PutAsJsonAsync(path + "/status", new { isActive = false })).StatusCode);
        (await client.PutAsJsonAsync(path + "/status", new { isActive = false })).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(path + "/status", new { isActive = false })).EnsureSuccessStatusCode();
        using var inactive = JsonDocument.Parse(await client.GetStringAsync(path));
        Assert.False(inactive.RootElement.GetProperty("isActive").GetBoolean());
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Purchase("STATUS-BLOCKED-P")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Sale("STATUS-BLOCKED-S")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/quotes/{quoteId}/convert-to-order", new { warehouseId })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/supplier-quote-requests", new
        {
            title = "Pasif tedarikçi denemesi", warehouseId, supplierCariAccountIds = new[] { accountId },
            items = new[] { new { productId, quantity = 1 } }
        })).StatusCode);
        using var hidden = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts/suppliers?q=STATUS-C&isActive=true"));
        Assert.Empty(hidden.RootElement.EnumerateArray());
        using var summary = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts/buyers/risk-summary?q=STATUS-C&isActive=false"));
        Assert.False(Assert.Single(summary.RootElement.GetProperty("items").EnumerateArray()).GetProperty("isActive").GetBoolean());

        (await client.PostAsync($"/api/purchase-orders/{orderId}/approve", null)).EnsureSuccessStatusCode();
        using var past = JsonDocument.Parse(await client.GetStringAsync(path));
        Assert.Equal(-50m, past.RootElement.GetProperty("currentBalance").GetDecimal());
        using var recommendations = JsonDocument.Parse(await client.GetStringAsync($"/api/purchase-orders/recommendations?warehouseId={warehouseId}&supplierCariAccountId={accountId}"));
        Assert.Empty(recommendations.RootElement.GetProperty("items").EnumerateArray());
        (await client.PutAsJsonAsync(path + "/status", new { isActive = true })).EnsureSuccessStatusCode();
        (await Sale("STATUS-REOPENED")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task PayrollPermissionIsExplicitAndRevokedWithoutRelogin()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var admin = factory.CreateClient();
        using var tenantUser = factory.CreateClient();
        using var other = factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(admin, "platform.admin", "Test123!"));
        tenantUser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(tenantUser, "demo", "Test123!"));
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(other, "demo.tier2", "Test123!"));
        using var user = JsonDocument.Parse(await tenantUser.GetStringAsync("/api/auth/me"));
        var userId = user.RootElement.GetProperty("userId").GetGuid();
        var permission = $"/api/platform-admin/users/{userId}/payroll-permission";
        const string access = "/api/payroll/access";
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await tenantUser.GetAsync(access)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await tenantUser.PutAsJsonAsync(permission, new { enabled = true })).StatusCode);
        (await admin.PutAsJsonAsync(permission, new { enabled = true })).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await tenantUser.GetAsync(access)).StatusCode);
        var branchId = await CreateBranchAsync(tenantUser, await CreateCompanyAsync(tenantUser));
        using var employee = await tenantUser.PostAsJsonAsync("/api/hr-assets/employees",
            new { employeeCode = "PAY-01", fullName = "Bordro Testi", department = "", title = "", phone = "", branchId });
        employee.EnsureSuccessStatusCode();
        using var card = JsonDocument.Parse(await employee.Content.ReadAsStringAsync());
        var payroll = $"/api/payroll/employees/{card.RootElement.GetProperty("id").GetGuid()}";
        var amounts = new { period = "2026-12-01", grossAmount = 1000m, deductions = 250m };
        (await tenantUser.PutAsJsonAsync(payroll, amounts)).EnsureSuccessStatusCode();
        (await tenantUser.PutAsJsonAsync(payroll, amounts)).EnsureSuccessStatusCode();
        using var listed = await tenantUser.GetAsync(payroll);
        listed.EnsureSuccessStatusCode();
        Assert.True(listed.Headers.CacheControl?.NoStore);
        using var records = JsonDocument.Parse(await listed.Content.ReadAsStringAsync());
        Assert.Equal(750m, Assert.Single(records.RootElement.EnumerateArray()).GetProperty("netAmount").GetDecimal());
        using var otherUser = JsonDocument.Parse(await other.GetStringAsync("/api/auth/me"));
        var otherPermission = $"/api/platform-admin/users/{otherUser.RootElement.GetProperty("userId").GetGuid()}/payroll-permission";
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await other.GetAsync(access)).StatusCode);
        (await admin.PutAsJsonAsync(otherPermission, new { enabled = true })).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.GetAsync(payroll)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await admin.GetAsync(access)).StatusCode);
        (await admin.PutAsJsonAsync(permission, new { enabled = false })).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await tenantUser.GetAsync(access)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await tenantUser.GetAsync(payroll)).StatusCode);
    }

    [Fact]
    public async Task EmployeeCardsPersistAndStayWithinTheirTenant()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        using var other = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(other, "demo.tier2", "Test123!"));
        var companyId = await CreateCompanyAsync(client);
        var branchId = await CreateBranchAsync(client, companyId);
        const string path = "/api/hr-assets/employees";
        var request = new { employeeCode = "PRS-01", fullName = "Deneme Personeli", department = "Depo", title = "Operatör", phone = "", branchId };
        using var create = await client.PostAsJsonAsync(path, request);
        Assert.Equal(System.Net.HttpStatusCode.Created, create.StatusCode);
        using var card = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        var id = card.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path, request)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await other.PostAsJsonAsync(path, request)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.PatchAsJsonAsync($"{path}/{id}/status", new { status = "Inactive" })).StatusCode);
        (await client.PatchAsJsonAsync($"{path}/{id}/status", new { status = "OnLeave" })).EnsureSuccessStatusCode();
        using var rows = JsonDocument.Parse(await client.GetStringAsync(path));
        var persisted = Assert.Single(rows.RootElement.EnumerateArray());
        Assert.Equal(branchId, persisted.GetProperty("branchId").GetGuid());
        Assert.Equal("OnLeave", persisted.GetProperty("status").GetString());
        using var isolated = JsonDocument.Parse(await other.GetStringAsync(path));
        Assert.Empty(isolated.RootElement.EnumerateArray());
        using var newAsset = await client.PostAsJsonAsync("/api/fixed-assets", new
        {
            name = "El terminali", category = "Demirbaş & IT", purchaseDate = DateOnly.FromDateTime(DateTime.UtcNow),
            purchaseCost = 100, usefulLifeYears = 3, method = "StraightLine", location = "Depo"
        });
        newAsset.EnsureSuccessStatusCode();
        using var asset = JsonDocument.Parse(await newAsset.Content.ReadAsStringAsync());
        var fixedAssetId = asset.RootElement.GetProperty("id").GetGuid();
        const string custodyPath = "/api/hr-assets/assets";
        Task<HttpResponseMessage> Assign() => client.PostAsJsonAsync(custodyPath, new { fixedAssetId, employeeId = id, serialNo = "SN01" });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await Assign()).StatusCode);
        (await client.PatchAsJsonAsync($"{path}/{id}/status", new { status = "Active" })).EnsureSuccessStatusCode();
        using var assigned = await Assign();
        Assert.Equal(System.Net.HttpStatusCode.Created, assigned.StatusCode);
        using var assignment = JsonDocument.Parse(await assigned.Content.ReadAsStringAsync());
        var assignmentId = assignment.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Assign()).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound,
            (await other.PatchAsJsonAsync($"{custodyPath}/{assignmentId}/status", new { status = "Returned" })).StatusCode);
        (await client.PatchAsJsonAsync($"{custodyPath}/{assignmentId}/status", new { status = "Returned" })).EnsureSuccessStatusCode();
        (await Assign()).EnsureSuccessStatusCode();
        using var history = JsonDocument.Parse(await client.GetStringAsync(custodyPath));
        Assert.Equal(2, history.RootElement.GetArrayLength());
        Assert.Single(history.RootElement.EnumerateArray(), row => row.GetProperty("status").GetString() == "Returned");
        var leavePath = $"{path}/{id}/leave";
        var grant = new { year = DateTime.UtcNow.Year, days = 5 };
        (await client.PostAsJsonAsync(leavePath + "/grants", grant)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync(leavePath + "/grants", grant)).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.GetAsync(leavePath)).StatusCode);
        async Task<Guid> RequestLeave(string startDate, string endDate, int days)
        {
            using var response = await client.PostAsJsonAsync(leavePath + "/requests", new { startDate, endDate, days });
            response.EnsureSuccessStatusCode();
            using var entry = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return entry.RootElement.GetProperty("id").GetGuid();
        }
        var firstLeave = await RequestLeave("2027-01-04", "2027-01-06", 3);
        var secondLeave = await RequestLeave("2027-01-11", "2027-01-13", 3);
        Task<HttpResponseMessage> Decide(Guid leave) => client.PatchAsJsonAsync($"{leavePath}/requests/{leave}", new { status = "Approved" });
        (await Decide(firstLeave)).EnsureSuccessStatusCode();
        (await Decide(firstLeave)).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Decide(secondLeave)).StatusCode);
        using var leaveOverview = JsonDocument.Parse(await client.GetStringAsync(leavePath));
        Assert.Equal(2m, leaveOverview.RootElement.GetProperty("balance").GetDecimal());
        Assert.Equal(3, leaveOverview.RootElement.GetProperty("entries").GetArrayLength());
        var newBranch = await CreateBranchAsync(client, companyId, "TRANSFER");
        var transfer = request with { branchId = newBranch, title = "Depo sorumlusu" };
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.PutAsJsonAsync($"{path}/{id}", transfer)).StatusCode);
        using var moved = await client.PutAsJsonAsync($"{path}/{id}", transfer);
        moved.EnsureSuccessStatusCode();
        using var updatedEmployee = JsonDocument.Parse(await moved.Content.ReadAsStringAsync());
        Assert.Equal(newBranch, updatedEmployee.RootElement.GetProperty("branchId").GetGuid());
        Assert.Equal("Active", updatedEmployee.RootElement.GetProperty("status").GetString());
        var cancelPath = $"{leavePath}/requests/{firstLeave}";
        (await client.PatchAsJsonAsync(cancelPath, new { status = "Cancelled" })).EnsureSuccessStatusCode();
        (await client.PatchAsJsonAsync(cancelPath, new { status = "Cancelled" })).EnsureSuccessStatusCode();
        using var restored = JsonDocument.Parse(await client.GetStringAsync(leavePath));
        Assert.Equal(5m, restored.RootElement.GetProperty("balance").GetDecimal());
    }

    [Fact]
    public async Task FixedAssetDepreciationPersistsEachElapsedPeriodOnce()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        const string path = "/api/fixed-assets";
        using var create = await client.PostAsJsonAsync(path, new
        {
            name = "Depo rafı", category = "Depo Altyapı", purchaseDate = DateOnly.FromDateTime(DateTime.UtcNow.AddYears(-2)),
            purchaseCost = 100m, usefulLifeYears = 3, method = "StraightLine", location = "Merkez"
        });
        Assert.Equal(System.Net.HttpStatusCode.Created, create.StatusCode);
        using var card = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        var id = card.RootElement.GetProperty("id").GetGuid();
        Task<HttpResponseMessage> Post(int period) => client.PostAsJsonAsync($"{path}/{id}/depreciate", new { period });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Post(2)).StatusCode);
        (await Post(1)).EnsureSuccessStatusCode();
        (await Post(1)).EnsureSuccessStatusCode();
        (await Post(2)).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Post(3)).StatusCode);
        using var cards = JsonDocument.Parse(await client.GetStringAsync(path));
        var asset = Assert.Single(cards.RootElement.EnumerateArray());
        Assert.Equal(66.66m, asset.GetProperty("accumulatedDepreciation").GetDecimal());
        Assert.Equal(2, asset.GetProperty("depreciationHistory").GetArrayLength());
        async Task<Guid> Account(string code, int type)
        {
            using var response = await client.PostAsJsonAsync("/api/accounting/chart-of-accounts", new { code, name = code, type });
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var expenseAccountId = await Account("770.99", 5);
        var accumulatedAccountId = await Account("257.99", 1);
        var journalPath = $"{path}/{id}/depreciations/1/journal";
        async Task<Guid> CreateJournal()
        {
            using var response = await client.PostAsJsonAsync(journalPath, new { expenseAccountId, accumulatedAccountId });
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var journalId = await CreateJournal();
        Assert.Equal(journalId, await CreateJournal());
        using var journal = JsonDocument.Parse(await client.GetStringAsync($"/api/accounting/journal-entries/{journalId}"));
        var lines = journal.RootElement.GetProperty("lines").EnumerateArray().ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal(33.33m, lines.Sum(l => l.GetProperty("debit").GetDecimal()));
        Assert.Equal(33.33m, lines.Sum(l => l.GetProperty("credit").GetDecimal()));
        var reportPath = $"{path}/reconciliation?asOf={DateTime.UtcNow:yyyy-MM-dd}";
        using var beforePosting = JsonDocument.Parse(await client.GetStringAsync(reportPath));
        Assert.Equal(66.66m, beforePosting.RootElement.GetProperty("open").GetDecimal());
        Assert.Contains(beforePosting.RootElement.GetProperty("rows").EnumerateArray(),
            row => row.GetProperty("status").GetString() == "Draft");
        using var post = await client.PostAsync($"/api/accounting/journal-entries/{journalId}/post", null);
        post.EnsureSuccessStatusCode();
        using var afterPosting = JsonDocument.Parse(await client.GetStringAsync(reportPath));
        Assert.Equal(33.33m, afterPosting.RootElement.GetProperty("posted").GetDecimal());
        Assert.Equal(33.33m, afterPosting.RootElement.GetProperty("open").GetDecimal());
    }

    [Fact]
    public async Task ProductionRecipeStoresCatalogProductsAndCalculatesWasteAdjustedCost()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var outputId = await CreateProductAsync(client, "OUTPUT", "Mamul");
        var materialId = await CreateProductAsync(client, "MATERIAL", "Hammadde");
        const string path = "/api/production/boms";
        var recipe = new { code = "RECIPE", outputProductCode = "OUTPUT", estimatedMinutes = 10, isActive = true,
            ingredients = new[] { new { sku = "MATERIAL", quantityPerUnit = 2, unitCost = 5, wastePercent = 10 } } };
        using var created = await client.PostAsJsonAsync(path, recipe);
        Assert.Equal(System.Net.HttpStatusCode.Created, created.StatusCode);
        using var recipes = JsonDocument.Parse(await client.GetStringAsync(path));
        var persisted = Assert.Single(recipes.RootElement.EnumerateArray());
        Assert.Equal(11m, persisted.GetProperty("unitProductionCost").GetDecimal());
        Assert.Equal("Mamul", persisted.GetProperty("productName").GetString());
        Assert.Equal("Hammadde", persisted.GetProperty("ingredients")[0].GetProperty("materialName").GetString());
        using var duplicate = await client.PostAsJsonAsync(path, recipe);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, duplicate.StatusCode);
        var warehouseId = await CreateWarehouseAsync(client, await CreateBranchAsync(client, await CreateCompanyAsync(client)));
        using var order = await client.PostAsJsonAsync("/api/production/work-orders", new
        {
            bomId = persisted.GetProperty("id").GetGuid(), warehouseId, plannedQty = 3, assignedTo = "", plannedDate = "2026-12-15"
        });
        order.EnsureSuccessStatusCode();
        using var orderDoc = JsonDocument.Parse(await order.Content.ReadAsStringAsync());
        var statusPath = $"/api/production/work-orders/{orderDoc.RootElement.GetProperty("id").GetGuid()}/status";
        Task<HttpResponseMessage> SetStatus(string status) => client.PatchAsJsonAsync(statusPath, new { status });
        (await SetStatus("InProgress")).EnsureSuccessStatusCode();
        (await SetStatus("QualityCheck")).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await SetStatus("Completed")).StatusCode);
        (await client.PostAsJsonAsync("/api/products/bulk-stock-update", new
        {
            warehouseId, items = new[] { new { productId = materialId, quantityDelta = 10, unitPrice = 5 } }
        })).EnsureSuccessStatusCode();
        var batchId = Guid.NewGuid();
        Task<HttpResponseMessage> PostBatch(Guid requestId, decimal quantity, decimal? waste = null) =>
            client.PatchAsJsonAsync(statusPath, new { status = "Completed", quantity, requestId,
                actualWaste = waste.HasValue ? new Dictionary<Guid, decimal> { [materialId] = waste.Value } : null });
        using var partial = await PostBatch(batchId, 1, 0.5m);
        partial.EnsureSuccessStatusCode();
        using var partialDoc = JsonDocument.Parse(await partial.Content.ReadAsStringAsync());
        Assert.Equal(1, partialDoc.RootElement.GetProperty("completedQty").GetDecimal());
        Assert.Equal("QualityCheck", partialDoc.RootElement.GetProperty("status").GetString());
        (await PostBatch(batchId, 1, 0.5m)).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await PostBatch(batchId, 1, 0m)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await PostBatch(Guid.NewGuid(), 3)).StatusCode);
        (await PostBatch(Guid.NewGuid(), 2)).EnsureSuccessStatusCode();
        (await SetStatus("Completed")).EnsureSuccessStatusCode();
        using var balances = JsonDocument.Parse(await client.GetStringAsync("/api/stock-movements/balances"));
        decimal Balance(Guid product) => balances.RootElement.EnumerateArray().Single(x => x.GetProperty("productId").GetGuid() == product)
            .GetProperty("balance").GetDecimal();
        Assert.Equal(3.1m, Balance(materialId));
        Assert.Equal(3m, Balance(outputId));
        using var history = JsonDocument.Parse(await client.GetStringAsync(statusPath.Replace("/status", "/batches")));
        Assert.Equal(2, history.RootElement.GetArrayLength());
        var firstBatch = history.RootElement.EnumerateArray().Single(row => row.GetProperty("id").GetGuid() == batchId);
        Assert.Equal(1m, firstBatch.GetProperty("quantity").GetDecimal());
        Assert.Equal(0.5m, firstBatch.GetProperty("actualWaste").GetProperty(materialId.ToString()).GetDecimal());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForeignFinanceMovementPostsAndReversesTryBalance(bool useSqlite)
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true, useSqlite: useSqlite);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var accountResponse = await client.PostAsJsonAsync("/api/cari-accounts", new { code = "FX-MOV", name = "Döviz cari", type = 1 });
        accountResponse.EnsureSuccessStatusCode();
        var buyer = await DeserializeGuidAsync(accountResponse);
        const string path = "/api/finance-movements";
        var request = new { cariAccountId = buyer, type = 1, amount = 10m, currency = "USD", exchangeRate = 32.125m };
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path, request with { exchangeRate = 0m })).StatusCode);
        var response = await client.PostAsJsonAsync(path, request);
        response.EnsureSuccessStatusCode();
        var id = await DeserializeGuidAsync(response);
        async Task<decimal> Balance()
        {
            using var account = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts/" + buyer));
            return account.RootElement.GetProperty("currentBalance").GetDecimal();
        }
        Assert.Equal(-321.25m, await Balance());
        using var record = JsonDocument.Parse(await client.GetStringAsync(path + "/" + id));
        Assert.Equal(321.25m, record.RootElement.GetProperty("amount").GetDecimal());
        Assert.Equal(10m, record.RootElement.GetProperty("originalAmount").GetDecimal());
        Assert.Equal("USD", record.RootElement.GetProperty("currency").GetString());
        Assert.Equal(32.125m, record.RootElement.GetProperty("exchangeRate").GetDecimal());
        (await client.PutAsJsonAsync(path + "/" + id, request with { amount = 12m })).EnsureSuccessStatusCode();
        Assert.Equal(-385.50m, await Balance());
        (await client.DeleteAsync(path + "/" + id)).EnsureSuccessStatusCode();
        Assert.Equal(0m, await Balance());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ForeignCollectionUpdatesTreasuryAndCariAndReversesBoth(int channel)
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        async Task<Guid> Create(string path, object body)
        {
            using var response = await client.PostAsJsonAsync(path, body);
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var buyer = await Create("/api/cari-accounts", new { code = "FX-COL", name = "Döviz cari", type = 1 });
        var treasury = channel == 1
            ? await Create("/api/accounting/cash-accounts", new { code = "FX-CASH", name = "USD kasa", currency = "USD" })
            : await Create("/api/accounting/bank-accounts", new { bankName = "USD banka", iban = "TR330006100519786457841326", currency = "USD" });
        var kind = channel == 1 ? "cash" : "bank";
        var request = new { cariAccountId = buyer, type = 1, amount = 100m, currency = "USD", exchangeRate = 32.125m, channel, treasuryAccountId = treasury };
        const string path = "/api/accounting/collections-payments";
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, request with { currency = "EUR" })).StatusCode);
        using var response = await client.PostAsJsonAsync(path, request);
        response.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(-3212.50m, result.RootElement.GetProperty("cariBalance").GetDecimal());
        Assert.Equal(100m, result.RootElement.GetProperty("treasuryBalance").GetDecimal());
        var financeId = result.RootElement.GetProperty("financeMovementId").GetGuid();
        var txId = result.RootElement.GetProperty(kind + "TransactionId").GetGuid();
        using var movement = JsonDocument.Parse(await client.GetStringAsync("/api/finance-movements/" + financeId));
        Assert.Equal(100m, movement.RootElement.GetProperty("originalAmount").GetDecimal());
        Assert.Equal("USD", movement.RootElement.GetProperty("currency").GetString());
        (await client.DeleteAsync("/api/accounting/" + kind + "-transactions/" + txId)).EnsureSuccessStatusCode();
        using var account = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts/" + buyer));
        Assert.Equal(0m, account.RootElement.GetProperty("currentBalance").GetDecimal());
        using var accounts = JsonDocument.Parse(await client.GetStringAsync("/api/accounting/" + kind + "-accounts"));
        Assert.Equal(0m, accounts.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == treasury).GetProperty("balance").GetDecimal());
    }

    [Theory]
    [InlineData("cash")]
    [InlineData("bank")]
    public async Task ForeignReconciliationMatchesOriginalAmountAndCurrency(string channel)
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        async Task<Guid> Create(string path, object body)
        {
            using var response = await client.PostAsJsonAsync(path, body);
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var buyer = await Create("/api/cari-accounts", new { code = "FX-MATCH", name = "Döviz cari", type = 1 });
        var request = new { cariAccountId = buyer, type = 1, amount = 100m, currency = "USD", exchangeRate = 32m };
        const string financePath = "/api/finance-movements";
        var movement = await Create(financePath, request);
        var wrong = await Create(financePath, request with { currency = "EUR" });
        var treasury = channel == "cash"
            ? await Create("/api/accounting/cash-accounts", new { code = "FX-CASH", name = "USD", currency = "USD" })
            : await Create("/api/accounting/bank-accounts", new { bankName = "USD", iban = "TR330006100519786457841326", currency = "USD" });
        var tx = await Create($"/api/accounting/{channel}-accounts/{treasury}/transactions", new { type = 1, amount = 100m });
        var path = $"/api/accounting/{channel}-transactions/{tx}";
        using var candidates = JsonDocument.Parse(await client.GetStringAsync(path + "/match-candidates"));
        Assert.Equal(movement, Assert.Single(candidates.RootElement.EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await client.PostAsync(path + "/match-finance-movement/" + wrong, null)).StatusCode);
        (await client.PostAsync(path + "/match-finance-movement/" + movement, null)).EnsureSuccessStatusCode();
        (await client.DeleteAsync(path + "/match-finance-movement")).EnsureSuccessStatusCode();
        using var restored = JsonDocument.Parse(await client.GetStringAsync(path + "/match-candidates"));
        Assert.Equal(movement, Assert.Single(restored.RootElement.EnumerateArray()).GetProperty("id").GetGuid());
        using var account = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts/" + buyer));
        Assert.Equal(-6400m, account.RootElement.GetProperty("currentBalance").GetDecimal());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForeignOpenItemPartialSettlementReconcilesAndCanBeUndone(bool useSqlite)
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true, useSqlite: useSqlite);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        async Task<Guid> Create(string path, object body)
        {
            using var response = await client.PostAsJsonAsync(path, body);
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var buyer = await Create("/api/cari-accounts", new { code = "FX-OPEN", name = "Döviz cari", type = 1 });
        var path = $"/api/cari-accounts/{buyer}/open-items";
        var item = await Create(path, new { settlementType = 1, documentNo = "OPEN-1", documentDate = "2026-12-01", dueDate = "2026-12-31", currency = "USD", amount = 100m, exchangeRate = 30m });
        var movement = await Create("/api/finance-movements", new { cariAccountId = buyer, type = 1, currency = "USD", amount = 100m, exchangeRate = 32m });
        var allocationPath = $"{path}/{item}/settlements";
        async Task<Guid> Allocate(decimal amount)
        {
            using var response = await client.PostAsJsonAsync(allocationPath, new { financeMovementId = movement, amount });
            response.EnsureSuccessStatusCode();
            using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return payload.RootElement.GetProperty("id").GetGuid();
        }
        var first = await Allocate(40);
        var second = await Allocate(60);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(allocationPath, new { financeMovementId = movement, amount = 1 })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.DeleteAsync("/api/finance-movements/" + movement)).StatusCode);
        using var items = JsonDocument.Parse(await client.GetStringAsync(path));
        Assert.Equal(0m, Assert.Single(items.RootElement.EnumerateArray()).GetProperty("remainingAmount").GetDecimal());
        using var account = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts/" + buyer));
        Assert.Equal(0m, account.RootElement.GetProperty("currentBalance").GetDecimal());
        (await client.DeleteAsync(allocationPath + "/" + first)).EnsureSuccessStatusCode();
        (await client.DeleteAsync(allocationPath + "/" + second)).EnsureSuccessStatusCode();
        (await client.DeleteAsync("/api/finance-movements/" + movement)).EnsureSuccessStatusCode();
        (await client.DeleteAsync(path + "/" + item)).EnsureSuccessStatusCode();
        using var final = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts/" + buyer));
        Assert.Equal(0m, final.RootElement.GetProperty("currentBalance").GetDecimal());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForeignPurchaseInvoiceCreatesAndReversesOpenItem(bool useSqlite)
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true, useSqlite: useSqlite);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        using var cari = await client.PostAsJsonAsync("/api/cari-accounts", new { code = "FX-SUP", name = "Döviz tedarikçi", type = 2 });
        cari.EnsureSuccessStatusCode();
        var supplier = await DeserializeGuidAsync(cari);
        var product = await CreateProductAsync(client, "FX-INV", "Döviz ürünü");
        var invoiceRequest = new { invoiceNumber = "FX-001", invoiceType = 1, invoiceCategory = 3, cariAccountId = supplier,
            issueDate = "2026-12-01T00:00:00Z", dueDate = "2026-12-31T00:00:00Z", currency = "USD", exchangeRate = 32m,
            items = new[] { new { productId = product, quantity = 1, unitPrice = 100m, taxRate = 0m, discountRate = 0m } } };
        using var create = await client.PostAsJsonAsync("/api/invoices", invoiceRequest);
        create.EnsureSuccessStatusCode();
        using var invoice = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        var id = invoice.RootElement.GetProperty("id").GetGuid();
        var path = "/api/invoices/" + id;
        (await client.PostAsync(path + "/record-purchase", null)).EnsureSuccessStatusCode();
        (await client.PostAsync(path + "/record-purchase", null)).EnsureSuccessStatusCode();
        var itemsPath = $"/api/cari-accounts/{supplier}/open-items";
        using var openItems = JsonDocument.Parse(await client.GetStringAsync(itemsPath));
        var open = Assert.Single(openItems.RootElement.EnumerateArray());
        Assert.Equal(id, open.GetProperty("invoiceId").GetGuid());
        Assert.Equal(3200m, open.GetProperty("tryAmount").GetDecimal());
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.DeleteAsync(itemsPath + "/" + open.GetProperty("id").GetGuid())).StatusCode);
        using var account = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts/" + supplier));
        Assert.Equal(-3200m, account.RootElement.GetProperty("currentBalance").GetDecimal());
        (await client.PostAsJsonAsync(path + "/reopen-purchase", new { reason = "Düzeltme" })).EnsureSuccessStatusCode();
        using var cancelled = JsonDocument.Parse(await client.GetStringAsync(itemsPath));
        Assert.Empty(cancelled.RootElement.EnumerateArray());
        using var final = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts/" + supplier));
        Assert.Equal(0m, final.RootElement.GetProperty("currentBalance").GetDecimal());
        (await client.PostAsync(path + "/record-purchase", null)).EnsureSuccessStatusCode();
        using var reopened = JsonDocument.Parse(await client.GetStringAsync(itemsPath));
        Assert.Single(reopened.RootElement.EnumerateArray());
    }

    [Fact]
    public async Task OpenItemValuationUsesRemainingBookAmountAndReportsMissingRates()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        async Task<Guid> Create(string path, object body)
        {
            using var response = await client.PostAsJsonAsync(path, body);
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var buyer = await Create("/api/cari-accounts", new { code = "FX-VALUE", name = "Değerleme", type = 1 });
        var path = $"/api/cari-accounts/{buyer}/open-items";
        var open = await Create(path, new { settlementType = 1, documentNo = "VAL-1", documentDate = "2024-12-01", dueDate = "2024-12-31", currency = "USD", amount = 100m, exchangeRate = 30m });
        var finance = await Create("/api/finance-movements", new { cariAccountId = buyer, type = 1, amount = 40m, currency = "USD", exchangeRate = 32m });
        (await client.PostAsJsonAsync($"{path}/{open}/settlements", new { financeMovementId = finance, amount = 40m })).EnsureSuccessStatusCode();
        const string date = "?date=2024-12-31";
        using var missing = JsonDocument.Parse(await client.GetStringAsync(path + "/valuation" + date));
        Assert.Equal(1, missing.RootElement.GetProperty("missingRateCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, missing.RootElement.GetProperty("totalDifference").ValueKind);
        (await client.PutAsJsonAsync("/api/accounting/exchange-rates", new { rateDate = "2024-12-31", sourceCurrency = "USD", targetCurrency = "TRY", rate = 35m })).EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await client.GetStringAsync(path + "/valuation" + date));
        var row = Assert.Single(result.RootElement.GetProperty("rows").EnumerateArray());
        Assert.Equal(60m, row.GetProperty("remainingAmount").GetDecimal());
        Assert.Equal(1800m, row.GetProperty("bookedTryAmount").GetDecimal());
        Assert.Equal(2100m, row.GetProperty("valuedTryAmount").GetDecimal());
        Assert.Equal(300m, result.RootElement.GetProperty("totalDifference").GetDecimal());
    }

    [Theory]
    [InlineData(1, 1, 4)]
    [InlineData(2, 2, 5)]
    public async Task SettlementJournalIsBalancedAndReversalAllowsUndo(int direction, int cariLedgerType, int differenceLedgerType)
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        async Task<Guid> Create(string path, object body)
        {
            using var response = await client.PostAsJsonAsync(path, body);
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var cari = await Create("/api/cari-accounts", new { code = "FX-JRN", name = "Kur farkı", type = direction });
        var path = $"/api/cari-accounts/{cari}/open-items";
        var item = await Create(path, new { settlementType = direction, documentNo = "JRN-1", documentDate = "2024-12-01", dueDate = "2024-12-31", currency = "USD", amount = 100m, exchangeRate = 30m });
        var finance = await Create("/api/finance-movements", new { cariAccountId = cari, type = direction, amount = 100m, currency = "USD", exchangeRate = 32m });
        using var allocation = await client.PostAsJsonAsync($"{path}/{item}/settlements", new { financeMovementId = finance, amount = 100m });
        allocation.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await allocation.Content.ReadAsStringAsync());
        var settlement = body.RootElement.GetProperty("id").GetGuid();
        var cariLedger = await Create("/api/accounting/chart-of-accounts", new { code = "FX-CARI", name = "Cari", type = cariLedgerType });
        var differenceLedger = await Create("/api/accounting/chart-of-accounts", new { code = "FX-DIFF", name = "Kur farkı", type = differenceLedgerType });
        var settlementPath = $"{path}/{item}/settlements/{settlement}";
        var journalRequest = new { cariAccountLedgerId = cariLedger, differenceLedgerId = differenceLedger, entryDate = DateTime.UtcNow.ToString("yyyy-MM-dd") };
        using var created = await client.PostAsJsonAsync(settlementPath + "/journal", journalRequest);
        created.EnsureSuccessStatusCode();
        var journal = await DeserializeGuidAsync(created);
        using var retry = await client.PostAsJsonAsync(settlementPath + "/journal", journalRequest);
        retry.EnsureSuccessStatusCode();
        Assert.Equal(journal, await DeserializeGuidAsync(retry));
        var journalPath = "/api/accounting/journal-entries/" + journal;
        using var entry = JsonDocument.Parse(await client.GetStringAsync(journalPath));
        var lines = entry.RootElement.GetProperty("lines").EnumerateArray().ToArray();
        Assert.Equal(200m, lines.Sum(x => x.GetProperty("debit").GetDecimal()));
        Assert.Equal(200m, lines.Sum(x => x.GetProperty("credit").GetDecimal()));
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.DeleteAsync(settlementPath)).StatusCode);
        (await client.PostAsync(journalPath + "/post", null)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync(journalPath + "/reverse", new { })).EnsureSuccessStatusCode();
        (await client.DeleteAsync(settlementPath)).EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WarehouseLotPlacementAndIssuePreservePhysicalStock(bool useSqlite)
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true, useSqlite: useSqlite);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var warehouse = await CreateWarehouseAsync(client, await CreateBranchAsync(client, await CreateCompanyAsync(client)));
        var product = await CreateProductAsync(client, "LOT-1", "Lotlu ürün");
        var path = $"/api/warehouses/{warehouse}/locations";
        async Task<Guid> Create(string url, object body)
        {
            using var response = await client.PostAsJsonAsync(url, body);
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var stock = new { warehouseId = warehouse, productId = product, type = 1, quantity = 10m, unitPrice = 20m };
        var input = await Create("/api/stock-movements", stock);
        var first = await Create(path, new { code = "A1", name = "İlk raf" });
        var second = await Create(path, new { code = "A2", name = "İkinci raf" });
        var lot = await Create(path + "/lots", new { productId = product, lotNo = "L1" });
        var placement = new { lotId = lot, targetLocationId = first, quantity = 8m };
        (await client.PostAsJsonAsync(path + "/placements", placement)).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path + "/placements", placement)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.DeleteAsync("/api/stock-movements/" + input)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/stock-movements", stock with { type = 2, quantity = 3m })).StatusCode);
        (await client.PostAsJsonAsync(path + "/placements", new { lotId = lot, sourceLocationId = first, targetLocationId = second, quantity = 4m })).EnsureSuccessStatusCode();
        var issue = await Create(path + "/issues", new { locationId = second, lotId = lot, quantity = 3m });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.DeleteAsync("/api/stock-movements/" + issue)).StatusCode);
        using var rows = JsonDocument.Parse(await client.GetStringAsync(path + "/balances"));
        Assert.Equal(5m, rows.RootElement.EnumerateArray().Sum(x => x.GetProperty("quantity").GetDecimal()));
        using var balances = JsonDocument.Parse(await client.GetStringAsync("/api/stock-movements/balances"));
        Assert.Equal(7m, balances.RootElement.EnumerateArray().Single(x => x.GetProperty("productId").GetGuid() == product).GetProperty("balance").GetDecimal());
        using var history = JsonDocument.Parse(await client.GetStringAsync(path + "/issues"));
        Assert.Equal("A2", Assert.Single(history.RootElement.EnumerateArray()).GetProperty("locationCode").GetString());
        using var other = factory.CreateClient();
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(other, "demo.tier2", "Test123!"));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.GetAsync(path + "/balances")).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LotReservationsProtectShelfStockUntilReleaseOrApproval(bool useSqlite)
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true, useSqlite: useSqlite);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var warehouse = await CreateWarehouseAsync(client, await CreateBranchAsync(client, await CreateCompanyAsync(client)));
        var product = await CreateProductAsync(client, "PICK-1", "Toplama");
        var path = $"/api/warehouses/{warehouse}/locations";
        async Task<Guid> Create(string url, object body)
        {
            using var response = await client.PostAsJsonAsync(url, body);
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var buyer = await Create("/api/cari-accounts", new { code = "PICK-C", name = "Alıcı", type = 1 });
        await Create("/api/stock-movements", new { warehouseId = warehouse, productId = product, type = 1, quantity = 10m, unitPrice = 20m });
        var shelf = await Create(path, new { code = "A", name = "Raf" });
        foreach (var lotNo in new[] { "L1", "L2" })
        {
            var lot = await Create(path + "/lots", new { productId = product, lotNo });
            (await client.PostAsJsonAsync(path + "/placements", new { lotId = lot, targetLocationId = shelf, quantity = 3m })).EnsureSuccessStatusCode();
        }
        async Task<Guid> Order(string number, decimal quantity) => await Create("/api/sales-orders", new {
            orderNo = number, warehouseId = warehouse, customerCariAccountId = buyer,
            items = new[] { new { productId = product, quantity, unitPrice = 20m } }
        });
        var order = await Order("PICK-OUT", 5);
        var other = await Order("PICK-OTHER", 5);
        var url = $"/api/sales-orders/{order}";
        using var candidates = JsonDocument.Parse(await client.GetStringAsync(url + "/picking"));
        var picks = candidates.RootElement.EnumerateArray().Select(x => new { balanceId = x.GetProperty("balanceId").GetGuid(), quantity = 2m }).ToArray();
        (await client.PutAsJsonAsync(url + "/lot-reservation", picks)).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(url + "/lot-reservation", picks)).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"/api/sales-orders/{other}/lot-reservation", picks)).StatusCode);
        using var remaining = JsonDocument.Parse(await client.GetStringAsync($"/api/sales-orders/{other}/picking"));
        Assert.All(remaining.RootElement.EnumerateArray(), row => Assert.Equal(1m, row.GetProperty("quantity").GetDecimal()));
        using var own = JsonDocument.Parse(await client.GetStringAsync(url + "/picking"));
        Assert.All(own.RootElement.EnumerateArray(), row => Assert.Equal(2m, row.GetProperty("reserved").GetDecimal()));
        using var balances = JsonDocument.Parse(await client.GetStringAsync(path + "/balances"));
        var lotId = balances.RootElement[0].GetProperty("lotId").GetGuid();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path + "/issues",
            new { locationId = shelf, lotId, quantity = 2m })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path + "/placements",
            new { sourceLocationId = shelf, lotId, quantity = 2m })).StatusCode);
        (await client.DeleteAsync(url + "/reservation")).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(url + "/lot-reservation", picks)).EnsureSuccessStatusCode();
        (await client.PostAsync(url + "/approve", null)).EnsureSuccessStatusCode();
        using var stock = JsonDocument.Parse(await client.GetStringAsync("/api/stock-movements/balances"));
        Assert.Equal(5m, stock.RootElement.EnumerateArray().Single(x => x.GetProperty("productId").GetGuid() == product).GetProperty("balance").GetDecimal());
        using var history = JsonDocument.Parse(await client.GetStringAsync(path + "/issues"));
        Assert.Equal(4m, history.RootElement.EnumerateArray().Sum(x => x.GetProperty("quantity").GetDecimal()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SalesPickingSplitsStockAndPreservesOtherReservations(bool useSqlite)
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true, useSqlite: useSqlite);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var warehouse = await CreateWarehouseAsync(client, await CreateBranchAsync(client, await CreateCompanyAsync(client)));
        var product = await CreateProductAsync(client, "PICK-1", "Toplama");
        var path = $"/api/warehouses/{warehouse}/locations";
        async Task<Guid> Create(string url, object body)
        {
            using var response = await client.PostAsJsonAsync(url, body);
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var buyer = await Create("/api/cari-accounts", new { code = "PICK-C", name = "Alıcı", type = 1 });
        await Create("/api/stock-movements", new { warehouseId = warehouse, productId = product, type = 1, quantity = 10m, unitPrice = 20m });
        var shelf = await Create(path, new { code = "A", name = "Raf" });
        foreach (var lotNo in new[] { "L1", "L2" })
        {
            var lot = await Create(path + "/lots", new { productId = product, lotNo });
            (await client.PostAsJsonAsync(path + "/placements", new { lotId = lot, targetLocationId = shelf, quantity = 3m })).EnsureSuccessStatusCode();
        }
        async Task<Guid> Order(string number, decimal quantity) => await Create("/api/sales-orders", new {
            orderNo = number, warehouseId = warehouse, customerCariAccountId = buyer,
            items = new[] { new { productId = product, quantity, unitPrice = 20m } }
        });
        var reserved = await Order("PICK-RES", 3);
        (await client.PutAsJsonAsync($"/api/sales-orders/{reserved}/reservation", new { })).EnsureSuccessStatusCode();
        var order = await Order("PICK-OUT", 6);
        var approval = $"/api/sales-orders/{order}/approve-with-picks";
        using var candidates = JsonDocument.Parse(await client.GetStringAsync($"/api/sales-orders/{order}/picking"));
        Assert.Equal(2, candidates.RootElement.GetArrayLength());
        Assert.Equal("A", candidates.RootElement[0].GetProperty("locationCode").GetString());
        using var balances = JsonDocument.Parse(await client.GetStringAsync(path + "/balances"));
        var picks = balances.RootElement.EnumerateArray().Select(x => new { balanceId = x.GetProperty("id").GetGuid(), quantity = 2m }).ToArray();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(approval, picks)).StatusCode);
        picks[0] = picks[0] with { quantity = 3m };
        (await client.PostAsJsonAsync(approval, picks)).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(approval, picks)).StatusCode);
        using var history = JsonDocument.Parse(await client.GetStringAsync(path + "/issues"));
        Assert.Equal(5m, history.RootElement.EnumerateArray().Sum(x => x.GetProperty("quantity").GetDecimal()));
        using var remaining = JsonDocument.Parse(await client.GetStringAsync(path + "/balances"));
        Assert.Equal(1m, Assert.Single(remaining.RootElement.EnumerateArray()).GetProperty("quantity").GetDecimal());
        (await client.PostAsync($"/api/sales-orders/{reserved}/approve", null)).EnsureSuccessStatusCode();
        using var stock = JsonDocument.Parse(await client.GetStringAsync("/api/stock-movements/balances"));
        Assert.Equal(1m, stock.RootElement.EnumerateArray().Single(x => x.GetProperty("productId").GetGuid() == product).GetProperty("balance").GetDecimal());
        using var account = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts/" + buyer));
        Assert.Equal(180m, account.RootElement.GetProperty("currentBalance").GetDecimal());

        var shipping = $"/api/sales-orders/{order}/shipments";
        using var initial = JsonDocument.Parse(await client.GetStringAsync(shipping));
        var line = initial.RootElement[0];
        var orderLineId = line.GetProperty("orderLineId").GetGuid();
        var sources = line.GetProperty("sources").EnumerateArray().ToArray();
        Assert.Equal(3, sources.Length);
        var secondLot = sources.Single(x => x.GetProperty("lotNo").GetString() == "L2");
        var sourceMovementId = secondLot.GetProperty("movementId").GetGuid();
        var shipmentId = Guid.NewGuid();
        Task<HttpResponseMessage> Ship(Guid id, decimal quantity, Guid? source = null) =>
            client.PostAsJsonAsync(shipping, new { requestId = id, lines = new[] { new { orderLineId, quantity, sourceMovementId = source } } });
        using var selected = await Ship(shipmentId, 1, sourceMovementId);
        Assert.Equal(System.Net.HttpStatusCode.Created, selected.StatusCode);
        using var excess = await Ship(Guid.NewGuid(), secondLot.GetProperty("quantity").GetDecimal(), sourceMovementId);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, excess.StatusCode);
        using var wrongSource = await Ship(Guid.NewGuid(), 1, Guid.NewGuid());
        Assert.Equal(System.Net.HttpStatusCode.Conflict, wrongSource.StatusCode);
        var rest = Guid.NewGuid();
        using var split = await Ship(rest, 5);
        Assert.Equal(System.Net.HttpStatusCode.Created, split.StatusCode);
        using var retry = await Ship(rest, 5);
        Assert.Equal(System.Net.HttpStatusCode.OK, retry.StatusCode);
        using var documents = JsonDocument.Parse(await client.GetStringAsync(shipping + "/documents"));
        var docs = documents.RootElement.EnumerateArray().ToDictionary(x => x.GetProperty("id").GetGuid());
        Assert.Equal(3, docs[rest].GetProperty("lines").GetArrayLength());
        using var invoiceResponse = await client.PostAsJsonAsync($"/api/invoices/from-sales-order/{order}?waybillId={rest}", new { invoiceType = 2 });
        invoiceResponse.EnsureSuccessStatusCode();
        using var invoice = JsonDocument.Parse(await invoiceResponse.Content.ReadAsStringAsync());
        Assert.Equal(100m, invoice.RootElement.GetProperty("grandTotal").GetDecimal());
        var invoiceId = invoice.RootElement.GetProperty("id").GetGuid();
        using var invoiceItems = JsonDocument.Parse(await client.GetStringAsync($"/api/invoices/{invoiceId}/items"));
        Assert.Equal(5m, Assert.Single(invoiceItems.RootElement.EnumerateArray()).GetProperty("quantity").GetDecimal());
        var sent = docs[shipmentId].GetProperty("lines")[0];
        Assert.Equal(sourceMovementId, sent.GetProperty("sourceMovementId").GetGuid());
        (await client.PostAsync($"/api/waybills/{shipmentId}/deliver", null)).EnsureSuccessStatusCode();
        var returnKey = Guid.NewGuid();
        var returnPath = $"/api/returns/from-shipment-line/{sent.GetProperty("id").GetGuid()}";
        using var received = await client.PostAsJsonAsync(returnPath, new { requestId = returnKey, quantity = 1 });
        Assert.Equal(System.Net.HttpStatusCode.Created, received.StatusCode);
        using var duplicate = await client.PostAsJsonAsync(returnPath, new { requestId = returnKey, quantity = 1 });
        Assert.Equal(System.Net.HttpStatusCode.OK, duplicate.StatusCode);
        using var restored = JsonDocument.Parse(await client.GetStringAsync(path + "/balances"));
        var shelfRows = restored.RootElement.EnumerateArray().ToArray();
        Assert.Equal(2m, shelfRows.Sum(x => x.GetProperty("quantity").GetDecimal()));
        Assert.Equal(4m - secondLot.GetProperty("quantity").GetDecimal(), shelfRows.Single(x =>
            x.GetProperty("lotNo").GetString() == "L2").GetProperty("quantity").GetDecimal());
        using var finalStock = JsonDocument.Parse(await client.GetStringAsync("/api/stock-movements/balances"));
        Assert.Equal(2m, finalStock.RootElement.EnumerateArray().Single(x => x.GetProperty("productId").GetGuid() == product).GetProperty("balance").GetDecimal());
        using var finalAccount = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts/" + buyer));
        Assert.Equal(160m, finalAccount.RootElement.GetProperty("currentBalance").GetDecimal());
        var tracedLot = shelfRows.Single(x => x.GetProperty("lotNo").GetString() == "L2").GetProperty("lotId").GetGuid();
        using var trace = JsonDocument.Parse(await client.GetStringAsync(path + $"/lots/{tracedLot}/trace"));
        var shipments = trace.RootElement.GetProperty("shipments").EnumerateArray().ToArray();
        Assert.Equal(secondLot.GetProperty("quantity").GetDecimal(), shipments.Sum(x => x.GetProperty("quantity").GetDecimal()));
        var delivered = Assert.Single(shipments, x => x.GetProperty("delivered").GetBoolean());
        Assert.Equal("Alıcı", delivered.GetProperty("customerName").GetString());
        Assert.Equal(1m, delivered.GetProperty("returned").GetDecimal());
    }

    [Fact]
    public async Task ConcurrentLotReservationsRespectEachWarehouseCapacity()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var branch = await CreateBranchAsync(client, await CreateCompanyAsync(client));
        var product = await CreateProductAsync(client, "MULTI-LOT", "Ortak ürün");
        async Task<Guid> Create(string url, object body)
        {
            using var response = await client.PostAsJsonAsync(url, body);
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }

        var buyer = await Create("/api/cari-accounts", new { code = "MULTI-C", name = "Alıcı", type = 1 });
        var requests = new List<(Guid Warehouse, Guid Order, Guid Balance)>();
        var capacities = new Dictionary<Guid, int>();
        Guid lot = default;
        for (var index = 1; index <= 4; index++)
        {
            var warehouse = await CreateWarehouseAsync(client, branch, $"MULTI-{index}");
            var path = $"/api/warehouses/{warehouse}/locations";
            var shelf = await Create(path, new { code = "A1", name = "Raf" });
            if (lot == default) lot = await Create(path + "/lots", new { productId = product, lotNo = "L1" });
            var capacity = 2 * index;
            capacities.Add(warehouse, capacity);
            await Create("/api/stock-movements", new { warehouseId = warehouse, productId = product, type = 1, quantity = capacity, unitPrice = 20m });
            (await client.PostAsJsonAsync(path + "/placements", new { lotId = lot, targetLocationId = shelf, quantity = capacity })).EnsureSuccessStatusCode();
            using var balances = JsonDocument.Parse(await client.GetStringAsync(path + "/balances"));
            var balance = balances.RootElement[0].GetProperty("id").GetGuid();
            for (var n = 0; n < 12; n++)
            {
                var order = await Create("/api/sales-orders", new { orderNo = $"MULTI-{index}-{n}", warehouseId = warehouse,
                    customerCariAccountId = buyer, items = new[] { new { productId = product, quantity = 1m, unitPrice = 20m } } });
                requests.Add((warehouse, order, balance));
            }
        }

        var results = await Task.WhenAll(requests.Select(async request =>
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            using var response = await client.PutAsJsonAsync($"/api/sales-orders/{request.Order}/lot-reservation",
                new[] { new { balanceId = request.Balance, quantity = 1m } });
            var duration = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var reason = await response.Content.ReadAsStringAsync();
            return (request.Warehouse, response.StatusCode, Duration: duration, Reason: reason);
        }));
        var durations = results.Select(x => x.Duration).Order().ToArray();
        foreach (var group in results.GroupBy(x => x.Reason))
            output.WriteLine($"{group.Count()} responses: {group.Key}");
        Assert.All(results.Where(x => x.StatusCode == System.Net.HttpStatusCode.Conflict),
            x => Assert.Contains("Raf, lot, ürün veya kullanılabilir miktar uygun değil.", x.Reason));
        output.WriteLine($"48 requests, p95 {durations[45]:F1} ms, max {durations[^1]:F1} ms, status counts {string.Join(", ", results.GroupBy(x => x.StatusCode).Select(g => $"{g.Key}: {g.Count()}"))}");
        using var orders = JsonDocument.Parse(await client.GetStringAsync("/api/sales-orders"));
        foreach (var (warehouse, capacity) in capacities)
        {
            var group = results.Where(x => x.Warehouse == warehouse).ToArray();
            Assert.Equal(capacity, group.Count(x => x.StatusCode == System.Net.HttpStatusCode.NoContent));
            Assert.Equal(12 - capacity, group.Count(x => x.StatusCode == System.Net.HttpStatusCode.Conflict));
            Assert.Equal(capacity, orders.RootElement.EnumerateArray().Count(x =>
                x.GetProperty("warehouseId").GetGuid() == warehouse && x.GetProperty("stockReserved").GetBoolean()));
            using var stock = JsonDocument.Parse(await client.GetStringAsync($"/api/stock-movements/balances?warehouseId={warehouse}"));
            Assert.Equal(capacity, stock.RootElement.EnumerateArray().Single(x =>
                x.GetProperty("productId").GetGuid() == product).GetProperty("balance").GetDecimal());
        }
    }

    [Fact]
    public async Task ConcurrentReservationsCannotOversellTheSameStock()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var warehouse = await CreateWarehouseAsync(client, await CreateBranchAsync(client, await CreateCompanyAsync(client)));
        var product = await CreateProductAsync(client, "RES-RACE", "Ortak stok");
        using var buyerResponse = await client.PostAsJsonAsync("/api/cari-accounts", new { code = "RES-RACE", name = "Alıcı", type = 1 });
        buyerResponse.EnsureSuccessStatusCode();
        var buyer = await DeserializeGuidAsync(buyerResponse);
        (await client.PostAsJsonAsync("/api/stock-movements", new { warehouseId = warehouse, productId = product,
            type = 1, quantity = 10m, unitPrice = 20m })).EnsureSuccessStatusCode();
        var ids = new List<Guid>();
        for (var index = 0; index < 16; index++)
        {
            using var response = await client.PostAsJsonAsync("/api/sales-orders", new {
                orderNo = $"RES-RACE-{index}", warehouseId = warehouse, customerCariAccountId = buyer,
                items = new[] { new { productId = product, quantity = 2m, unitPrice = 20m } }
            });
            response.EnsureSuccessStatusCode();
            ids.Add(await DeserializeGuidAsync(response));
        }

        var elapsed = new System.Collections.Concurrent.ConcurrentBag<double>();
        var results = await Task.WhenAll(ids.Select(async id =>
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            using var response = await client.PutAsJsonAsync($"/api/sales-orders/{id}/reservation", new { });
            elapsed.Add(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            return response.StatusCode;
        }));
        output.WriteLine($"16 requests, p95 {elapsed.Order().ElementAt(15):F1} ms, statuses {string.Join(", ", results)}");
        Assert.Equal(5, results.Count(x => x == System.Net.HttpStatusCode.NoContent));
        Assert.Equal(11, results.Count(x => x == System.Net.HttpStatusCode.Conflict));
        using var orders = JsonDocument.Parse(await client.GetStringAsync("/api/sales-orders"));
        Assert.Equal(5, orders.RootElement.EnumerateArray().Count(x =>
            ids.Contains(x.GetProperty("id").GetGuid()) && x.GetProperty("stockReserved").GetBoolean()));
        using var balances = JsonDocument.Parse(await client.GetStringAsync("/api/stock-movements/balances"));
        Assert.Equal(10m, balances.RootElement.EnumerateArray().Single(x => x.GetProperty("productId").GetGuid() == product).GetProperty("balance").GetDecimal());
    }

    [Fact]
    public async Task SalesReservationProtectsAvailableStockAndIsConsumedOnApproval()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var warehouse = await CreateWarehouseAsync(client, await CreateBranchAsync(client, await CreateCompanyAsync(client)));
        var product = await CreateProductAsync(client, "RES-1", "Rezerve ürün");
        using var buyerResponse = await client.PostAsJsonAsync("/api/cari-accounts", new { code = "RES-CARI", name = "Alıcı", type = 1 });
        buyerResponse.EnsureSuccessStatusCode();
        var buyer = await DeserializeGuidAsync(buyerResponse);
        var stock = new { warehouseId = warehouse, productId = product, type = 1, quantity = 10m, unitPrice = 20m };
        (await client.PostAsJsonAsync("/api/stock-movements", stock)).EnsureSuccessStatusCode();
        async Task<Guid> Order(string number, decimal quantity)
        {
            using var response = await client.PostAsJsonAsync("/api/sales-orders", new { orderNo = number,
                warehouseId = warehouse, customerCariAccountId = buyer,
                items = new[] { new { productId = product, quantity, unitPrice = 20m } } });
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var first = await Order("RES-01", 7m);
        var second = await Order("RES-02", 4m);
        string Path(Guid id) => "/api/sales-orders/" + id;
        (await client.PutAsJsonAsync(Path(first) + "/reservation", new { })).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(Path(first) + "/reservation", new { })).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PutAsJsonAsync(Path(second) + "/reservation", new { })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsync(Path(second) + "/approve", null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/stock-movements", stock with { type = 2, quantity = 4m })).StatusCode);
        using var detail = JsonDocument.Parse(await client.GetStringAsync(Path(first)));
        Assert.True(detail.RootElement.GetProperty("stockReserved").GetBoolean());
        (await client.DeleteAsync(Path(first) + "/reservation")).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(Path(second) + "/reservation", new { })).EnsureSuccessStatusCode();
        (await client.PostAsync(Path(second) + "/approve", null)).EnsureSuccessStatusCode();
        using var balance = JsonDocument.Parse(await client.GetStringAsync("/api/stock-movements/balances"));
        Assert.Equal(6m, balance.RootElement.EnumerateArray().Single(row => row.GetProperty("productId").GetGuid() == product).GetProperty("balance").GetDecimal());
        using var approved = JsonDocument.Parse(await client.GetStringAsync(Path(second)));
        Assert.False(approved.RootElement.GetProperty("stockReserved").GetBoolean());
    }

    [Fact]
    public async Task BankStatementMatchIsUniqueAndCanBeUndone()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        async Task<Guid> Create(string path, object body)
        {
            using var response = await client.PostAsJsonAsync(path, body);
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }

        var buyer = await Create("/api/cari-accounts", new { code = "BANK-MATCH", name = "Mutabakat", type = 1, riskLimit = 0, maturityDays = 0 });
        var finance = await Create("/api/finance-movements", new { cariAccountId = buyer, type = 1, amount = 100 });
        var bank = await Create("/api/accounting/bank-accounts", new { bankName = "Test Bank", branchName = "Merkez", iban = "TR330006100519786457841326" });
        var bankPath = $"/api/accounting/bank-accounts/{bank}/transactions";
        var cash = await Create("/api/accounting/cash-accounts", new { code = "MATCH-CASH", name = "Kasa" });
        var cashPath = $"/api/accounting/cash-accounts/{cash}/transactions";
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(cashPath, new { type = 99, amount = 100 })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(bankPath, new { type = 1, amount = 100.001m })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(cashPath, new { type = 2, amount = 100, financeMovementId = finance })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(bankPath, new { type = 1, amount = 99, financeMovementId = finance })).StatusCode);
        var directFinance = await Create("/api/finance-movements", new { cariAccountId = buyer, type = 1, amount = 25 });
        var cashTransaction = await Create(cashPath, new { type = 1, amount = 25, financeMovementId = directFinance });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(bankPath, new { type = 1, amount = 25, financeMovementId = directFinance })).StatusCode);
        using var cashRows = JsonDocument.Parse(await client.GetStringAsync($"/api/accounting/cash-transactions?cashAccountId={cash}"));
        Assert.Equal(buyer, cashRows.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == cashTransaction).GetProperty("cariAccountId").GetGuid());

        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/accounting/cash-transactions/{cashTransaction}")).StatusCode);
        string CashMatchPath(Guid id) => $"/api/accounting/cash-transactions/{id}/match-finance-movement";
        (await client.DeleteAsync(CashMatchPath(cashTransaction))).EnsureSuccessStatusCode();
        using var cashCandidates = JsonDocument.Parse(await client.GetStringAsync($"/api/accounting/cash-transactions/{cashTransaction}/match-candidates"));
        Assert.Contains(cashCandidates.RootElement.EnumerateArray(), x => x.GetProperty("id").GetGuid() == directFinance);
        (await client.PostAsync(CashMatchPath(cashTransaction) + "/" + directFinance, null)).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/finance-movements/{directFinance}")).StatusCode);
        (await client.DeleteAsync(CashMatchPath(cashTransaction))).EnsureSuccessStatusCode();
        (await client.GetAsync($"/api/finance-movements/{directFinance}")).EnsureSuccessStatusCode();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Create(cashPath, new { type = 1, amount = 10 })));
        using var cashAccounts = JsonDocument.Parse(await client.GetStringAsync("/api/accounting/cash-accounts"));
        Assert.Equal(105m, cashAccounts.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == cash).GetProperty("balance").GetDecimal());

        var first = await Create(bankPath, new { type = 1, amount = 100 });
        var other = await Create(bankPath, new { type = 1, amount = 100 });
        string MatchPath(Guid id) => $"/api/accounting/bank-transactions/{id}/match-finance-movement";
        using var candidates = JsonDocument.Parse(await client.GetStringAsync($"/api/accounting/bank-transactions/{first}/match-candidates"));
        Assert.Contains(candidates.RootElement.EnumerateArray(), x => x.GetProperty("id").GetGuid() == finance);
        (await client.PostAsync(MatchPath(first) + "/" + finance, null)).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsync(MatchPath(other) + "/" + finance, null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/finance-movements/{finance}")).StatusCode);
        (await client.DeleteAsync(MatchPath(first))).EnsureSuccessStatusCode();
        (await client.PostAsync(MatchPath(other) + "/" + finance, null)).EnsureSuccessStatusCode();
        var rows = JsonDocument.Parse(await client.GetStringAsync($"/api/accounting/bank-transactions?bankAccountId={bank}"));
        Assert.Single(rows.RootElement.EnumerateArray(), x => x.GetProperty("isStatementMatch").GetBoolean());
        async Task<HttpResponseMessage> Import(string lines, bool preview = false)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent("Tarih;Referans;Tutar;Açıklama\n" + lines), "file", "ekstre.csv");
            return await client.PostAsync(bankPath.Replace("/transactions", "/statement-import") + $"?preview={preview}", form);
        }
        using var invalid = await Import("2026-12-01;R1;12,50;Giriş\ninvalid");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, invalid.StatusCode);
        const string statement = "2026-12-01;R1;12,50;Giriş\n2026-12-01;R2;-2,00;Çıkış";
        using var preview = await Import(statement, preview: true);
        preview.EnsureSuccessStatusCode();
        using var projected = JsonDocument.Parse(await preview.Content.ReadAsStringAsync());
        Assert.Equal(2, projected.RootElement.GetProperty("pending").GetInt32());
        Assert.Equal(200m, projected.RootElement.GetProperty("currentBalance").GetDecimal());
        Assert.Equal(210.50m, projected.RootElement.GetProperty("projectedBalance").GetDecimal());
        using var imported = await Import(statement);
        imported.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await imported.Content.ReadAsStringAsync());
        Assert.Equal(2, result.RootElement.GetProperty("imported").GetInt32());
        using var retry = await Import(statement);
        retry.EnsureSuccessStatusCode();
        using var repeated = JsonDocument.Parse(await retry.Content.ReadAsStringAsync());
        Assert.Equal(2, repeated.RootElement.GetProperty("skipped").GetInt32());
        using var conflicting = await Import("2026-12-01;R1;20,00;Farklı hareket");
        Assert.Equal(System.Net.HttpStatusCode.Conflict, conflicting.StatusCode);
        using var accounts = JsonDocument.Parse(await client.GetStringAsync("/api/accounting/bank-accounts"));
        Assert.Equal(210.50m, accounts.RootElement.EnumerateArray().Single(a => a.GetProperty("id").GetGuid() == bank)
            .GetProperty("balance").GetDecimal());
    }

    [Fact]
    public async Task TreasuryTransferPostsBothLegsOnceAndCancelsBoth()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        async Task<Guid> Create(string path, object body)
        {
            using var response = await client.PostAsJsonAsync(path, body);
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }

        var source = await Create("/api/accounting/cash-accounts", new { code = "VIR-SRC", name = "Kaynak", currency = "TRY" });
        var target = await Create("/api/accounting/bank-accounts", new { bankName = "Virman", branchName = "Merkez", iban = "TR330006100519786457841326", currency = "TRY" });
        var foreign = await Create("/api/accounting/cash-accounts", new { code = "VIR-USD", name = "USD", currency = "USD" });
        var path = "/api/accounting/treasury-transfers";
        await Create($"/api/accounting/cash-accounts/{source}/transactions", new { type = 1, amount = 1000 });
        var request = new { transferId = Guid.NewGuid(), sourceChannel = 1, sourceAccountId = source, targetChannel = 2, targetAccountId = target, amount = 125m, description = "Virman" };
        using var mismatch = await client.PostAsJsonAsync(path, request with { targetChannel = 1, targetAccountId = foreign });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, mismatch.StatusCode);
        (await client.PostAsJsonAsync(path, request)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync(path, request)).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path, request with { amount = 200 })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/accounting/cash-accounts/{source}/transactions", new { type = 3, amount = 100 })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"/api/accounting/cash-accounts/{source}", new { code = "VIR-SRC", name = "Kaynak", currency = "USD" })).StatusCode);

        async Task<decimal> Balance(string accountType, Guid id)
        {
            using var data = JsonDocument.Parse(await client.GetStringAsync($"/api/accounting/{accountType}-accounts"));
            return data.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id).GetProperty("balance").GetDecimal();
        }
        Assert.Equal(875m, await Balance("cash", source));
        Assert.Equal(125m, await Balance("bank", target));
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/accounting/bank-accounts/{target}")).StatusCode);
        using var cashRows = JsonDocument.Parse(await client.GetStringAsync($"/api/accounting/cash-transactions?cashAccountId={source}"));
        using var bankRows = JsonDocument.Parse(await client.GetStringAsync($"/api/accounting/bank-transactions?bankAccountId={target}"));
        var cashRow = cashRows.RootElement.EnumerateArray().Single(x => x.GetProperty("type").GetInt32() == 4);
        var bankRow = bankRows.RootElement.EnumerateArray().Single();
        Assert.Equal(request.transferId, cashRow.GetProperty("treasuryTransferId").GetGuid());
        Assert.Equal(request.transferId, bankRow.GetProperty("treasuryTransferId").GetGuid());
        Assert.Equal(3, bankRow.GetProperty("type").GetInt32());
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/accounting/cash-transactions/{cashRow.GetProperty("id").GetGuid()}")).StatusCode);
        (await client.DeleteAsync($"{path}/{request.transferId}")).EnsureSuccessStatusCode();
        (await client.DeleteAsync($"{path}/{request.transferId}")).EnsureSuccessStatusCode();
        Assert.Equal(1000m, await Balance("cash", source));
        Assert.Equal(0m, await Balance("bank", target));
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path, request)).StatusCode);
        var fxTransfer = new { transferId = Guid.NewGuid(), sourceChannel = 1, sourceAccountId = source, targetChannel = 1, targetAccountId = foreign, amount = 100m, exchangeRate = 0.03125m, description = "Döviz transferi" };
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, fxTransfer with { exchangeRate = 0m })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, fxTransfer with { exchangeRate = 0.000000001m })).StatusCode);
        (await client.PostAsJsonAsync(path, fxTransfer)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync(path, fxTransfer)).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path, fxTransfer with { exchangeRate = 0.03126m })).StatusCode);
        Assert.Equal(900m, await Balance("cash", source));
        Assert.Equal(3.13m, await Balance("cash", foreign));
        using var foreignRows = JsonDocument.Parse(await client.GetStringAsync($"/api/accounting/cash-transactions?cashAccountId={foreign}"));
        var foreignRow = foreignRows.RootElement.EnumerateArray().Single();
        Assert.Equal(0.03125m, foreignRow.GetProperty("treasuryExchangeRate").GetDecimal());
        Assert.Equal("TRY", foreignRow.GetProperty("treasurySourceCurrency").GetString());
        Assert.Equal("USD", foreignRow.GetProperty("treasuryTargetCurrency").GetString());
        (await client.DeleteAsync($"{path}/{fxTransfer.transferId}")).EnsureSuccessStatusCode();
        Assert.Equal(1000m, await Balance("cash", source));
        Assert.Equal(0m, await Balance("cash", foreign));
    }

    [Fact]
    public async Task CountRetryKeepsStockMovementsPostedAfterTheOriginalCount()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var branchId = await CreateBranchAsync(client, await CreateCompanyAsync(client));
        var warehouseId = await CreateWarehouseAsync(client, branchId);
        var productId = await CreateProductAsync(client, "COUNT-RETRY", "Sayım ürünü");
        var clientRequestId = Guid.NewGuid().ToString("N");
        Task<HttpResponseMessage> Apply(Guid warehouse) => client.PostAsJsonAsync("/api/stock-movements/inventory-count",
            new { warehouseId = warehouse, clientRequestId, referenceNo = new string('R', 80),
                items = new[] { new { productId, countedQuantity = 4, expectedQuantity = 0 } } });

        using var first = await Apply(warehouseId);
        first.EnsureSuccessStatusCode();
        using var added = await client.PostAsJsonAsync("/api/products/bulk-stock-update",
            new { warehouseId, movementDateUtc = DateTime.UtcNow.AddDays(-1), items = new[] { new { productId, quantityDelta = 2, unitPrice = 5 } } });
        added.EnsureSuccessStatusCode();
        using var retry = await Apply(warehouseId);
        retry.EnsureSuccessStatusCode();
        var count = await first.Content.ReadFromJsonAsync<ApplyInventoryCountResponse>();
        Assert.Equal(count, await retry.Content.ReadFromJsonAsync<ApplyInventoryCountResponse>());
        using var wrongWarehouse = await Apply(Guid.NewGuid());
        Assert.Equal(System.Net.HttpStatusCode.Conflict, wrongWarehouse.StatusCode);
        var otherProduct = await CreateProductAsync(client, "COUNT-OTHER", "İkinci ürün");
        using var stale = await client.PostAsJsonAsync("/api/stock-movements/inventory-count", new
        {
            warehouseId, clientRequestId = Guid.NewGuid().ToString("N"),
            items = new[]
            {
                new { productId = otherProduct, countedQuantity = 3, expectedQuantity = 0 },
                new { productId, countedQuantity = 4, expectedQuantity = 4 }
            }
        });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("COUNT-RETRY", await stale.Content.ReadAsStringAsync());
        using var stock = JsonDocument.Parse(await client.GetStringAsync("/api/stock-movements/balances"));
        Assert.DoesNotContain(stock.RootElement.EnumerateArray(), row => row.GetProperty("productId").GetGuid() == otherProduct);
        Assert.Equal(6, stock.RootElement.EnumerateArray().Single(x => x.GetProperty("productId").GetGuid() == productId)
            .GetProperty("balance").GetDecimal());
        using var history = JsonDocument.Parse(await client.GetStringAsync($"/api/stock-movements/inventory-count-sessions/{count!.SessionId}"));
        var item = history.RootElement.GetProperty("items")[0];
        Assert.Equal(4, item.GetProperty("differenceQuantity").GetDecimal());
        Assert.Equal(2, item.GetProperty("latePostedQuantity").GetDecimal());
    }

    [Fact]
    public async Task Dispatch_RetainsRemainingQuantityAndPostsStockOnlyOnApproval()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var warehouseId = await CreateWarehouseAsync(client, await CreateBranchAsync(client, await CreateCompanyAsync(client)));
        var productId = await CreateProductAsync(client, "SHIP-01", "Sevk ürünü");
        var buyer = await client.PostAsJsonAsync("/api/cari-accounts", new { code = "SEVK", name = "Sevk alıcısı", type = 1, riskLimit = 0, maturityDays = 0 });
        buyer.EnsureSuccessStatusCode();
        var buyerId = await DeserializeGuidAsync(buyer);
        (await client.PostAsJsonAsync("/api/products/bulk-stock-update", new { warehouseId, items = new[] { new { productId, quantityDelta = 10, unitPrice = 5 } } })).EnsureSuccessStatusCode();
        var order = await client.PostAsJsonAsync("/api/sales-orders", new { orderNo = "SEVK-01", warehouseId, customerCariAccountId = buyerId,
            items = new[] { new { productId, quantity = 8, unitPrice = 5 } } });
        order.EnsureSuccessStatusCode();
        var path = "/api/sales-orders/" + await DeserializeGuidAsync(order);
        (await client.PostAsync(path + "/approve", null)).EnsureSuccessStatusCode();
        using var initial = JsonDocument.Parse(await client.GetStringAsync(path + "/shipments"));
        var orderLineId = initial.RootElement[0].GetProperty("orderLineId").GetGuid();
        Task<HttpResponseMessage> Ship(Guid requestId, decimal quantity) => client.PostAsJsonAsync(path + "/shipments",
            new { requestId, lines = new[] { new { orderLineId, quantity } } });
        var key = Guid.NewGuid();
        Assert.Equal(System.Net.HttpStatusCode.Created, (await Ship(key, 3)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await Ship(key, 3)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Ship(Guid.NewGuid(), 6)).StatusCode);
        using var partial = JsonDocument.Parse(await client.GetStringAsync(path + "/shipments"));
        Assert.Equal(5, partial.RootElement[0].GetProperty("remaining").GetDecimal());
        var second = Guid.NewGuid();
        Assert.Equal(System.Net.HttpStatusCode.Created, (await Ship(second, 5)).StatusCode);
        var invoicePath = "/api/invoices/from-sales-order/" + await DeserializeGuidAsync(order);
        async Task<decimal> InvoiceShipment(Guid waybill)
        {
            using var response = await client.PostAsJsonAsync(invoicePath + "?waybillId=" + waybill, new { invoiceType = 2 });
            Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode);
            using var invoice = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(waybill, invoice.RootElement.GetProperty("waybillId").GetGuid());
            return invoice.RootElement.GetProperty("grandTotal").GetDecimal();
        }
        Assert.Equal(15, await InvoiceShipment(key));
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(invoicePath + "?waybillId=" + key, new { })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(invoicePath, new { })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsync("/api/waybills/" + key + "/cancel", null)).StatusCode);
        Assert.Equal(25, await InvoiceShipment(second));
        using var docs = JsonDocument.Parse(await client.GetStringAsync(path + "/shipments/documents"));
        Assert.Equal(2, docs.RootElement.GetArrayLength());
        Assert.All(docs.RootElement.EnumerateArray(), doc => Assert.NotEqual(Guid.Empty, doc.GetProperty("invoiceId").GetGuid()));
        var firstInvoice = docs.RootElement.EnumerateArray().Single(doc => doc.GetProperty("id").GetGuid() == key).GetProperty("invoiceId").GetGuid();
        (await client.PostAsJsonAsync($"/api/invoices/{firstInvoice}/cancel", new { reason = "Taslak düzeltmesi" })).EnsureSuccessStatusCode();
        Assert.Equal(15, await InvoiceShipment(key));
        using var account = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts/" + buyerId));
        Assert.Equal(40, account.RootElement.GetProperty("currentBalance").GetDecimal());
        using var full = JsonDocument.Parse(await client.GetStringAsync(path + "/shipments"));
        Assert.Equal(0, full.RootElement[0].GetProperty("remaining").GetDecimal());
        using var stock = JsonDocument.Parse(await client.GetStringAsync("/api/stock-movements/balances"));
        Assert.Equal(2, stock.RootElement.EnumerateArray().Single(x => x.GetProperty("productId").GetGuid() == productId).GetProperty("balance").GetDecimal());
        var shipmentLine = docs.RootElement.EnumerateArray().Single(doc => doc.GetProperty("id").GetGuid() == key)
            .GetProperty("lines")[0].GetProperty("id").GetGuid();
        var returnKey = Guid.NewGuid();
        Task<HttpResponseMessage> Receive(Guid requestId, decimal quantity) =>
            client.PostAsJsonAsync($"/api/returns/from-shipment-line/{shipmentLine}", new { requestId, quantity });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Receive(returnKey, 1)).StatusCode);
        (await client.PostAsync($"/api/waybills/{key}/deliver", null)).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Created, (await Receive(returnKey, 1)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await Receive(returnKey, 1)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Receive(Guid.NewGuid(), 3)).StatusCode);
        var returnInvoicePath = $"/api/invoices/from-return/{returnKey}";
        using var returnInvoiceResponse = await client.PostAsJsonAsync(returnInvoicePath, new { invoiceType = 2 });
        Assert.Equal(System.Net.HttpStatusCode.Created, returnInvoiceResponse.StatusCode);
        using var returnInvoice = JsonDocument.Parse(await returnInvoiceResponse.Content.ReadAsStringAsync());
        Assert.Equal(returnKey, returnInvoice.RootElement.GetProperty("returnId").GetGuid());
        Assert.Equal(5, returnInvoice.RootElement.GetProperty("grandTotal").GetDecimal());
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(returnInvoicePath, new { invoiceType = 2 })).StatusCode);
        using var updatedDocs = JsonDocument.Parse(await client.GetStringAsync(path + "/shipments/documents"));
        var receipt = updatedDocs.RootElement.EnumerateArray().Single(doc => doc.GetProperty("id").GetGuid() == key)
            .GetProperty("lines")[0].GetProperty("receipts")[0];
        Assert.Equal(returnInvoice.RootElement.GetProperty("id").GetGuid(), receipt.GetProperty("invoiceId").GetGuid());
        using var updatedAccount = JsonDocument.Parse(await client.GetStringAsync("/api/cari-accounts/" + buyerId));
        Assert.Equal(35, updatedAccount.RootElement.GetProperty("currentBalance").GetDecimal());
        using var updatedStock = JsonDocument.Parse(await client.GetStringAsync("/api/stock-movements/balances"));
        Assert.Equal(3, updatedStock.RootElement.EnumerateArray().Single(x => x.GetProperty("productId").GetGuid() == productId).GetProperty("balance").GetDecimal());
        var duplicateLines = await client.PostAsJsonAsync("/api/sales-orders", new
        {
            orderNo = "SEVK-02", warehouseId, customerCariAccountId = buyerId,
            items = new[] { new { productId, quantity = 3, unitPrice = 5 }, new { productId, quantity = 2, unitPrice = 7 } }
        });
        duplicateLines.EnsureSuccessStatusCode();
        var rejected = await client.PostAsync("/api/sales-orders/" + await DeserializeGuidAsync(duplicateLines) + "/approve", null);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, rejected.StatusCode);
        (await client.PostAsJsonAsync("/api/finance-movements", new { cariAccountId = buyerId, type = 1, amount = 10m, referenceNo = "TAHSIL-01" })).EnsureSuccessStatusCode();
        var overviewPath = $"/api/cari-accounts/{buyerId}/buyer-activity";
        using var overview = JsonDocument.Parse(await client.GetStringAsync(overviewPath + "?pageSize=1"));
        var overviewRoot = overview.RootElement;
        Assert.Equal(25m, overviewRoot.GetProperty("account").GetProperty("currentBalance").GetDecimal());
        using var reconciled = JsonDocument.Parse(await client.GetStringAsync($"/api/cari-accounts/{buyerId}/balance-reconciliation"));
        Assert.Equal(25m, reconciled.RootElement.GetProperty("calculatedBalance").GetDecimal());
        Assert.Equal(0m, reconciled.RootElement.GetProperty("difference").GetDecimal());
        Assert.True(overviewRoot.GetProperty("hasMoreOrders").GetBoolean());
        Assert.Equal("TAHSIL-01", Assert.Single(overviewRoot.GetProperty("finance").EnumerateArray()).GetProperty("referenceNo").GetString());
        Assert.Equal(5m, Assert.Single(overviewRoot.GetProperty("returns").EnumerateArray()).GetProperty("amount").GetDecimal());
        using var next = JsonDocument.Parse(await client.GetStringAsync(overviewPath + "?pageSize=1&ordersPage=2"));
        var approved = Assert.Single(next.RootElement.GetProperty("orders").EnumerateArray());
        Assert.Equal("SEVK-01", approved.GetProperty("orderNo").GetString());
        Assert.Equal(40m, approved.GetProperty("amount").GetDecimal());
        Assert.False(next.RootElement.GetProperty("hasMoreOrders").GetBoolean());
        using var other = factory.CreateClient();
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(other, "demo.tier2", "Test123!"));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.GetAsync(overviewPath)).StatusCode);
    }

    [Fact]
    public async Task ManualReturnsPostStockAndCariBalanceExactlyOnce()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var warehouseId = await CreateWarehouseAsync(client, await CreateBranchAsync(client, await CreateCompanyAsync(client)));
        var productId = await CreateProductAsync(client, "MANUAL-RT", "İade ürünü");
        using var account = await client.PostAsJsonAsync("/api/cari-accounts", new { code = "MANUAL-RT-C", name = "İade cari", type = 3 });
        account.EnsureSuccessStatusCode();
        var cariAccountId = await DeserializeGuidAsync(account);
        Task<HttpResponseMessage> CreateReturn(int type, decimal quantity, decimal unitPrice) => client.PostAsJsonAsync("/api/returns", new
        {
            type, cariAccountId, warehouseId, items = new[] { new { productId, quantity, unitPrice } }
        });
        async Task<Guid> Create(int type, decimal quantity, decimal unitPrice)
        {
            using var response = await CreateReturn(type, quantity, unitPrice);
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var purchase = await Create(2, 1m, 4m);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsync($"/api/returns/{purchase}/approve", null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await CreateReturn(1, 0.0001m, 5m)).StatusCode);
        var sale = await Create(1, 2m, 5m);
        (await client.PostAsync($"/api/returns/{sale}/approve", null)).EnsureSuccessStatusCode();
        (await client.PostAsync($"/api/returns/{sale}/approve", null)).EnsureSuccessStatusCode();
        (await client.PostAsync($"/api/returns/{purchase}/approve", null)).EnsureSuccessStatusCode();
        (await client.PostAsync($"/api/returns/{purchase}/approve", null)).EnsureSuccessStatusCode();
        using var balance = JsonDocument.Parse(await client.GetStringAsync($"/api/cari-accounts/{cariAccountId}/balance-reconciliation"));
        Assert.Equal(-6m, balance.RootElement.GetProperty("recordedBalance").GetDecimal());
        Assert.Equal(-6m, balance.RootElement.GetProperty("calculatedBalance").GetDecimal());
        Assert.Equal(10m, balance.RootElement.GetProperty("salesReturns").GetDecimal());
        Assert.Equal(4m, balance.RootElement.GetProperty("purchaseReturns").GetDecimal());
        Assert.Equal(0m, balance.RootElement.GetProperty("difference").GetDecimal());
        using var stock = JsonDocument.Parse(await client.GetStringAsync($"/api/stock-movements/balances?warehouseId={warehouseId}"));
        Assert.Equal(1m, Assert.Single(stock.RootElement.EnumerateArray(), x => x.GetProperty("productId").GetGuid() == productId).GetProperty("balance").GetDecimal());
        using var detail = JsonDocument.Parse(await client.GetStringAsync($"/api/returns/{sale}"));
        Assert.True(detail.RootElement.GetProperty("balancePosted").GetBoolean());
    }

    [Fact]
    public async Task Bulk_Price_And_Stock_Update_Should_Work_For_Current_Tenant()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var token = await LoginAsync(client, "demo", "Test123!");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var companyId = await CreateCompanyAsync(client);
        var branchId = await CreateBranchAsync(client, companyId);
        var warehouseId = await CreateWarehouseAsync(client, branchId);

        var firstProductId = await CreateProductAsync(client, $"BULK-P-{Guid.NewGuid():N}".Substring(0, 18), "Bulk Product 1");
        var secondProductId = await CreateProductAsync(client, $"BULK-P-{Guid.NewGuid():N}".Substring(0, 18), "Bulk Product 2");

        var bulkPriceResponse = await client.PostAsJsonAsync("/api/products/bulk-price-update", new
        {
            items = new[]
            {
                new { productId = firstProductId, defaultSalePrice = 99.50m },
                new { productId = secondProductId, defaultSalePrice = 149.75m }
            }
        });
        bulkPriceResponse.EnsureSuccessStatusCode();

        using (var priceDoc = JsonDocument.Parse(await bulkPriceResponse.Content.ReadAsStringAsync()))
        {
            var root = priceDoc.RootElement;
            Assert.Equal(2, root.GetProperty("requested").GetInt32());
            Assert.Equal(2, root.GetProperty("updated").GetInt32());
            Assert.Equal(0, root.GetProperty("notFound").GetInt32());
        }

        var productAfterPriceUpdate = await client.GetAsync($"/api/products/{firstProductId}");
        productAfterPriceUpdate.EnsureSuccessStatusCode();
        using (var productDoc = JsonDocument.Parse(await productAfterPriceUpdate.Content.ReadAsStringAsync()))
        {
            var price = productDoc.RootElement.GetProperty("defaultSalePrice").GetDecimal();
            Assert.Equal(99.50m, price);
        }

        var bulkStockResponse = await client.PostAsJsonAsync("/api/products/bulk-stock-update", new
        {
            warehouseId,
            referenceNo = $"BULK-STOCK-{DateTime.UtcNow:yyyyMMddHHmmss}",
            items = new[]
            {
                new { productId = firstProductId, quantityDelta = 10m, unitPrice = 50m },
                new { productId = secondProductId, quantityDelta = 6m, unitPrice = 70m }
            }
        });
        bulkStockResponse.EnsureSuccessStatusCode();

        using (var stockDoc = JsonDocument.Parse(await bulkStockResponse.Content.ReadAsStringAsync()))
        {
            var root = stockDoc.RootElement;
            Assert.Equal(2, root.GetProperty("requested").GetInt32());
            Assert.Equal(2, root.GetProperty("movementsCreated").GetInt32());
            Assert.Equal(0, root.GetProperty("notFound").GetInt32());
            Assert.Equal(0, root.GetProperty("skippedZeroQuantity").GetInt32());
        }

        var balancesResponse = await client.GetAsync("/api/stock-movements/balances");
        balancesResponse.EnsureSuccessStatusCode();
        using var balancesDoc = JsonDocument.Parse(await balancesResponse.Content.ReadAsStringAsync());
        var hasFirstProductBalance = balancesDoc.RootElement.EnumerateArray()
            .Any(x =>
                x.GetProperty("productId").GetGuid() == firstProductId &&
                x.GetProperty("balance").GetDecimal() >= 10m);

        Assert.True(hasFirstProductBalance);
        var secondWarehouseId = await CreateWarehouseAsync(client, branchId, "OTHER-WH");
        (await client.PostAsJsonAsync("/api/products/bulk-stock-update", new
        {
            warehouseId = secondWarehouseId, items = new[] { new { productId = firstProductId, quantityDelta = 2m, unitPrice = 50m } }
        })).EnsureSuccessStatusCode();
        using var secondWarehouse = JsonDocument.Parse(await client.GetStringAsync($"/api/stock-movements/balances?warehouseId={secondWarehouseId}"));
        var secondBalance = Assert.Single(secondWarehouse.RootElement.EnumerateArray());
        Assert.Equal(firstProductId, secondBalance.GetProperty("productId").GetGuid());
        Assert.Equal(2m, secondBalance.GetProperty("balance").GetDecimal());
        var movementList = $"/api/stock-movements?warehouseId={warehouseId}&q=bulk-stock&pageSize=1";
        using var firstPage = JsonDocument.Parse(await client.GetStringAsync(movementList + "&page=1"));
        using var secondPage = JsonDocument.Parse(await client.GetStringAsync(movementList + "&page=2"));
        var firstMovement = Assert.Single(firstPage.RootElement.EnumerateArray());
        var secondMovement = Assert.Single(secondPage.RootElement.EnumerateArray());
        Assert.NotEqual(firstMovement.GetProperty("id").GetGuid(), secondMovement.GetProperty("id").GetGuid());
        using var filtered = JsonDocument.Parse(await client.GetStringAsync(movementList + $"&productId={firstProductId}"));
        Assert.Equal(firstProductId, Assert.Single(filtered.RootElement.EnumerateArray()).GetProperty("productId").GetGuid());
        using var outside = JsonDocument.Parse(await client.GetStringAsync("/api/stock-movements?page=2147483647&pageSize=200"));
        Assert.Empty(outside.RootElement.EnumerateArray());
        var requestId = Guid.NewGuid();
        Task<HttpResponseMessage> Transfer(decimal quantity) => client.PostAsJsonAsync("/api/stock-movements/transfer", new
        {
            sourceWarehouseId = warehouseId, destinationWarehouseId = secondWarehouseId,
            productId = firstProductId, quantity, unitPrice = 50m, requestId
        });
        using var transfer = await Transfer(3);
        transfer.EnsureSuccessStatusCode();
        using var retry = await Transfer(3);
        retry.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await transfer.Content.ReadAsStringAsync());
        using var repeated = JsonDocument.Parse(await retry.Content.ReadAsStringAsync());
        var outgoingId = result.RootElement.GetProperty("outMovementId").GetGuid();
        Assert.Equal(outgoingId, repeated.RootElement.GetProperty("outMovementId").GetGuid());
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Transfer(4)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/stock-movements/{outgoingId}")).StatusCode);
        using var destination = JsonDocument.Parse(await client.GetStringAsync($"/api/stock-movements/balances?warehouseId={secondWarehouseId}"));
        Assert.Equal(5m, Assert.Single(destination.RootElement.EnumerateArray()).GetProperty("balance").GetDecimal());
        var reversePath = $"/api/stock-movements/transfer/{requestId}/reverse";
        using var reverse = await client.PostAsync(reversePath, null);
        reverse.EnsureSuccessStatusCode();
        using var reverseRetry = await client.PostAsync(reversePath, null);
        reverseRetry.EnsureSuccessStatusCode();
        Assert.Equal(await reverse.Content.ReadAsStringAsync(), await reverseRetry.Content.ReadAsStringAsync());
        using var restored = JsonDocument.Parse(await client.GetStringAsync($"/api/stock-movements/balances?warehouseId={secondWarehouseId}"));
        Assert.Equal(2m, Assert.Single(restored.RootElement.EnumerateArray()).GetProperty("balance").GetDecimal());
        (await client.PostAsJsonAsync("/api/products/bulk-stock-update", new
        {
            warehouseId = secondWarehouseId, items = new[] { new { productId = firstProductId, quantityDelta = -1.5m, unitPrice = 50m } }
        })).EnsureSuccessStatusCode();
        using var alerts = JsonDocument.Parse(await client.GetStringAsync($"/api/stock-movements/critical-alerts?warehouseId={secondWarehouseId}"));
        var alert = Assert.Single(alerts.RootElement.EnumerateArray());
        Assert.Equal(firstProductId, alert.GetProperty("productId").GetGuid());
        Assert.Equal(0.5m, alert.GetProperty("currentQuantity").GetDecimal());
        Assert.Equal(0.5m, alert.GetProperty("missingQuantity").GetDecimal());
        using var otherAlerts = JsonDocument.Parse(await client.GetStringAsync($"/api/stock-movements/critical-alerts?warehouseId={warehouseId}"));
        Assert.Empty(otherAlerts.RootElement.EnumerateArray());
        var newProduct = await CreateProductAsync(client, "ZERO-STOCK", "Stok girişi bekleyen ürün", warehouseId);
        await CreateProductAsync(client, "INACTIVE-STOCK", "Pasif ürün", warehouseId, isActive: false);
        using var emptyStockAlerts = JsonDocument.Parse(await client.GetStringAsync($"/api/stock-movements/critical-alerts?warehouseId={warehouseId}"));
        var zeroStock = Assert.Single(emptyStockAlerts.RootElement.EnumerateArray());
        Assert.Equal(newProduct, zeroStock.GetProperty("productId").GetGuid());
        Assert.Equal(0m, zeroStock.GetProperty("currentQuantity").GetDecimal());
        Assert.Equal(1m, zeroStock.GetProperty("missingQuantity").GetDecimal());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PurchaseReceiptTracesSupplierAndProtectsReservedShelfStock(bool useSqlite)
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true, useSqlite: useSqlite);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var branch = await CreateBranchAsync(client, await CreateCompanyAsync(client));
        var warehouseId = await CreateWarehouseAsync(client, branch);
        var otherWarehouse = await CreateWarehouseAsync(client, branch, "LOT-OTHER");
        var productId = await CreateProductAsync(client, "RCV-LOT", "Palet");
        async Task<Guid> Create(string url, object body)
        {
            using var response = await client.PostAsJsonAsync(url, body);
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var supplierCariAccountId = await Create("/api/cari-accounts", new { code = "RCV-S", name = "Tedarikçi", type = 2 });
        var buyer = await Create("/api/cari-accounts", new { code = "RCV-B", name = "Alıcı", type = 1 });
        var locations = $"/api/warehouses/{warehouseId}/locations";
        var shelf = await Create(locations, new { code = "A", name = "Raf" });
        var otherShelf = await Create($"/api/warehouses/{otherWarehouse}/locations", new { code = "A", name = "Raf" });
        var lotId = await Create(locations + "/lots", new { productId, lotNo = "LOT-A" });
        var expired = await Create(locations + "/lots", new { productId, lotNo = "OLD", expiryDate = "2020-01-01" });
        var items = new[] { new { productId, quantity = 5m, unitPrice = 10m } };
        var orderId = await Create("/api/purchase-orders", new { orderNo = "PO-LOT", warehouseId, supplierCariAccountId, items });
        var path = $"/api/purchase-orders/{orderId}";
        (await client.PostAsync(path + "/approve?receiveSeparately=true", null)).EnsureSuccessStatusCode();
        var receipts = path + "/receipts";
        using var progress = JsonDocument.Parse(await client.GetStringAsync(receipts));
        var orderLineId = progress.RootElement.GetProperty("lines")[0].GetProperty("orderLineId").GetGuid();
        Assert.Equal(shelf, progress.RootElement.GetProperty("locations")[0].GetProperty("id").GetGuid());
        var requestId = Guid.NewGuid();
        Task<HttpResponseMessage> Receive(Guid lot, Guid locationId) => client.PostAsJsonAsync(receipts, new
        {
            requestId, lines = new[] { new { orderLineId, quantity = 5m, lotId = lot, locationId } }
        });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Receive(lotId, otherShelf)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Receive(expired, shelf)).StatusCode);
        (await Receive(lotId, shelf)).EnsureSuccessStatusCode();
        (await Receive(lotId, shelf)).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Receive(expired, shelf)).StatusCode);
        using var posted = JsonDocument.Parse(await client.GetStringAsync(receipts));
        Assert.Equal("LOT-A", posted.RootElement.GetProperty("history")[0].GetProperty("lines")[0].GetProperty("lotNo").GetString());
        var tracePath = locations + $"/lots/{lotId}/trace";
        using var trace = JsonDocument.Parse(await client.GetStringAsync(tracePath));
        Assert.Equal("Tedarikçi", trace.RootElement.GetProperty("receipts")[0].GetProperty("supplierName").GetString());
        Assert.Equal(5m, trace.RootElement.GetProperty("stock")[0].GetProperty("quantity").GetDecimal());
        using var balances = JsonDocument.Parse(await client.GetStringAsync(locations + "/balances"));
        var balanceId = balances.RootElement[0].GetProperty("id").GetGuid();
        var salesOrder = await Create("/api/sales-orders", new { orderNo = "SO-LOT", warehouseId, customerCariAccountId = buyer, items });
        var sales = $"/api/sales-orders/{salesOrder}";
        (await client.PutAsJsonAsync(sales + "/lot-reservation", new[] { new { balanceId, quantity = 5m } })).EnsureSuccessStatusCode();
        var reverse = $"{receipts}/{requestId}/reverse";
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsync(reverse, null)).StatusCode);
        (await client.DeleteAsync(sales + "/reservation")).EnsureSuccessStatusCode();
        (await client.PostAsync(reverse, null)).EnsureSuccessStatusCode();
        (await client.PostAsync(reverse, null)).EnsureSuccessStatusCode();
        using var after = JsonDocument.Parse(await client.GetStringAsync(tracePath));
        Assert.Empty(after.RootElement.GetProperty("stock").EnumerateArray());
        Assert.True(after.RootElement.GetProperty("receipts")[0].GetProperty("reversed").GetBoolean());
        using var supplier = JsonDocument.Parse(await client.GetStringAsync($"/api/cari-accounts/{supplierCariAccountId}"));
        Assert.Equal(0m, supplier.RootElement.GetProperty("currentBalance").GetDecimal());
        using var other = factory.CreateClient();
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(other, "demo.tier2", "Test123!"));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.GetAsync(tracePath)).StatusCode);
    }

    [Fact]
    public async Task DeferredPurchaseApprovalPostsOnlyReceivedQuantities()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var warehouseId = await CreateWarehouseAsync(client, await CreateBranchAsync(client, await CreateCompanyAsync(client)));
        var productId = await CreateProductAsync(client, "RCV-P", "Palet", purchaseVatRate: 20m);
        using var supplier = await client.PostAsJsonAsync("/api/cari-accounts", new { code = "RCV-S", name = "Tedarikçi", type = 2 });
        supplier.EnsureSuccessStatusCode();
        var supplierCariAccountId = await DeserializeGuidAsync(supplier);
        using var order = await client.PostAsJsonAsync("/api/purchase-orders", new
        {
            orderNo = "RCV-PO", warehouseId, supplierCariAccountId,
            items = new[] { new { productId, quantity = 10, unitPrice = 5 } }
        });
        order.EnsureSuccessStatusCode();
        var orderId = await DeserializeGuidAsync(order);
        var path = $"/api/purchase-orders/{orderId}";
        (await client.PostAsync(path + "/approve?receiveSeparately=true", null)).EnsureSuccessStatusCode();
        var receipts = path + "/receipts";
        async Task<int> UninvoicedReceiptCount(Guid? warehouseFilter = null)
        {
            var queuePath = "/api/purchase-orders/uninvoiced-receipts" +
                (warehouseFilter.HasValue ? $"?warehouseId={warehouseFilter}" : "");
            using var queue = JsonDocument.Parse(await client.GetStringAsync(queuePath));
            return queue.RootElement.EnumerateArray().Where(row => row.GetProperty("orderId").GetGuid() == orderId)
                .Sum(row => row.GetProperty("pendingReceiptCount").GetInt32());
        }
        async Task<bool> IsPendingReceipt()
        {
            using var list = JsonDocument.Parse(await client.GetStringAsync("/api/purchase-orders"));
            return Assert.Single(list.RootElement.EnumerateArray(), row => row.GetProperty("id").GetGuid() == orderId)
                .GetProperty("hasPendingReceipt").GetBoolean();
        }
        Assert.True(await IsPendingReceipt());
        using var initial = JsonDocument.Parse(await client.GetStringAsync(receipts));
        Assert.True(initial.RootElement.GetProperty("receiveSeparately").GetBoolean());
        var line = Assert.Single(initial.RootElement.GetProperty("lines").EnumerateArray());
        var orderLineId = line.GetProperty("orderLineId").GetGuid();
        Assert.Equal(0m, line.GetProperty("received").GetDecimal());
        Assert.Empty(initial.RootElement.GetProperty("history").EnumerateArray());
        var balancePath = $"/api/stock-movements/balances?warehouseId={warehouseId}";
        using var noStock = JsonDocument.Parse(await client.GetStringAsync(balancePath));
        Assert.Empty(noStock.RootElement.EnumerateArray());
        var supplierPath = $"/api/cari-accounts/{supplierCariAccountId}";
        using var noDebt = JsonDocument.Parse(await client.GetStringAsync(supplierPath));
        Assert.Equal(0m, noDebt.RootElement.GetProperty("currentBalance").GetDecimal());

        Task<HttpResponseMessage> Receive(Guid requestId, decimal quantity) =>
            client.PostAsJsonAsync(receipts, new { requestId, lines = new[] { new { orderLineId, quantity } } });
        var key = Guid.NewGuid();
        (await Receive(key, 4)).EnsureSuccessStatusCode();
        (await Receive(key, 4)).EnsureSuccessStatusCode();
        Assert.Equal(1, await UninvoicedReceiptCount());
        Assert.Equal(1, await UninvoicedReceiptCount(warehouseId));
        Assert.Equal(0, await UninvoicedReceiptCount(Guid.NewGuid()));
        var invoicePath = $"/api/invoices/from-purchase-order/{orderId}";
        var invoiceRequest = new { invoiceNumber = "RCV-INV-P1", supplierLines = new[] { new { orderLineId, quantity = 3m, unitPrice = 6m } } };
        using var mismatch = await client.PostAsJsonAsync($"{invoicePath}?receiptId={key}", invoiceRequest);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, mismatch.StatusCode);
        using var differences = JsonDocument.Parse(await mismatch.Content.ReadAsStringAsync());
        var difference = Assert.Single(differences.RootElement.GetProperty("differences").EnumerateArray());
        Assert.Equal(4m, difference.GetProperty("expectedQuantity").GetDecimal());
        Assert.Equal(3m, difference.GetProperty("invoicedQuantity").GetDecimal());
        Assert.Equal(5m, difference.GetProperty("expectedUnitPrice").GetDecimal());
        Assert.Equal(6m, difference.GetProperty("invoicedUnitPrice").GetDecimal());
        var matchedLines = new[] { new { orderLineId, quantity = 4m, unitPrice = 5m, discountRate = 10m } };
        using var totalsMismatch = await client.PostAsJsonAsync($"{invoicePath}?receiptId={key}", new
        {
            invoiceRequest.invoiceNumber, supplierLines = matchedLines,
            supplierTotals = new { subtotal = 20m, discountTotal = 1m, taxTotal = 3m, grandTotal = 22m }
        });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, totalsMismatch.StatusCode);
        using var totals = JsonDocument.Parse(await totalsMismatch.Content.ReadAsStringAsync());
        Assert.Equal(2m, totals.RootElement.GetProperty("expectedTotals").GetProperty("discountTotal").GetDecimal());
        Assert.Equal(3.60m, totals.RootElement.GetProperty("expectedTotals").GetProperty("taxTotal").GetDecimal());
        using var partialInvoice = await client.PostAsJsonAsync($"{invoicePath}?receiptId={key}", new
        {
            invoiceRequest.invoiceNumber, supplierLines = matchedLines,
            supplierTotals = new { subtotal = 20m, discountTotal = 2m, taxTotal = 3.60m, grandTotal = 21.60m }
        });
        Assert.Equal(System.Net.HttpStatusCode.Created, partialInvoice.StatusCode);
        Assert.Equal(0, await UninvoicedReceiptCount());
        using var invoice = JsonDocument.Parse(await partialInvoice.Content.ReadAsStringAsync());
        Assert.Equal(key, invoice.RootElement.GetProperty("purchaseReceiptId").GetGuid());
        Assert.Equal(20m, invoice.RootElement.GetProperty("subtotal").GetDecimal());
        Assert.Equal(2m, invoice.RootElement.GetProperty("discountTotal").GetDecimal());
        Assert.Equal(3.60m, invoice.RootElement.GetProperty("taxTotal").GetDecimal());
        Assert.Equal(21.60m, invoice.RootElement.GetProperty("grandTotal").GetDecimal());
        var partialInvoiceId = invoice.RootElement.GetProperty("id").GetGuid();
        var partialInvoicePath = $"/api/invoices/{partialInvoiceId}";
        using var reconciled = await client.PostAsync(partialInvoicePath + "/record-purchase", null);
        reconciled.EnsureSuccessStatusCode();
        using var reconciliationBody = JsonDocument.Parse(await reconciled.Content.ReadAsStringAsync());
        Assert.True(reconciliationBody.RootElement.GetProperty("purchasePayableReconciled").GetBoolean());
        (await client.PostAsync(partialInvoicePath + "/record-purchase", null)).EnsureSuccessStatusCode();
        using var reconciledSupplier = JsonDocument.Parse(await client.GetStringAsync(supplierPath));
        Assert.Equal(-21.60m, reconciledSupplier.RootElement.GetProperty("currentBalance").GetDecimal());
        var purchasesPath = supplierPath + "/supplier-purchases?pageSize=1";
        using var overview = JsonDocument.Parse(await client.GetStringAsync(purchasesPath));
        Assert.Equal(-21.60m, overview.RootElement.GetProperty("account").GetProperty("currentBalance").GetDecimal());
        var purchaseRow = Assert.Single(overview.RootElement.GetProperty("orders").EnumerateArray());
        Assert.Equal(orderId, purchaseRow.GetProperty("id").GetGuid());
        Assert.Equal(50m, purchaseRow.GetProperty("orderedAmount").GetDecimal());
        Assert.Equal(20m, purchaseRow.GetProperty("receivedCost").GetDecimal());
        Assert.Equal(1.60m, purchaseRow.GetProperty("invoiceAdjustment").GetDecimal());
        Assert.Equal(21.60m, purchaseRow.GetProperty("accruedPayable").GetDecimal());
        using var balanceCheck = JsonDocument.Parse(await client.GetStringAsync(supplierPath + "/balance-reconciliation"));
        Assert.Equal(-21.60m, balanceCheck.RootElement.GetProperty("calculatedBalance").GetDecimal());
        Assert.Equal(0m, balanceCheck.RootElement.GetProperty("difference").GetDecimal());
        using var otherSupplierClient = factory.CreateClient();
        otherSupplierClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await LoginAsync(otherSupplierClient, "demo.tier2", "Test123!"));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await otherSupplierClient.GetAsync(purchasesPath)).StatusCode);
        (await client.PostAsJsonAsync(partialInvoicePath + "/reopen-purchase", new { reason = "Taslak düzeltme" })).EnsureSuccessStatusCode();
        using var reopenedSupplier = JsonDocument.Parse(await client.GetStringAsync(supplierPath));
        Assert.Equal(-20m, reopenedSupplier.RootElement.GetProperty("currentBalance").GetDecimal());
        Assert.Equal(System.Net.HttpStatusCode.Conflict,
            (await client.PostAsJsonAsync($"{invoicePath}?receiptId={key}", new { invoiceNumber = "RCV-INV-DUP" })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsync($"{receipts}/{key}/reverse", null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Receive(key, 3)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Receive(Guid.NewGuid(), 7)).StatusCode);
        using var partial = JsonDocument.Parse(await client.GetStringAsync(balancePath));
        Assert.Equal(4m, Assert.Single(partial.RootElement.EnumerateArray()).GetProperty("balance").GetDecimal());
        var finalKey = Guid.NewGuid();
        (await Receive(finalKey, 6)).EnsureSuccessStatusCode();
        Assert.Equal(1, await UninvoicedReceiptCount());
        Assert.False(await IsPendingReceipt());
        using var complete = JsonDocument.Parse(await client.GetStringAsync(receipts));
        Assert.Equal(10m, Assert.Single(complete.RootElement.GetProperty("lines").EnumerateArray()).GetProperty("received").GetDecimal());
        var history = complete.RootElement.GetProperty("history").EnumerateArray().ToArray();
        Assert.Equal(new[] { finalKey, key }, history.Select(entry => entry.GetProperty("id").GetGuid()));
        var firstReceipt = Assert.Single(history[1].GetProperty("lines").EnumerateArray());
        Assert.Equal(orderLineId, firstReceipt.GetProperty("orderLineId").GetGuid());
        Assert.Equal(productId, firstReceipt.GetProperty("productId").GetGuid());
        Assert.Equal(4m, firstReceipt.GetProperty("quantity").GetDecimal());
        Assert.Equal(5m, firstReceipt.GetProperty("unitPrice").GetDecimal());
        Assert.Equal("RCV-INV-P1", history[1].GetProperty("invoiceNumber").GetString());
        var invoiceReference = history[1].GetProperty("invoice");
        Assert.Equal(partialInvoiceId, invoiceReference.GetProperty("id").GetGuid());
        Assert.Equal(1, invoiceReference.GetProperty("invoiceType").GetInt32());
        using var secondInvoice = await client.PostAsJsonAsync($"{invoicePath}?receiptId={finalKey}", new { invoiceNumber = "RCV-INV-P2" });
        Assert.Equal(System.Net.HttpStatusCode.Created, secondInvoice.StatusCode);
        using var invoice2 = JsonDocument.Parse(await secondInvoice.Content.ReadAsStringAsync());
        Assert.Equal(30m, invoice2.RootElement.GetProperty("subtotal").GetDecimal());
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(invoicePath, new { invoiceNumber = "RCV-INV-FULL" })).StatusCode);
        (await client.DeleteAsync($"/api/invoices/{partialInvoiceId}")).EnsureSuccessStatusCode();
        (await client.DeleteAsync($"/api/invoices/{invoice2.RootElement.GetProperty("id").GetGuid()}")).EnsureSuccessStatusCode();
        Assert.Equal(2, await UninvoicedReceiptCount());
        using var queue = JsonDocument.Parse(await client.GetStringAsync("/api/purchase-orders/uninvoiced-receipts"));
        var queueEntry = Assert.Single(queue.RootElement.EnumerateArray());
        var oldest = queueEntry.GetProperty("oldestReceiptAtUtc").GetDateTime();
        Assert.Equal(history[1].GetProperty("receivedAtUtc").GetDateTime(), oldest);
        Assert.Equal(DateTimeKind.Utc, oldest.Kind);
        Assert.Equal(50m, queueEntry.GetProperty("pendingNetAmount").GetDecimal());
        using var supplierQueue = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/purchase-orders/uninvoiced-receipts?warehouseId={warehouseId}&supplierId={supplierCariAccountId}"));
        Assert.Equal(50m, Assert.Single(supplierQueue.RootElement.EnumerateArray()).GetProperty("pendingNetAmount").GetDecimal());
        using var otherSupplier = JsonDocument.Parse(await client.GetStringAsync($"/api/purchase-orders/uninvoiced-receipts?supplierId={Guid.NewGuid()}"));
        Assert.Empty(otherSupplier.RootElement.EnumerateArray());
        using var debt = JsonDocument.Parse(await client.GetStringAsync(supplierPath));
        Assert.Equal(-50m, debt.RootElement.GetProperty("currentBalance").GetDecimal());

        var reversePath = $"{receipts}/{key}/reverse";
        Task<HttpResponseMessage> AdjustStock(int quantityDelta) => client.PostAsJsonAsync("/api/products/bulk-stock-update",
            new { warehouseId, items = new[] { new { productId, quantityDelta, unitPrice = 5 } } });
        (await AdjustStock(-7)).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsync(reversePath, null)).StatusCode);
        (await AdjustStock(7)).EnsureSuccessStatusCode();
        (await client.PostAsync(reversePath, null)).EnsureSuccessStatusCode();
        (await client.PostAsync(reversePath, null)).EnsureSuccessStatusCode();
        Assert.True(await IsPendingReceipt());
        Assert.Equal(1, await UninvoicedReceiptCount());
        using var reversed = JsonDocument.Parse(await client.GetStringAsync(receipts));
        Assert.Equal(6m, Assert.Single(reversed.RootElement.GetProperty("lines").EnumerateArray()).GetProperty("received").GetDecimal());
        Assert.Equal(JsonValueKind.String, reversed.RootElement.GetProperty("history")[1].GetProperty("reversedAtUtc").ValueKind);
        Assert.Equal("demo", reversed.RootElement.GetProperty("history")[1].GetProperty("receivedByUserName").GetString());
        Assert.Equal("demo", reversed.RootElement.GetProperty("history")[1].GetProperty("reversedByUserName").GetString());
        using var reduced = JsonDocument.Parse(await client.GetStringAsync(balancePath));
        Assert.Equal(6m, Assert.Single(reduced.RootElement.EnumerateArray()).GetProperty("balance").GetDecimal());
        using var adjustedDebt = JsonDocument.Parse(await client.GetStringAsync(supplierPath));
        Assert.Equal(-30m, adjustedDebt.RootElement.GetProperty("currentBalance").GetDecimal());
        (await Receive(key, 4)).EnsureSuccessStatusCode();
        (await Receive(Guid.NewGuid(), 4)).EnsureSuccessStatusCode();
        using var fullInvoice = await client.PostAsJsonAsync($"/api/invoices/from-purchase-order/{orderId}", new { invoiceNumber = "RCV-INV-01" });
        fullInvoice.EnsureSuccessStatusCode();
        using var fullInvoiceBody = JsonDocument.Parse(await fullInvoice.Content.ReadAsStringAsync());
        var fullInvoicePath = $"/api/invoices/{fullInvoiceBody.RootElement.GetProperty("id").GetGuid()}";
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsync(fullInvoicePath + "/send", null)).StatusCode);
        using var recorded = await client.PostAsync(fullInvoicePath + "/record-purchase", null);
        recorded.EnsureSuccessStatusCode();
        using var recordedInvoice = JsonDocument.Parse(await recorded.Content.ReadAsStringAsync());
        Assert.Equal(3, recordedInvoice.RootElement.GetProperty("status").GetInt32());
        (await client.PostAsync(fullInvoicePath + "/record-purchase", null)).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await client.DeleteAsync(fullInvoicePath)).StatusCode);
        using var recordedBalance = JsonDocument.Parse(await client.GetStringAsync(supplierPath));
        Assert.Equal(-50m, recordedBalance.RootElement.GetProperty("currentBalance").GetDecimal());
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ErpDbContext>();
            var auditPath = fullInvoicePath["/api".Length..];
            Assert.Equal(1, await db.SystemActivityLogs.CountAsync(log => log.Path == auditPath && log.HttpMethod == "REGISTER"));
        }
        Assert.Equal(0, await UninvoicedReceiptCount());
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsync($"{receipts}/{finalKey}/reverse", null)).StatusCode);

        using var fractionalOrder = await client.PostAsJsonAsync("/api/purchase-orders", new
        {
            orderNo = "RCV-FRAC", warehouseId, supplierCariAccountId,
            items = new[] { new { productId, quantity = 0.006m, unitPrice = 5 } }
        });
        fractionalOrder.EnsureSuccessStatusCode();
        var fractionalOrderId = await DeserializeGuidAsync(fractionalOrder);
        var fractionalPath = $"/api/purchase-orders/{fractionalOrderId}";
        (await client.PostAsync(fractionalPath + "/approve?receiveSeparately=true", null)).EnsureSuccessStatusCode();
        using var fractionalProgress = JsonDocument.Parse(await client.GetStringAsync(fractionalPath + "/receipts"));
        var fractionalLineId = Assert.Single(fractionalProgress.RootElement.GetProperty("lines").EnumerateArray()).GetProperty("orderLineId").GetGuid();
        async Task<Guid> ReceiveFraction()
        {
            var receiptId = Guid.NewGuid();
            (await client.PostAsJsonAsync(fractionalPath + "/receipts", new
            {
                requestId = receiptId, lines = new[] { new { orderLineId = fractionalLineId, quantity = 0.003m } }
            })).EnsureSuccessStatusCode();
            return receiptId;
        }
        var fractionalReceipt = await ReceiveFraction();
        using var fractionInvoice = await client.PostAsJsonAsync(
            $"/api/invoices/from-purchase-order/{fractionalOrderId}?receiptId={fractionalReceipt}", new { invoiceNumber = "FRAC-INV" });
        fractionInvoice.EnsureSuccessStatusCode();
        using var fractionBody = JsonDocument.Parse(await fractionInvoice.Content.ReadAsStringAsync());
        var fractionInvoiceId = fractionBody.RootElement.GetProperty("id").GetGuid();
        (await client.PostAsync($"/api/invoices/{fractionInvoiceId}/record-purchase", null)).EnsureSuccessStatusCode();
        await ReceiveFraction();
        using var fractionalBalance = JsonDocument.Parse(await client.GetStringAsync(supplierPath));
        Assert.Equal(-50.04m, fractionalBalance.RootElement.GetProperty("currentBalance").GetDecimal());
    }

    [Fact]
    public async Task PurchaseApprovalRollsBackWhenNotificationCannotBeSaved()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var warehouseId = await CreateWarehouseAsync(client, await CreateBranchAsync(client, await CreateCompanyAsync(client)));
        var productId = await CreateProductAsync(client, "ROLL-P", "Palet");
        var secondProductId = await CreateProductAsync(client, "ROLL-P2", "Koli");
        using var supplier = await client.PostAsJsonAsync("/api/cari-accounts", new { code = "ROLL-S", name = "Tedarikçi", type = 2 });
        supplier.EnsureSuccessStatusCode();
        var supplierCariAccountId = await DeserializeGuidAsync(supplier);
        using var order = await client.PostAsJsonAsync("/api/purchase-orders", new
        {
            orderNo = "ROLL-PO", warehouseId, supplierCariAccountId,
            items = new[]
            {
                new { productId, quantity = 10, unitPrice = 5 },
                new { productId = secondProductId, quantity = 3, unitPrice = 10 }
            }
        });
        order.EnsureSuccessStatusCode();
        var orderId = await DeserializeGuidAsync(order);
        var approvePath = $"/api/purchase-orders/{orderId}/approve";
        var balancePath = $"/api/stock-movements/balances?warehouseId={warehouseId}";
        var supplierPath = $"/api/cari-accounts/{supplierCariAccountId}";

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ErpDbContext>();
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE UserNotifications ADD CONSTRAINT CK_TestRejectPurchaseApproval
                CHECK (Title <> N'Satin alma siparisi onaylandi')
            """);
        using var failed = await client.PostAsync(approvePath, null);
        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, failed.StatusCode);
        using var draft = JsonDocument.Parse(await client.GetStringAsync($"/api/purchase-orders/{orderId}"));
        Assert.Equal(1, draft.RootElement.GetProperty("status").GetInt32());
        using var emptyStock = JsonDocument.Parse(await client.GetStringAsync(balancePath));
        Assert.Empty(emptyStock.RootElement.EnumerateArray());
        using var unchanged = JsonDocument.Parse(await client.GetStringAsync(supplierPath));
        Assert.Equal(0m, unchanged.RootElement.GetProperty("currentBalance").GetDecimal());

        await db.Database.ExecuteSqlRawAsync("ALTER TABLE UserNotifications DROP CONSTRAINT CK_TestRejectPurchaseApproval");
        using var retry = await client.PostAsync(approvePath, null);
        retry.EnsureSuccessStatusCode();
        using var stock = JsonDocument.Parse(await client.GetStringAsync(balancePath));
        var quantities = stock.RootElement.EnumerateArray().ToDictionary(
            row => row.GetProperty("productId").GetGuid(), row => row.GetProperty("balance").GetDecimal());
        Assert.Equal(10m, quantities[productId]);
        Assert.Equal(3m, quantities[secondProductId]);
        using var updated = JsonDocument.Parse(await client.GetStringAsync(supplierPath));
        Assert.Equal(-80m, updated.RootElement.GetProperty("currentBalance").GetDecimal());
    }

    [Fact]
    public async Task PurchaseRecommendationIncludesLeadTimeAndDeductsDraftSupply()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var warehouseId = await CreateWarehouseAsync(client, await CreateBranchAsync(client, await CreateCompanyAsync(client)));
        var productId = await CreateProductAsync(client, "LEAD-01", "Tedarik süreli ürün");
        async Task<Guid> CreateCari(string code, int type, int supplierLeadTimeDays = 0)
        {
            using var response = await client.PostAsJsonAsync("/api/cari-accounts", new { code, name = code, type, supplierLeadTimeDays });
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }

        var supplierCariAccountId = await CreateCari("LEAD-SUP", 2, 5);
        var customerCariAccountId = await CreateCari("LEAD-BUY", 1);
        Task<HttpResponseMessage> Purchase(string orderNo, int quantity) => client.PostAsJsonAsync("/api/purchase-orders", new
        {
            orderNo, warehouseId, supplierCariAccountId, items = new[] { new { productId, quantity, unitPrice = 5 } }
        });
        using var purchase = await Purchase("LEAD-PO-1", 170);
        purchase.EnsureSuccessStatusCode();
        var purchaseId = await DeserializeGuidAsync(purchase);
        var approvePath = $"/api/purchase-orders/{purchaseId}/approve";
        var approvals = await Task.WhenAll(client.PostAsync(approvePath, null), client.PostAsync(approvePath, null));
        using var firstApproval = approvals[0];
        using var secondApproval = approvals[1];
        Assert.Single(approvals, response => response.StatusCode == System.Net.HttpStatusCode.NoContent);
        Assert.Single(approvals, response => response.StatusCode == System.Net.HttpStatusCode.Conflict);
        using var supplier = JsonDocument.Parse(await client.GetStringAsync($"/api/cari-accounts/{supplierCariAccountId}"));
        Assert.Equal(-850m, supplier.RootElement.GetProperty("currentBalance").GetDecimal());
        const string lookupPath = "/api/purchase-orders/by-number?orderNo=LEAD-PO-1";
        using var reference = JsonDocument.Parse(await client.GetStringAsync(lookupPath));
        Assert.Equal(purchaseId, reference.RootElement.GetProperty("id").GetGuid());
        Assert.Equal(warehouseId, reference.RootElement.GetProperty("warehouseId").GetGuid());
        Assert.Equal(supplierCariAccountId, reference.RootElement.GetProperty("supplierCariAccountId").GetGuid());
        using var other = factory.CreateClient();
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(other, "demo.tier2", "Test123!"));
        using var isolated = await other.GetAsync(lookupPath);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, isolated.StatusCode);

        using var sale = await client.PostAsJsonAsync("/api/sales-orders", new
        {
            orderNo = "LEAD-SO", warehouseId, customerCariAccountId,
            items = new[] { new { productId, quantity = 70, unitPrice = 10 } }
        });
        sale.EnsureSuccessStatusCode();
        var saleId = await DeserializeGuidAsync(sale);
        (await client.PostAsync($"/api/sales-orders/{saleId}/approve", null)).EnsureSuccessStatusCode();

        var path = $"/api/purchase-orders/recommendations?warehouseId={warehouseId}&analysisDays=7&coverageDays=7";
        using var recommendation = JsonDocument.Parse(await client.GetStringAsync(path));
        var item = Assert.Single(recommendation.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(100m, item.GetProperty("onHandQuantity").GetDecimal());
        Assert.Equal(12, item.GetProperty("planningDays").GetInt32());
        Assert.Equal(120m, item.GetProperty("targetStockLevel").GetDecimal());
        Assert.Equal(20m, item.GetProperty("recommendedOrderQuantity").GetDecimal());

        using var draft = await Purchase("LEAD-PO-2", 20);
        draft.EnsureSuccessStatusCode();
        using var covered = JsonDocument.Parse(await client.GetStringAsync(path));
        Assert.Empty(covered.RootElement.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task ProductDefaultWarehouseMustBelongToTheProductTenant()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        using var other = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(other, "demo.tier2", "Test123!"));
        var warehouse = await CreateWarehouseAsync(client, await CreateBranchAsync(client, await CreateCompanyAsync(client)));
        var foreignWarehouse = await CreateWarehouseAsync(other, await CreateBranchAsync(other, await CreateCompanyAsync(other)));
        var request = new { code = "DEPOT-01", name = "Depo testi", unit = "EA", defaultWarehouseId = (Guid?)foreignWarehouse };
        using var foreignCreate = await client.PostAsJsonAsync("/api/products", request);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, foreignCreate.StatusCode);
        using var unknownCreate = await client.PostAsJsonAsync("/api/products", request with { defaultWarehouseId = Guid.NewGuid() });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, unknownCreate.StatusCode);

        var product = await CreateProductAsync(client, request.code, request.name, warehouse);
        var path = $"/api/products/{product}";
        using var foreignUpdate = await client.PutAsJsonAsync(path, request);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, foreignUpdate.StatusCode);
        using var saved = JsonDocument.Parse(await client.GetStringAsync(path));
        Assert.Equal(warehouse, saved.RootElement.GetProperty("defaultWarehouseId").GetGuid());

        using var clear = await client.PutAsJsonAsync(path, request with { defaultWarehouseId = null });
        clear.EnsureSuccessStatusCode();
        using var cleared = JsonDocument.Parse(await client.GetStringAsync(path));
        Assert.Equal(JsonValueKind.Null, cleared.RootElement.GetProperty("defaultWarehouseId").ValueKind);
    }

    private static async Task<string> LoginAsync(HttpClient client, string userName, string password)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new { userName, password });
        response.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("accessToken").GetString()
            ?? throw new InvalidOperationException("Access token missing in login response.");
    }

    private static async Task<Guid> CreateCompanyAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/companies", new
        {
            code = $"CMP{DateTime.UtcNow:HHmmss}",
            name = "Bulk Company",
            taxNumber = $"T{DateTime.UtcNow:mmssfff}"
        });
        response.EnsureSuccessStatusCode();
        return await DeserializeGuidAsync(response);
    }

    private static async Task<Guid> CreateBranchAsync(HttpClient client, Guid companyId, string? code = null)
    {
        var response = await client.PostAsJsonAsync("/api/branches", new
        {
            companyId,
            code = code ?? $"BR{DateTime.UtcNow:HHmmss}",
            name = "Bulk Branch"
        });
        response.EnsureSuccessStatusCode();
        return await DeserializeGuidAsync(response);
    }

    private static async Task<Guid> CreateWarehouseAsync(HttpClient client, Guid branchId, string? code = null)
    {
        var response = await client.PostAsJsonAsync("/api/warehouses", new
        {
            branchId,
            code = code ?? $"WH{DateTime.UtcNow:HHmmss}",
            name = "Bulk Warehouse"
        });
        response.EnsureSuccessStatusCode();
        return await DeserializeGuidAsync(response);
    }

    private static async Task<Guid> CreateProductAsync(HttpClient client, string code, string name,
        Guid? defaultWarehouseId = null, bool isActive = true, decimal? purchaseVatRate = null)
    {
        var response = await client.PostAsJsonAsync("/api/products", new
        {
            code,
            name,
            defaultWarehouseId,
            purchaseVatRate,
            isActive,
            unit = "EA",
            category = "Bulk",
            barcodeEan13 = (string?)null,
            qrCode = (string?)null,
            defaultSalePrice = 12.5m,
            criticalStockLevel = 1m
        });
        response.EnsureSuccessStatusCode();
        return await DeserializeGuidAsync(response);
    }

    private static async Task<Guid> DeserializeGuidAsync(HttpResponseMessage response)
    {
        var payload = await response.Content.ReadAsStringAsync();
        var value = JsonSerializer.Deserialize<Guid>(payload);
        return value == Guid.Empty ? throw new InvalidOperationException("Expected a valid Guid response.") : value;
    }
}

public sealed class StockBenchmarkAttribute : FactAttribute
{
    public StockBenchmarkAttribute()
    {
        if (Environment.GetEnvironmentVariable("ERP_RUN_STOCK_BENCHMARK") != "1")
            Skip = "Enable ERP_RUN_STOCK_BENCHMARK=1 to seed and measure the isolated SQL Server test database.";
    }
}
