using ERP.API.Common;
using ERP.Application;
using ERP.Domain.Constants;
using ERP.Infrastructure;
using ERP.Infrastructure.Authentication;
using ERP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;

AppContext.SetSwitch("Switch.Microsoft.Data.SqlClient.UseManagedNetworkingOnWindows", true);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = ResolveContentRootPath()
});

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();

builder.Services.Configure<SecurityOptions>(builder.Configuration.GetSection(SecurityOptions.SectionName));
builder.Services.Configure<EmailVerificationOptions>(builder.Configuration.GetSection(EmailVerificationOptions.SectionName));
builder.Services.Configure<TenantResolutionOptions>(builder.Configuration.GetSection(TenantResolutionOptions.SectionName));
builder.Services.Configure<EmailCampaignOptions>(builder.Configuration.GetSection(EmailCampaignOptions.SectionName));
var corsAllowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();

builder.Services.AddCors(options =>
{
    options.AddPolicy("AppCors", policy =>
    {
        policy.AllowAnyHeader()
              .AllowAnyMethod()
              .SetIsOriginAllowed(origin =>
              {
                  if (string.IsNullOrWhiteSpace(origin))
                  {
                      return false;
                  }

                  if (corsAllowedOrigins.Any(allowed =>
                          string.Equals(allowed, origin, StringComparison.OrdinalIgnoreCase)))
                  {
                      return true;
                  }

                  if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
                  {
                      return false;
                  }

                  return uri.Host.EndsWith(".vercel.app", StringComparison.OrdinalIgnoreCase);
              });
    });
});

builder.Services.AddRateLimiter(options =>
{
    options.AddFixedWindowLimiter("auth", limiterOptions =>
    {
        limiterOptions.PermitLimit = 10;
        limiterOptions.Window = TimeSpan.FromMinutes(1);
        limiterOptions.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
        limiterOptions.QueueLimit = 0;
    });
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
});

builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = 10 * 1024 * 1024); // 10 MB
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 10 * 1024 * 1024); // 10 MB

builder.Services.AddControllers();
builder.Services.AddHttpClient("TcmbExchangeRates", client =>
{
    client.BaseAddress = new Uri("https://www.tcmb.gov.tr/kurlar/");
    client.Timeout = TimeSpan.FromSeconds(12);
    client.MaxResponseContentBufferSize = 256 * 1024;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "StokNet API",
        Version = "v1",
        Description = "ERP foundation API with Clean Architecture + CQRS"
    });

    options.OperationFilter<EndpointSummaryOperationFilter>();
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "JWT Authorization header using the Bearer scheme."
    });
});

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddHostedService<PlatformEmailCampaignProcessor>();

var jwtOptions = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();
if (jwtOptions.Key.Length < 32)
{
    throw new InvalidOperationException("JWT key must be at least 32 characters.");
}

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidAudience = jwtOptions.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.Key)),
            ClockSkew = TimeSpan.FromSeconds(30),
            RoleClaimType = ClaimTypes.Role,
            NameClaimType = ClaimTypes.Name
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", policy => policy.RequireRole(AppRoles.Admin));
    options.AddPolicy("TierUserOrAdmin", policy => policy.RequireRole(AppRoles.Admin, AppRoles.Tier1, AppRoles.Tier2, AppRoles.Tier3));
    options.AddPolicy("PlatformAdmin", policy =>
        policy.RequireAssertion(context =>
            context.User.IsInRole(AppRoles.Admin) && !context.User.HasClaim(c => c.Type == "tenant_id")));
});

var app = builder.Build();
var securityOptions = builder.Configuration.GetSection(SecurityOptions.SectionName).Get<SecurityOptions>() ?? new SecurityOptions();
var autoMigrateOnStartup = builder.Configuration.GetValue("Database:AutoMigrateOnStartup", true);
var failFastOnMigrationError = builder.Configuration.GetValue("Database:FailFastOnMigrationError", app.Environment.IsDevelopment());

await EnsureDatabaseMigratedAsync(app, autoMigrateOnStartup, failFastOnMigrationError);
await RunStartupStepSafeAsync(
    app,
    "DevelopmentDataSeeder",
    failFastOnMigrationError,
    ct => DevelopmentDataSeeder.SeedAsync(app, ct));
await RunStartupStepSafeAsync(
    app,
    "ProductionDemoAccountSeeder",
    failFastOnMigrationError,
    ct => ProductionDemoAccountSeeder.SeedAsync(app, ct));
await RunStartupStepSafeAsync(
    app,
    "SubscriptionRoleSynchronization",
    failFastOnMigrationError,
    ct => SubscriptionRoleSynchronization.ApplyAsync(app, ct));

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseExceptionHandler();
app.UseCors("AppCors");
app.UseRateLimiter();
app.UseDefaultFiles();
app.UseStaticFiles();

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["Permissions-Policy"] = "geolocation=(), microphone=(), camera=(self)";
    if (!app.Environment.IsDevelopment())
    {
        context.Response.Headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
    }
    await next();
});

