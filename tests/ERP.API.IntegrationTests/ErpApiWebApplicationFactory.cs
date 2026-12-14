using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using ERP.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ERP.API.IntegrationTests;

public sealed class ErpApiWebApplicationFactory(
    bool enforceAuthorization,
    IReadOnlyDictionary<string, string?>? additionalSettings = null) : WebApplicationFactory<Program>
{
    private readonly string _databaseName = $"ERPv2Test_{Guid.NewGuid():N}";

    public override async ValueTask DisposeAsync()
    {
        try
        {
            await using var scope = Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ErpDbContext>();
            if (db.Database.GetDbConnection().Database == _databaseName)
                await db.Database.EnsureDeletedAsync();
        }
        finally
        {
            await base.DisposeAsync();
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        var testConnection = $"Server=(localdb)\\MSSQLLocalDB;Database={_databaseName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=true";
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IDbContextOptionsConfiguration<ErpDbContext>>();
            services.AddDbContext<ErpDbContext>(options => options.UseSqlServer(testConnection));
        });

        builder.ConfigureAppConfiguration((_, configBuilder) =>
        {
            var testSettings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] =
                    testConnection,
                ["Security:EnforceAuthorization"] = enforceAuthorization ? "true" : "false",
                ["TenantResolution:EnableDevelopmentFallback"] = "true",
                ["TenantResolution:DefaultTenantCode"] = "demo-tier3",
                ["Cloudinary:Enabled"] = "false",
                ["Cloudinary:CloudName"] = "",
                ["Cloudinary:ApiKey"] = "",
                ["Cloudinary:ApiSecret"] = "",
                ["Smtp:Enabled"] = "false"
            };

            if (additionalSettings is not null)
            {
                foreach (var setting in additionalSettings)
                {
                    testSettings[setting.Key] = setting.Value;
                }
            }

            configBuilder.AddInMemoryCollection(testSettings);
        });
    }
}
