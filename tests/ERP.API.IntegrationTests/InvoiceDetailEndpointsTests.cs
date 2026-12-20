using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace ERP.API.IntegrationTests;

public sealed class InvoiceDetailEndpointsTests
{
    [Fact]
    public async Task Invoice_Detail_Should_Return_Header_And_Items()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var token = await LoginAsync(client, "demo", "Test123!");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var ts = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        var productId = await CreateProductAsync(client, $"INV-P-{ts}", $"Invoice Product {ts}");
        var cariId = await CreateCariAsync(client, $"INV-C-{ts}", $"Invoice Cari {ts}");
        var invoiceId = await CreateInvoiceAsync(client, productId, cariId, $"INV-{ts}");

        using var send = await client.PostAsync($"/api/invoices/{invoiceId}/send", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, send.StatusCode);

        var detailResponse = await client.GetAsync($"/api/invoices/{invoiceId}/detail");
        detailResponse.EnsureSuccessStatusCode();

        using var detailDoc = JsonDocument.Parse(await detailResponse.Content.ReadAsStringAsync());
        var root = detailDoc.RootElement;

        Assert.Equal(invoiceId, root.GetProperty("invoice").GetProperty("id").GetGuid());
        Assert.True(root.GetProperty("items").GetArrayLength() >= 1);
        Assert.Equal("1234567890", root.GetProperty("invoice").GetProperty("taxNumber").GetString());
        Assert.Equal(1, root.GetProperty("invoice").GetProperty("status").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("invoice").GetProperty("gibResponseCode").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("invoice").GetProperty("ettn").ValueKind);
    }

    [Fact]
    public async Task PurchaseInvoiceNumberCanOnlyBeRecordedOncePerSupplier()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var productId = await CreateProductAsync(client, "DOC-1", "Stok kalemi");
        var supplier = await CreateCariAsync(client, "DOC-S1", "Tedarikçi 1");
        var otherSupplier = await CreateCariAsync(client, "DOC-S2", "Tedarikçi 2");
        var first = await CreateInvoiceAsync(client, productId, supplier, "ABC-001", category: 3);
        var duplicate = await CreateInvoiceAsync(client, productId, supplier, " abc-001 ", category: 3, invoiceType: 2);
        var other = await CreateInvoiceAsync(client, productId, otherSupplier, "ABC-001", category: 3);

        Task<HttpResponseMessage> Record(Guid id) => client.PostAsync($"/api/invoices/{id}/record-purchase", null);
        var results = await Task.WhenAll(Record(first), Record(duplicate));
        using var firstRequest = results[0];
        using var secondRequest = results[1];
        Assert.Single(results, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Single(results, response => response.StatusCode == HttpStatusCode.Conflict);

        var blockedId = firstRequest.IsSuccessStatusCode ? duplicate : first;
        using var retry = await Record(blockedId);
        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        Assert.Contains("daha önce kesinleştirilmiş", await retry.Content.ReadAsStringAsync());
        using var draft = JsonDocument.Parse(await client.GetStringAsync($"/api/invoices/{blockedId}"));
        Assert.Equal(1, draft.RootElement.GetProperty("status").GetInt32());

        using var differentSupplier = await Record(other);
        differentSupplier.EnsureSuccessStatusCode();

        var recordedId = firstRequest.IsSuccessStatusCode ? first : duplicate;
        using var detail = JsonDocument.Parse(await client.GetStringAsync($"/api/invoices/{recordedId}/detail"));
        Assert.True(detail.RootElement.GetProperty("canReopenPurchase").GetBoolean());
        Task<HttpResponseMessage> Reopen(Guid id, string reason) =>
            client.PostAsJsonAsync($"/api/invoices/{id}/reopen-purchase", new { reason });
        using var missingReason = await Reopen(recordedId, "  ");
        Assert.Equal(HttpStatusCode.BadRequest, missingReason.StatusCode);
        using var neverRecorded = await Reopen(blockedId, "Belge kontrolü");
        Assert.Equal(HttpStatusCode.Conflict, neverRecorded.StatusCode);
        using var reopened = await Reopen(recordedId, "Belge numarası düzeltilecek");
        reopened.EnsureSuccessStatusCode();
        using var reopenedBody = JsonDocument.Parse(await reopened.Content.ReadAsStringAsync());
        Assert.Equal(1, reopenedBody.RootElement.GetProperty("status").GetInt32());
        using var repeatedReopen = await Reopen(recordedId, "Belge numarası düzeltilecek");
        repeatedReopen.EnsureSuccessStatusCode();
        using var afterReopen = JsonDocument.Parse(await client.GetStringAsync($"/api/invoices/{recordedId}/detail"));
        Assert.False(afterReopen.RootElement.GetProperty("canReopenPurchase").GetBoolean());
        using var replacement = await Record(blockedId);
        replacement.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task RecordedPurchaseInvoiceCreatesBalancedLinkedJournal()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        var productId = await CreateProductAsync(client, "JRN-P", "Stok kalemi");
        var supplier = await CreateCariAsync(client, "JRN-S", "Tedarikçi");
        var previousDay = DateTime.UtcNow.Date.AddDays(-1);
        var path = $"/api/invoices/{await CreateInvoiceAsync(client, productId, supplier, "JRN-I", category: 3, issueDate: previousDay)}";
        var journalPath = path + "/purchase-journal";
        async Task<Guid> Account(string code, int type)
        {
            using var response = await client.PostAsJsonAsync("/api/accounting/chart-of-accounts", new { code, name = code, type });
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var purchaseAccountId = await Account("153.321", 1);
        var payableAccountId = await Account("320.321", 2);
        var vatAccountId = await Account("191.321", 1);
        var request = new { purchaseAccountId, payableAccountId, vatAccountId };
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(journalPath, request)).StatusCode);
        (await client.PostAsync(path + "/record-purchase", null)).EnsureSuccessStatusCode();
        var checklistPath = $"/api/accounting/periods/{previousDay.Year}/{previousDay.Month}/checklist";
        using var beforeJournal = JsonDocument.Parse(await client.GetStringAsync(checklistPath));
        Assert.Equal(1, beforeJournal.RootElement.GetProperty("pendingInvoiceCount").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(journalPath, request with { payableAccountId = purchaseAccountId })).StatusCode);

        async Task<Guid> CreateJournal()
        {
            using var response = await client.PostAsJsonAsync(journalPath, request);
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var id = await CreateJournal();
        Assert.Equal(id, await CreateJournal());
        var entryPath = $"/api/accounting/journal-entries/{id}";
        using var journal = JsonDocument.Parse(await client.GetStringAsync(entryPath));
        var lines = journal.RootElement.GetProperty("lines").EnumerateArray()
            .ToDictionary(line => line.GetProperty("chartOfAccountId").GetGuid());
        Assert.Equal(10.50m, lines[purchaseAccountId].GetProperty("debit").GetDecimal());
        Assert.Equal(2.10m, lines[vatAccountId].GetProperty("debit").GetDecimal());
        Assert.Equal(12.60m, lines[payableAccountId].GetProperty("credit").GetDecimal());
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PostAsJsonAsync(path + "/reopen-purchase", new { reason = "Düzeltme" })).StatusCode);
        (await client.DeleteAsync(entryPath)).EnsureSuccessStatusCode();
        var newId = await CreateJournal();
        Assert.NotEqual(id, newId);
        using var beforeChecklist = JsonDocument.Parse(await client.GetStringAsync(checklistPath));
        Assert.Equal(1, beforeChecklist.RootElement.GetProperty("draftJournalCount").GetInt32());
        Assert.Equal(1, beforeChecklist.RootElement.GetProperty("pendingInvoiceCount").GetInt32());
        Assert.Equal(newId, Assert.Single(beforeChecklist.RootElement.GetProperty("draftJournals").EnumerateArray()).GetProperty("id").GetGuid());
        const string trialBalance = "/api/accounting/trial-balance";
        using var beforePosting = JsonDocument.Parse(await client.GetStringAsync(trialBalance));
        Assert.DoesNotContain(beforePosting.RootElement.EnumerateArray(), row => row.GetProperty("accountId").GetGuid() == purchaseAccountId);
        (await client.PostAsync($"/api/accounting/journal-entries/{newId}/post", null)).EnsureSuccessStatusCode();
        using var afterChecklist = JsonDocument.Parse(await client.GetStringAsync(checklistPath));
        Assert.Equal(0, afterChecklist.RootElement.GetProperty("draftJournalCount").GetInt32());
        Assert.Equal(0, afterChecklist.RootElement.GetProperty("pendingInvoiceCount").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.DeleteAsync($"/api/accounting/journal-entries/{newId}")).StatusCode);
        using var reversal = await client.PostAsJsonAsync($"/api/accounting/journal-entries/{newId}/reverse", new { });
        Assert.Equal(HttpStatusCode.Created, reversal.StatusCode);
        using var complete = JsonDocument.Parse(await client.GetStringAsync(trialBalance));
        var purchase = Assert.Single(complete.RootElement.EnumerateArray(), row => row.GetProperty("accountId").GetGuid() == purchaseAccountId);
        Assert.Equal(10.50m, purchase.GetProperty("debit").GetDecimal());
        Assert.Equal(10.50m, purchase.GetProperty("credit").GetDecimal());
        Assert.Equal(0m, purchase.GetProperty("closingBalance").GetDecimal());
        using var laterPeriod = JsonDocument.Parse(await client.GetStringAsync($"{trialBalance}?from={previousDay.AddDays(1):yyyy-MM-dd}"));
        var opening = Assert.Single(laterPeriod.RootElement.EnumerateArray(), row => row.GetProperty("accountId").GetGuid() == purchaseAccountId);
        Assert.Equal(10.50m, opening.GetProperty("openingBalance").GetDecimal());
        Assert.Equal(0m, opening.GetProperty("debit").GetDecimal());
        Assert.Equal(10.50m, opening.GetProperty("credit").GetDecimal());
        Assert.Equal(0m, opening.GetProperty("closingBalance").GetDecimal());
        var ledgerPath = $"/api/accounting/chart-of-accounts/{purchaseAccountId}/ledger";
        using var firstPage = JsonDocument.Parse(await client.GetStringAsync($"{ledgerPath}?pageSize=1"));
        Assert.True(firstPage.RootElement.GetProperty("hasMore").GetBoolean());
        var firstLine = Assert.Single(firstPage.RootElement.GetProperty("lines").EnumerateArray());
        Assert.Equal(10.50m, firstLine.GetProperty("balance").GetDecimal());
        Assert.Equal(newId, firstLine.GetProperty("journalEntryId").GetGuid());
        Assert.Equal(Guid.Parse(path.Split('/')[^1]), firstLine.GetProperty("purchaseInvoiceId").GetGuid());
        using var secondPage = JsonDocument.Parse(await client.GetStringAsync($"{ledgerPath}?page=2&pageSize=1"));
        Assert.False(secondPage.RootElement.GetProperty("hasMore").GetBoolean());
        Assert.Equal(0m, Assert.Single(secondPage.RootElement.GetProperty("lines").EnumerateArray()).GetProperty("balance").GetDecimal());
        using var ledgerPeriod = JsonDocument.Parse(await client.GetStringAsync($"{ledgerPath}?from={previousDay.AddDays(1):yyyy-MM-dd}"));
        Assert.Equal(10.50m, ledgerPeriod.RootElement.GetProperty("openingBalance").GetDecimal());
        Assert.Equal(0m, Assert.Single(ledgerPeriod.RootElement.GetProperty("lines").EnumerateArray()).GetProperty("balance").GetDecimal());
        using var exported = await client.GetAsync(ledgerPath + "/export");
        exported.EnsureSuccessStatusCode();
        Assert.Equal("text/csv", exported.Content.Headers.ContentType?.MediaType);
        var csv = await exported.Content.ReadAsStringAsync();
        Assert.Contains("Tarih (UTC);Fiş No", csv);
        Assert.Contains(";10,50;0,00;10,50", csv);
        Assert.Contains(";0,00;10,50;0,00", csv);
    }

    [Fact]
    public async Task TrialBalanceIdentifiesRevenueAndExpensesForTheSelectedPeriod()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        async Task<Guid> Account(string code, int type)
        {
            using var response = await client.PostAsJsonAsync("/api/accounting/chart-of-accounts",
                new { code, name = type == 5 ? "=2+2" : code, type });
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var cash = await Account("100.551", 1);
        var revenue = await Account("600.551", 4);
        var expense = await Account("770.551", 5);
        var today = DateTime.UtcNow.Date;
        async Task Journal(string voucherNo, Guid debitAccount, Guid creditAccount, decimal amount, DateTime date, bool post)
        {
            using var response = await client.PostAsJsonAsync("/api/accounting/journal-entries", new
            {
                voucherNo, entryDateUtc = date, postOnCreate = post,
                lines = new[]
                {
                    new { chartOfAccountId = debitAccount, debit = amount, credit = 0m },
                    new { chartOfAccountId = creditAccount, debit = 0m, credit = amount }
                }
            });
            response.EnsureSuccessStatusCode();
        }
        await Journal("PERIOD-PRIOR", cash, revenue, 100m, today.AddDays(-1), true);
        await Journal("PERIOD-SALE", cash, revenue, 150m, today, true);
        await Journal("PERIOD-COST", expense, cash, 60m, today, true);
        await Journal("PERIOD-DRAFT", expense, cash, 200m, today, false);

        using var report = JsonDocument.Parse(await client.GetStringAsync($"/api/accounting/trial-balance?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}"));
        var rows = report.RootElement.EnumerateArray().ToDictionary(row => row.GetProperty("accountId").GetGuid());
        Assert.Equal(4, rows[revenue].GetProperty("accountType").GetInt32());
        Assert.Equal(5, rows[expense].GetProperty("accountType").GetInt32());
        Assert.Equal(-100m, rows[revenue].GetProperty("openingBalance").GetDecimal());
        Assert.Equal(150m, rows[revenue].GetProperty("credit").GetDecimal());
        Assert.Equal(60m, rows[expense].GetProperty("debit").GetDecimal());
        using var exported = await client.GetAsync($"/api/accounting/trial-balance/export?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        exported.EnsureSuccessStatusCode();
        Assert.Equal("text/csv", exported.Content.Headers.ContentType?.MediaType);
        var csv = await exported.Content.ReadAsStringAsync();
        Assert.Contains("\"770.551\";\"'=2+2\";\"Gider\";0,00;60,00;0,00;60,00", csv);
    }

    [Fact]
    public async Task ClosedAccountingMonthBlocksPostingAndReversalUntilReopened()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient();
        using var other = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, "demo", "Test123!"));
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(other, "demo.tier2", "Test123!"));
        async Task<Guid> Account(string code, int type)
        {
            using var response = await client.PostAsJsonAsync("/api/accounting/chart-of-accounts", new { code, name = code, type });
            response.EnsureSuccessStatusCode();
            return await DeserializeGuidAsync(response);
        }
        var asset = await Account("100.771", 1);
        var liability = await Account("320.771", 2);
        var date = DateTime.UtcNow;
        var request = new
        {
            voucherNo = "LOCK-1", entryDateUtc = date, postOnCreate = true,
            lines = new[]
            {
                new { chartOfAccountId = asset, debit = 50m, credit = 0m },
                new { chartOfAccountId = liability, debit = 0m, credit = 50m }
            }
        };
        const string journals = "/api/accounting/journal-entries";
        using var posted = await client.PostAsJsonAsync(journals, request);
        posted.EnsureSuccessStatusCode();
        var postedId = await DeserializeGuidAsync(posted);

        var periodPath = $"/api/accounting/periods/{date.Year}/{date.Month}";
        var close = new { isClosed = true, reason = "Dönem kontrolü tamamlandı" };
        (await client.PutAsJsonAsync(periodPath, close)).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(periodPath, close)).EnsureSuccessStatusCode();
        using var isolated = JsonDocument.Parse(await other.GetStringAsync("/api/accounting/periods"));
        Assert.Empty(isolated.RootElement.EnumerateArray());

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(journals, request with { voucherNo = "LOCK-2" })).StatusCode);
        using var draft = await client.PostAsJsonAsync(journals, request with { voucherNo = "LOCK-3", postOnCreate = false });
        draft.EnsureSuccessStatusCode();
        var draftId = await DeserializeGuidAsync(draft);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"{journals}/{draftId}/post", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{journals}/{postedId}/reverse", new { })).StatusCode);
        (await client.PutAsJsonAsync(periodPath, new { isClosed = false, reason = "Düzeltme" })).EnsureSuccessStatusCode();
        (await client.PostAsync($"{journals}/{draftId}/post", null)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync($"{journals}/{postedId}/reverse", new { })).EnsureSuccessStatusCode();
        using var periods = JsonDocument.Parse(await client.GetStringAsync("/api/accounting/periods"));
        Assert.False(Assert.Single(periods.RootElement.EnumerateArray()).GetProperty("isClosed").GetBoolean());
    }

    [Fact]
    public async Task Invoice_Preview_Html_Should_Return_Html_Document()
    {
        await using var factory = new ErpApiWebApplicationFactory(enforceAuthorization: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var token = await LoginAsync(client, "demo", "Test123!");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var ts = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        var productId = await CreateProductAsync(client, $"INV-PV-{ts}", $"Invoice Preview Product {ts}");
        var cariId = await CreateCariAsync(client, $"INV-CV-{ts}", $"Invoice Preview Cari {ts}");
        var invoiceId = await CreateInvoiceAsync(client, productId, cariId, $"INV-PV-{ts}");

        var previewResponse = await client.GetAsync($"/api/invoices/{invoiceId}/preview-html");
        previewResponse.EnsureSuccessStatusCode();
        Assert.Equal("text/html; charset=utf-8", previewResponse.Content.Headers.ContentType?.ToString());

        var html = await previewResponse.Content.ReadAsStringAsync();
        Assert.Contains("E-FATURA", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"INV-PV-{ts}", html, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> LoginAsync(HttpClient client, string userName, string password)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new { userName, password });
        response.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("accessToken").GetString()
            ?? throw new InvalidOperationException("Access token missing in login response.");
    }

    private static async Task<Guid> CreateProductAsync(HttpClient client, string code, string name)
    {
        var response = await client.PostAsJsonAsync("/api/products", new
        {
            code,
            name,
            unit = "EA",
            category = "QA",
            barcodeEan13 = (string?)null,
            qrCode = (string?)null,
            defaultSalePrice = 10.5m,
            criticalStockLevel = 1m
        });
        response.EnsureSuccessStatusCode();

        return await DeserializeGuidAsync(response);
    }

    private static async Task<Guid> CreateCariAsync(HttpClient client, string code, string name)
    {
        var response = await client.PostAsJsonAsync("/api/cari-accounts", new
        {
            code,
            name,
            type = 2,
            riskLimit = 1000m,
            maturityDays = 30,
            phone = "0555 123 45 67"
        });
        response.EnsureSuccessStatusCode();

        return await DeserializeGuidAsync(response);
    }

    private static async Task<Guid> CreateInvoiceAsync(HttpClient client, Guid productId, Guid cariId, string invoiceNumber,
        int category = 1, int invoiceType = 1, DateTime? issueDate = null)
    {
        var response = await client.PostAsJsonAsync("/api/invoices", new
        {
            invoiceNumber,
            invoiceType,
            invoiceCategory = category,
            cariAccountId = cariId,
            taxNumber = "1234567890",
            issueDate = issueDate ?? DateTime.UtcNow,
            currency = "TRY",
            items = new[]
            {
                new
                {
                    productId,
                    quantity = 1m,
                    unitPrice = 10.5m,
                    taxRate = 20m,
                    discountRate = 0m
                }
            }
        });
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task<Guid> DeserializeGuidAsync(HttpResponseMessage response)
    {
        var payload = await response.Content.ReadAsStringAsync();
        var value = JsonSerializer.Deserialize<Guid>(payload);
        return value == Guid.Empty ? throw new InvalidOperationException("Expected a valid Guid response.") : value;
    }
}