if (securityOptions.EnforceAuthorization)
{
    app.UseAuthentication();
}

app.UseMiddleware<TenantResolutionMiddleware>();
app.UseMiddleware<VerifiedEmailGuardMiddleware>();

if (securityOptions.EnforceAuthorization)
{
    app.UseAuthorization();
}

app.UseMiddleware<ActivityLoggingMiddleware>();

app.MapControllers();
app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    utc = DateTime.UtcNow,
    authorizationEnforced = securityOptions.EnforceAuthorization
})).AllowAnonymous();

var indexPath = Path.Combine(app.Environment.WebRootPath ?? string.Empty, "index.html");
if (File.Exists(indexPath))
{
    app.MapFallbackToFile("index.html");
}
else
{
    app.MapGet("/", () => Results.Ok(new
    {
        service = "StokNet API",
        environment = app.Environment.EnvironmentName,
        docs = app.Environment.IsDevelopment() ? "/swagger" : null
    })).AllowAnonymous();
}

app.Run();

static string ResolveContentRootPath()
{
    var executableDirectory = ResolveExecutableDirectory();
    if (File.Exists(Path.Combine(executableDirectory, "appsettings.json")))
    {
        return executableDirectory;
    }

    var currentDirectory = Directory.GetCurrentDirectory();
    if (File.Exists(Path.Combine(currentDirectory, "appsettings.json")))
    {
        return currentDirectory;
    }

    var baseDirectory = AppContext.BaseDirectory;
    if (File.Exists(Path.Combine(baseDirectory, "appsettings.json")))
    {
        return baseDirectory;
    }

    return currentDirectory;
}

static string ResolveExecutableDirectory()
{
    var processPath = Environment.ProcessPath;
    if (!string.IsNullOrWhiteSpace(processPath))
    {
        var processDirectory = Path.GetDirectoryName(processPath);
        if (!string.IsNullOrWhiteSpace(processDirectory))
        {
            return processDirectory;
        }
    }

    return AppContext.BaseDirectory;
}

static async Task EnsureDatabaseMigratedAsync(WebApplication app, bool autoMigrateOnStartup, bool failFastOnMigrationError)
{
    if (!autoMigrateOnStartup)
    {
        return;
    }

    using var scope = app.Services.CreateScope();
    var dbContext = scope.ServiceProvider.GetRequiredService<ErpDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("StartupDatabase");
    var providerName = dbContext.Database.ProviderName ?? string.Empty;
    try
    {
        if (providerName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase))
        {
            await dbContext.Database.EnsureCreatedAsync();
            await using var transaction = await dbContext.Database.BeginTransactionAsync();
            var missingShipmentLink = await dbContext.Database.SqlQueryRaw<int>(
                """
                SELECT COUNT(*) AS Value FROM sqlite_master
                WHERE type = 'table' AND name = 'WaybillItems'
                  AND NOT EXISTS (SELECT 1 FROM pragma_table_info('WaybillItems') WHERE name = 'SalesOrderItemId')
                """).SingleAsync();
            if (missingShipmentLink > 0)
            {
                await dbContext.Database.ExecuteSqlRawAsync(
                    "ALTER TABLE WaybillItems ADD COLUMN SalesOrderItemId TEXT NULL REFERENCES SalesOrderItems(Id) ON DELETE RESTRICT");
                await dbContext.Database.ExecuteSqlRawAsync(
                    "CREATE INDEX IF NOT EXISTS IX_WaybillItems_SalesOrderItemId ON WaybillItems(SalesOrderItemId)");
            }
            var missingInvoiceLink = await dbContext.Database.SqlQueryRaw<int>(
                """
                SELECT COUNT(*) AS Value FROM sqlite_master
                WHERE type = 'table' AND name = 'Invoices'
                  AND NOT EXISTS (SELECT 1 FROM pragma_table_info('Invoices') WHERE name = 'WaybillId')
                """).SingleAsync();
            if (missingInvoiceLink > 0)
            {
                await dbContext.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE Invoices ADD COLUMN WaybillId TEXT NULL REFERENCES Waybills(Id) ON DELETE RESTRICT;
                    DROP INDEX IF EXISTS IX_Invoices_TenantAccountId_SalesOrderId;
                    CREATE UNIQUE INDEX IX_Invoices_TenantAccountId_SalesOrderId ON Invoices (TenantAccountId, SalesOrderId)
                        WHERE SalesOrderId IS NOT NULL AND WaybillId IS NULL AND IsDeleted = 0 AND Status <> 5;
                    CREATE UNIQUE INDEX IX_Invoices_TenantAccountId_WaybillId ON Invoices (TenantAccountId, WaybillId)
                        WHERE WaybillId IS NOT NULL AND IsDeleted = 0 AND Status <> 5;
                    CREATE INDEX IX_Invoices_WaybillId ON Invoices (WaybillId);
                    """);
            }
            var missingReturnLink = await dbContext.Database.SqlQueryRaw<int>(
                """
                SELECT COUNT(*) AS Value FROM sqlite_master
                WHERE type = 'table' AND name = 'ReturnItems'
                  AND NOT EXISTS (SELECT 1 FROM pragma_table_info('ReturnItems') WHERE name = 'WaybillItemId')
                """).SingleAsync();
            if (missingReturnLink > 0)
            {
                await dbContext.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE ReturnItems ADD COLUMN WaybillItemId TEXT NULL REFERENCES WaybillItems(Id) ON DELETE RESTRICT;
                    CREATE INDEX IX_ReturnItems_WaybillItemId ON ReturnItems (WaybillItemId);
                    """);
            }
            var missingReturnInvoiceLink = await dbContext.Database.SqlQueryRaw<int>(
                """
                SELECT COUNT(*) AS Value FROM sqlite_master
                WHERE type = 'table' AND name = 'Invoices'
                  AND NOT EXISTS (SELECT 1 FROM pragma_table_info('Invoices') WHERE name = 'ReturnId')
                """).SingleAsync();
            if (missingReturnInvoiceLink > 0)
            {
                await dbContext.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE Invoices ADD COLUMN ReturnId TEXT NULL REFERENCES Returns(Id) ON DELETE RESTRICT;
                    CREATE INDEX IX_Invoices_ReturnId ON Invoices (ReturnId);
                    CREATE UNIQUE INDEX IX_Invoices_TenantAccountId_ReturnId ON Invoices (TenantAccountId, ReturnId)
                        WHERE ReturnId IS NOT NULL AND IsDeleted = 0 AND Status <> 5;
                    """);
            }
            var missingCashTransfer = await dbContext.Database.SqlQueryRaw<int>(
                """
                SELECT COUNT(*) AS Value FROM sqlite_master
                WHERE type = 'table' AND name = 'CashTransactions'
                  AND NOT EXISTS (SELECT 1 FROM pragma_table_info('CashTransactions') WHERE name = 'TreasuryTransferId')
                """).SingleAsync();
            if (missingCashTransfer > 0)
            {
                await dbContext.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE CashTransactions ADD COLUMN TreasuryTransferId TEXT NULL;
                    CREATE INDEX IF NOT EXISTS IX_CashTransactions_TenantAccountId_TreasuryTransferId ON CashTransactions(TenantAccountId, TreasuryTransferId);
                    """);
            }
            var missingBankTransfer = await dbContext.Database.SqlQueryRaw<int>(
                """
                SELECT COUNT(*) AS Value FROM sqlite_master
                WHERE type = 'table' AND name = 'BankTransactions'
                  AND NOT EXISTS (SELECT 1 FROM pragma_table_info('BankTransactions') WHERE name = 'TreasuryTransferId')
                """).SingleAsync();
            if (missingBankTransfer > 0)
            {
                await dbContext.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE BankTransactions ADD COLUMN TreasuryTransferId TEXT NULL;
                    CREATE INDEX IF NOT EXISTS IX_BankTransactions_TenantAccountId_TreasuryTransferId ON BankTransactions(TenantAccountId, TreasuryTransferId);
                    """);
            }

            var missingCashTransferRate = await dbContext.Database.SqlQueryRaw<int>(
                """
                SELECT COUNT(*) AS Value FROM sqlite_master
                WHERE type = 'table' AND name = 'CashTransactions'
                  AND NOT EXISTS (SELECT 1 FROM pragma_table_info('CashTransactions') WHERE name = 'TreasuryExchangeRate')
                """).SingleAsync();
            if (missingCashTransferRate > 0)
                await dbContext.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE CashTransactions ADD COLUMN TreasuryExchangeRate TEXT NULL;
                    ALTER TABLE CashTransactions ADD COLUMN TreasurySourceCurrency TEXT NULL;
                    ALTER TABLE CashTransactions ADD COLUMN TreasuryTargetCurrency TEXT NULL;
                    """);
            var missingBankTransferRate = await dbContext.Database.SqlQueryRaw<int>(
                """
                SELECT COUNT(*) AS Value FROM sqlite_master
                WHERE type = 'table' AND name = 'BankTransactions'
                  AND NOT EXISTS (SELECT 1 FROM pragma_table_info('BankTransactions') WHERE name = 'TreasuryExchangeRate')
                """).SingleAsync();
            if (missingBankTransferRate > 0)
                await dbContext.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE BankTransactions ADD COLUMN TreasuryExchangeRate TEXT NULL;
                    ALTER TABLE BankTransactions ADD COLUMN TreasurySourceCurrency TEXT NULL;
                    ALTER TABLE BankTransactions ADD COLUMN TreasuryTargetCurrency TEXT NULL;
                    """);

            var missingCashMatch = await dbContext.Database.SqlQueryRaw<int>(
                """
                SELECT COUNT(*) AS Value FROM sqlite_master
                WHERE type = 'table' AND name = 'CashTransactions'
                  AND NOT EXISTS (SELECT 1 FROM pragma_table_info('CashTransactions') WHERE name = 'IsReconciliationLink')
                """).SingleAsync();
            if (missingCashMatch > 0)
                await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE CashTransactions ADD COLUMN IsReconciliationLink INTEGER NOT NULL DEFAULT 0");
            var missingStatementMatch = await dbContext.Database.SqlQueryRaw<int>(
                """
                SELECT COUNT(*) AS Value FROM sqlite_master
                WHERE type = 'table' AND name = 'BankTransactions'
                  AND NOT EXISTS (SELECT 1 FROM pragma_table_info('BankTransactions') WHERE name = 'IsStatementMatch')
                """).SingleAsync();
            if (missingStatementMatch > 0)
                await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE BankTransactions ADD COLUMN IsStatementMatch INTEGER NOT NULL DEFAULT 0");
            await dbContext.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS ProductionRecipes (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    Code TEXT NOT NULL, OutputProductId TEXT NOT NULL REFERENCES Products(Id),
                    EstimatedMinutes INTEGER NOT NULL, IsActive INTEGER NOT NULL,
                    CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS IX_ProductionRecipes_TenantAccountId_Code ON ProductionRecipes(TenantAccountId, Code);
                CREATE TABLE IF NOT EXISTS ProductionRecipeMaterials (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    ProductionRecipeId TEXT NOT NULL REFERENCES ProductionRecipes(Id) ON DELETE CASCADE,
                    ProductId TEXT NOT NULL REFERENCES Products(Id), QuantityPerUnit TEXT NOT NULL,
                    UnitCost TEXT NOT NULL, WastePercent TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL,
                    UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE INDEX IF NOT EXISTS IX_ProductionRecipeMaterials_ProductionRecipeId ON ProductionRecipeMaterials(ProductionRecipeId);
                CREATE TABLE IF NOT EXISTS ProductionWorkOrders (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    RecipeId TEXT NOT NULL REFERENCES ProductionRecipes(Id), WarehouseId TEXT NOT NULL REFERENCES Warehouses(Id),
                    PlannedQty TEXT NOT NULL, AssignedTo TEXT NOT NULL, PlannedDate TEXT NOT NULL, Notes TEXT, Status TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE TABLE IF NOT EXISTS ProductionBatches (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    WorkOrderId TEXT NOT NULL REFERENCES ProductionWorkOrders(Id), Quantity TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE INDEX IF NOT EXISTS IX_ProductionBatches_WorkOrderId ON ProductionBatches(WorkOrderId);
                """);
            var missingActualWaste = await dbContext.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM pragma_table_info('ProductionBatches') WHERE name = 'ActualWasteJson'").SingleAsync();
            if (missingActualWaste == 0)
                await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE ProductionBatches ADD COLUMN ActualWasteJson TEXT NULL");
            await dbContext.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS FixedAssets (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    Name TEXT NOT NULL, Category TEXT NOT NULL, PurchaseDate TEXT NOT NULL, PurchaseCost TEXT NOT NULL,
                    UsefulLifeYears INTEGER NOT NULL, Method TEXT NOT NULL, Location TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE TABLE IF NOT EXISTS FixedAssetDepreciations (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    FixedAssetId TEXT NOT NULL REFERENCES FixedAssets(Id) ON DELETE CASCADE, Period INTEGER NOT NULL,
                    Amount TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS IX_FixedAssetDepreciations_FixedAssetId_Period ON FixedAssetDepreciations(FixedAssetId, Period);
                """);
            var fixedAssetJournalColumn = await dbContext.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM pragma_table_info('FixedAssetDepreciations') WHERE name = 'JournalEntryId'").SingleAsync();
            if (fixedAssetJournalColumn == 0)
            {
                await dbContext.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE FixedAssetDepreciations ADD COLUMN JournalEntryId TEXT NULL REFERENCES JournalEntries(Id) ON DELETE RESTRICT;
                    CREATE INDEX IX_FixedAssetDepreciations_JournalEntryId ON FixedAssetDepreciations(JournalEntryId);
                    """);
            }
            await dbContext.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS Employees (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    BranchId TEXT NOT NULL REFERENCES Branches(Id), EmployeeCode TEXT NOT NULL, FullName TEXT NOT NULL,
                    Department TEXT NOT NULL, Title TEXT NOT NULL, Phone TEXT NOT NULL, Status TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS IX_Employees_TenantAccountId_EmployeeCode ON Employees(TenantAccountId, EmployeeCode);
                CREATE INDEX IF NOT EXISTS IX_Employees_BranchId ON Employees(BranchId);
                """);
            await dbContext.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS AssetCustodies (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    FixedAssetId TEXT NOT NULL REFERENCES FixedAssets(Id), EmployeeId TEXT NOT NULL REFERENCES Employees(Id),
                    SerialNo TEXT NOT NULL, ReturnedAtUtc TEXT, CreatedAtUtc TEXT NOT NULL,
                    UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS IX_AssetCustodies_TenantAccountId_FixedAssetId ON AssetCustodies(TenantAccountId, FixedAssetId)
                    WHERE ReturnedAtUtc IS NULL AND IsDeleted = 0;
                """);
            await dbContext.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS EmployeeLeaveEntries (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    EmployeeId TEXT NOT NULL REFERENCES Employees(Id), GrantYear INTEGER, StartDate TEXT, EndDate TEXT,
                    Days TEXT NOT NULL, Status TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL,
                    UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS IX_EmployeeLeaveEntries_EmployeeId_GrantYear
                    ON EmployeeLeaveEntries(EmployeeId, GrantYear) WHERE GrantYear IS NOT NULL;
                """);
            var payrollPermissionColumn = await dbContext.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM pragma_table_info('Users') WHERE name = 'CanManagePayroll'").SingleAsync();
            if (payrollPermissionColumn == 0)
                await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE Users ADD COLUMN CanManagePayroll INTEGER NOT NULL DEFAULT 0");
            await dbContext.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS PayrollRecords (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    EmployeeId TEXT NOT NULL REFERENCES Employees(Id), Period TEXT NOT NULL,
                    GrossAmount TEXT NOT NULL, Deductions TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL,
                    UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS IX_PayrollRecords_EmployeeId_Period ON PayrollRecords(EmployeeId, Period);
                """);
            var transferKeyColumn = await dbContext.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM pragma_table_info('StockMovements') WHERE name = 'TransferRequestId'").SingleAsync();
            if (transferKeyColumn == 0)
            {
                await dbContext.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE StockMovements ADD COLUMN TransferRequestId TEXT NULL;
                    CREATE UNIQUE INDEX IX_StockMovements_TenantAccountId_TransferRequestId_Reason
                        ON StockMovements(TenantAccountId, TransferRequestId, Reason) WHERE TransferRequestId IS NOT NULL;
                    """);
            }
            var transferReversalColumn = await dbContext.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM pragma_table_info('StockMovements') WHERE name = 'ReversesTransferId'").SingleAsync();
            if (transferReversalColumn == 0)
            {
                await dbContext.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE StockMovements ADD COLUMN ReversesTransferId TEXT NULL;
                    CREATE UNIQUE INDEX IX_StockMovements_TenantAccountId_ReversesTransferId_Reason
                        ON StockMovements(TenantAccountId, ReversesTransferId, Reason) WHERE ReversesTransferId IS NOT NULL;
                    """);
            }
            var purchaseReceiptColumn = await dbContext.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM pragma_table_info('StockMovements') WHERE name = 'PurchaseReceiptId'").SingleAsync();
            if (purchaseReceiptColumn == 0)
            {
                await dbContext.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE PurchaseOrders ADD COLUMN ReceiveSeparately INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE PurchaseOrderItems ADD COLUMN ReceivedQuantity TEXT NOT NULL DEFAULT '0.0';
                    ALTER TABLE StockMovements ADD COLUMN PurchaseOrderItemId TEXT NULL REFERENCES PurchaseOrderItems(Id);
                    ALTER TABLE StockMovements ADD COLUMN PurchaseReceiptId TEXT NULL;
                    CREATE INDEX IX_StockMovements_PurchaseOrderItemId ON StockMovements(PurchaseOrderItemId);
                    CREATE UNIQUE INDEX IX_StockMovements_TenantAccountId_PurchaseReceiptId_PurchaseOrderItemId
                        ON StockMovements(TenantAccountId, PurchaseReceiptId, PurchaseOrderItemId) WHERE PurchaseReceiptId IS NOT NULL;
                    """);
            }
            await dbContext.Database.ExecuteSqlRawAsync("""
                CREATE UNIQUE INDEX IF NOT EXISTS IX_StockMovements_TenantAccountId_PurchaseReceiptId_PurchaseOrderItemId_Type
                    ON StockMovements(TenantAccountId, PurchaseReceiptId, PurchaseOrderItemId, Type) WHERE PurchaseReceiptId IS NOT NULL;
                DROP INDEX IF EXISTS IX_StockMovements_TenantAccountId_PurchaseReceiptId_PurchaseOrderItemId;
                """);
            var invoiceReceiptColumn = await dbContext.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM pragma_table_info('Invoices') WHERE name = 'PurchaseReceiptId'").SingleAsync();
            if (invoiceReceiptColumn == 0)
            {
                await dbContext.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE Invoices ADD COLUMN PurchaseReceiptId TEXT NULL;
                    DROP INDEX IF EXISTS IX_Invoices_TenantAccountId_PurchaseOrderId;
                    CREATE UNIQUE INDEX IX_Invoices_TenantAccountId_PurchaseOrderId ON Invoices(TenantAccountId, PurchaseOrderId)
                        WHERE PurchaseOrderId IS NOT NULL AND PurchaseReceiptId IS NULL AND IsDeleted = 0 AND Status <> 5;
                    CREATE UNIQUE INDEX IX_Invoices_TenantAccountId_PurchaseReceiptId ON Invoices(TenantAccountId, PurchaseReceiptId)
                        WHERE PurchaseReceiptId IS NOT NULL AND IsDeleted = 0 AND Status <> 5;
                    """);
            }
            var purchaseJournalColumn = await dbContext.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM pragma_table_info('Invoices') WHERE name = 'PurchaseJournalEntryId'").SingleAsync();
            if (purchaseJournalColumn == 0)
            {
                await dbContext.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE Invoices ADD COLUMN PurchaseJournalEntryId TEXT NULL REFERENCES JournalEntries(Id) ON DELETE RESTRICT;
                    CREATE UNIQUE INDEX IX_Invoices_PurchaseJournalEntryId ON Invoices(PurchaseJournalEntryId) WHERE PurchaseJournalEntryId IS NOT NULL;
                    """);
            }
            await dbContext.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS WarehouseLocations (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    WarehouseId TEXT NOT NULL REFERENCES Warehouses(Id), Code TEXT NOT NULL, Name TEXT NOT NULL, IsActive INTEGER NOT NULL,
                    CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS IX_WarehouseLocations_TenantAccountId_WarehouseId_Code ON WarehouseLocations(TenantAccountId, WarehouseId, Code);
                CREATE TABLE IF NOT EXISTS StockLots (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    ProductId TEXT NOT NULL REFERENCES Products(Id), LotNo TEXT NOT NULL, ManufactureDate TEXT, ExpiryDate TEXT,
                    CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS IX_StockLots_TenantAccountId_ProductId_LotNo ON StockLots(TenantAccountId, ProductId, LotNo);
                CREATE TABLE IF NOT EXISTS WarehouseLotBalances (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    WarehouseLocationId TEXT NOT NULL REFERENCES WarehouseLocations(Id), StockLotId TEXT NOT NULL REFERENCES StockLots(Id), Quantity TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS IX_WarehouseLotBalances_TenantAccountId_WarehouseLocationId_StockLotId ON WarehouseLotBalances(TenantAccountId, WarehouseLocationId, StockLotId);
                CREATE TABLE IF NOT EXISTS SalesLotReservations (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    SalesOrderId TEXT NOT NULL REFERENCES SalesOrders(Id), BalanceId TEXT NOT NULL REFERENCES WarehouseLotBalances(Id),
                    Quantity TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS IX_SalesLotReservations_TenantAccountId_SalesOrderId_BalanceId
                    ON SalesLotReservations(TenantAccountId, SalesOrderId, BalanceId) WHERE IsDeleted = 0;
                CREATE INDEX IF NOT EXISTS IX_SalesLotReservations_BalanceId ON SalesLotReservations(BalanceId);
                CREATE TABLE IF NOT EXISTS CariOpenItems (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    CariAccountId TEXT NOT NULL REFERENCES CariAccounts(Id), SettlementType INTEGER NOT NULL,
                    DocumentNo TEXT NOT NULL, DocumentDate TEXT NOT NULL, DueDate TEXT NOT NULL, Currency TEXT NOT NULL,
                    OriginalAmount TEXT NOT NULL, ExchangeRate TEXT NOT NULL, TryAmount TEXT NOT NULL, SettledAmount TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE INDEX IF NOT EXISTS IX_CariOpenItems_TenantAccountId_CariAccountId_DueDate ON CariOpenItems(TenantAccountId, CariAccountId, DueDate);
                CREATE TABLE IF NOT EXISTS CariOpenItemSettlements (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    OpenItemId TEXT NOT NULL REFERENCES CariOpenItems(Id), FinanceMovementId TEXT NOT NULL REFERENCES FinanceMovements(Id),
                    Amount TEXT NOT NULL, BookedTryAmount TEXT NOT NULL, SettlementTryAmount TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE INDEX IF NOT EXISTS IX_CariOpenItemSettlements_TenantAccountId_OpenItemId ON CariOpenItemSettlements(TenantAccountId, OpenItemId);
                CREATE INDEX IF NOT EXISTS IX_CariOpenItemSettlements_FinanceMovementId ON CariOpenItemSettlements(FinanceMovementId);
                CREATE TABLE IF NOT EXISTS ExchangeRates (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    RateDate TEXT NOT NULL, SourceCurrency TEXT NOT NULL, TargetCurrency TEXT NOT NULL, Rate TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS IX_ExchangeRates_TenantAccountId_SourceCurrency_TargetCurrency_RateDate
                    ON ExchangeRates(TenantAccountId, SourceCurrency, TargetCurrency, RateDate);
                CREATE TABLE IF NOT EXISTS AccountingMonthLocks (
                    Id TEXT PRIMARY KEY NOT NULL, TenantAccountId TEXT NOT NULL REFERENCES TenantAccounts(Id),
                    Year INTEGER NOT NULL, Month INTEGER NOT NULL, IsClosed INTEGER NOT NULL,
                    ChangedAtUtc TEXT NOT NULL, ChangedByUserName TEXT, Reason TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT, IsDeleted INTEGER NOT NULL DEFAULT 0, DeletedAtUtc TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS IX_AccountingMonthLocks_TenantAccountId_Year_Month
                    ON AccountingMonthLocks(TenantAccountId, Year, Month);
                """);
            var financeColumns = await dbContext.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('FinanceMovements')").ToListAsync();
            foreach (var (column, sql) in new[]
            {
                ("Currency", "ALTER TABLE FinanceMovements ADD COLUMN Currency TEXT NOT NULL DEFAULT 'TRY'"),
                ("OriginalAmount", "ALTER TABLE FinanceMovements ADD COLUMN OriginalAmount TEXT NULL"),
                ("ExchangeRate", "ALTER TABLE FinanceMovements ADD COLUMN ExchangeRate TEXT NULL")
            })
                if (!financeColumns.Contains(column))
                    await dbContext.Database.ExecuteSqlRawAsync(sql);
            var invoiceRateColumn = await dbContext.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM pragma_table_info('Invoices') WHERE name = 'ExchangeRate'").SingleAsync();
            if (invoiceRateColumn == 0)
                await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE Invoices ADD COLUMN ExchangeRate TEXT NULL");
            var openItemInvoiceColumn = await dbContext.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM pragma_table_info('CariOpenItems') WHERE name = 'InvoiceId'").SingleAsync();
            if (openItemInvoiceColumn == 0)
                await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE CariOpenItems ADD COLUMN InvoiceId TEXT NULL REFERENCES Invoices(Id)");
            await dbContext.Database.ExecuteSqlRawAsync("""
                CREATE UNIQUE INDEX IF NOT EXISTS IX_CariOpenItems_InvoiceId ON CariOpenItems(InvoiceId)
                    WHERE InvoiceId IS NOT NULL AND IsDeleted = 0
                """);
            var settlementJournalColumn = await dbContext.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM pragma_table_info('CariOpenItemSettlements') WHERE name = 'JournalEntryId'").SingleAsync();
            if (settlementJournalColumn == 0)
                await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE CariOpenItemSettlements ADD COLUMN JournalEntryId TEXT NULL REFERENCES JournalEntries(Id)");
            await dbContext.Database.ExecuteSqlRawAsync("""
                CREATE UNIQUE INDEX IF NOT EXISTS IX_CariOpenItemSettlements_JournalEntryId ON CariOpenItemSettlements(JournalEntryId)
                    WHERE JournalEntryId IS NOT NULL
                """);
            var movementColumns = await dbContext.Database.SqlQueryRaw<string>(
                "SELECT name AS Value FROM pragma_table_info('StockMovements')").ToListAsync();
            if (!movementColumns.Contains("WarehouseLocationId"))
                await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE StockMovements ADD COLUMN WarehouseLocationId TEXT NULL REFERENCES WarehouseLocations(Id)");
            if (!movementColumns.Contains("StockLotId"))
                await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE StockMovements ADD COLUMN StockLotId TEXT NULL REFERENCES StockLots(Id)");
            await dbContext.Database.ExecuteSqlRawAsync("""
                CREATE INDEX IF NOT EXISTS IX_StockMovements_WarehouseLocationId ON StockMovements(WarehouseLocationId);
                CREATE INDEX IF NOT EXISTS IX_StockMovements_StockLotId ON StockMovements(StockLotId);
                """);
            var reservedColumn = await dbContext.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM pragma_table_info('SalesOrders') WHERE name = 'StockReserved'").SingleAsync();
            if (reservedColumn == 0)
                await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE SalesOrders ADD COLUMN StockReserved INTEGER NOT NULL DEFAULT 0");
            var payableColumn = await dbContext.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM pragma_table_info('Invoices') WHERE name = 'PurchasePayableReconciled'").SingleAsync();
            if (payableColumn == 0)
                await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE Invoices ADD COLUMN PurchasePayableReconciled INTEGER NOT NULL DEFAULT 0");
            var adjustmentColumn = await dbContext.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM pragma_table_info('PurchaseOrders') WHERE name = 'InvoiceBalanceAdjustment'").SingleAsync();
            if (adjustmentColumn == 0)
                await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE PurchaseOrders ADD COLUMN InvoiceBalanceAdjustment TEXT NOT NULL DEFAULT '0.0'");
            var cariColumns = await dbContext.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('CariAccounts')").ToListAsync();
            foreach (var (column, sql) in new[]
            {
                ("Email", "ALTER TABLE CariAccounts ADD COLUMN Email TEXT NULL"),
                ("Address", "ALTER TABLE CariAccounts ADD COLUMN Address TEXT NULL"),
                ("TaxNumber", "ALTER TABLE CariAccounts ADD COLUMN TaxNumber TEXT NULL"),
                ("TaxOffice", "ALTER TABLE CariAccounts ADD COLUMN TaxOffice TEXT NULL"),
                ("City", "ALTER TABLE CariAccounts ADD COLUMN City TEXT NULL"),
                ("ContactPerson", "ALTER TABLE CariAccounts ADD COLUMN ContactPerson TEXT NULL"),
                ("Notes", "ALTER TABLE CariAccounts ADD COLUMN Notes TEXT NULL")
            })
            {
                if (!cariColumns.Contains(column))
                    await dbContext.Database.ExecuteSqlRawAsync(sql);
            }
            if (!cariColumns.Contains("IsActive"))
                await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE CariAccounts ADD COLUMN IsActive INTEGER NOT NULL DEFAULT 1");
            var postedReturnColumn = await dbContext.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM pragma_table_info('Returns') WHERE name = 'BalancePosted'").SingleAsync();
            if (postedReturnColumn == 0)
            {
                await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE Returns ADD COLUMN BalancePosted INTEGER NOT NULL DEFAULT 0");
                await dbContext.Database.ExecuteSqlRawAsync("""
                    UPDATE Returns SET BalancePosted = 1 WHERE Status = 2 AND Type = 1 AND IsDeleted = 0
                    AND EXISTS (SELECT 1 FROM ReturnItems i WHERE i.ReturnId = Returns.Id
                        AND i.TenantAccountId = Returns.TenantAccountId AND i.WaybillItemId IS NOT NULL AND i.IsDeleted = 0)
                    """);
            }
            await dbContext.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS CariBalanceHistory (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT, TenantAccountId TEXT NOT NULL,
                    CariAccountId TEXT NOT NULL REFERENCES CariAccounts(Id) ON DELETE RESTRICT,
                    RecordedAtUtc TEXT NOT NULL, PreviousBalance TEXT NULL, Balance TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_CariBalanceHistory_TenantAccountId_CariAccountId_RecordedAtUtc_Id
                    ON CariBalanceHistory(TenantAccountId, CariAccountId, RecordedAtUtc, Id);
                INSERT INTO CariBalanceHistory (TenantAccountId, CariAccountId, RecordedAtUtc, PreviousBalance, Balance)
                    SELECT TenantAccountId, Id, strftime('%Y-%m-%d %H:%M:%f','now'), NULL, CurrentBalance FROM CariAccounts a
                    WHERE a.IsDeleted = 0 AND NOT EXISTS (SELECT 1 FROM CariBalanceHistory h WHERE h.CariAccountId = a.Id);
                CREATE TRIGGER IF NOT EXISTS TR_CariAccounts_BalanceHistory_Insert AFTER INSERT ON CariAccounts
                    WHEN NEW.IsDeleted = 0 BEGIN
                    INSERT INTO CariBalanceHistory (TenantAccountId, CariAccountId, RecordedAtUtc, PreviousBalance, Balance)
                        VALUES (NEW.TenantAccountId, NEW.Id, strftime('%Y-%m-%d %H:%M:%f','now'), NULL, NEW.CurrentBalance);
                    END;
                CREATE TRIGGER IF NOT EXISTS TR_CariAccounts_BalanceHistory_Update AFTER UPDATE ON CariAccounts
                    WHEN NEW.IsDeleted = 0 AND NEW.CurrentBalance <> OLD.CurrentBalance BEGIN
                    INSERT INTO CariBalanceHistory (TenantAccountId, CariAccountId, RecordedAtUtc, PreviousBalance, Balance)
                        VALUES (NEW.TenantAccountId, NEW.Id, strftime('%Y-%m-%d %H:%M:%f','now'), OLD.CurrentBalance, NEW.CurrentBalance);
                    END;
                """);
            await transaction.CommitAsync();
            return;
        }

        await dbContext.Database.MigrateAsync();
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Database initialization failed during startup.");
        if (failFastOnMigrationError)
        {
            throw;
        }
    }
}

static async Task RunStartupStepSafeAsync(
    WebApplication app,
    string stepName,
    bool failFastOnError,
    Func<CancellationToken, Task> action,
    CancellationToken cancellationToken = default)
{
    using var scope = app.Services.CreateScope();
    var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("StartupTasks");

    try
    {
        await action(cancellationToken);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Startup step '{StepName}' failed.", stepName);
        if (failFastOnError)
        {
            throw;
        }
    }
}
