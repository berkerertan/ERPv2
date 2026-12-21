using Microsoft.AspNetCore.Http;

namespace ERP.API.Contracts.CariAccounts;

public sealed class ImportCariAccountsRequest
{
    public IFormFile File { get; set; } = default!;
    public bool UpsertExisting { get; set; }
    public bool PreviewOnly { get; set; }

    // Optional dynamic column mapping
    public string? CodeColumn { get; set; }
    public string? NameColumn { get; set; }
    public string? PhoneColumn { get; set; }
    public string? TypeColumn { get; set; }
    public string? RiskLimitColumn { get; set; }
    public string? MaturityDaysColumn { get; set; }
    public string? EmailColumn { get; set; }
    public string? AddressColumn { get; set; }
    public string? TaxNumberColumn { get; set; }
    public string? TaxOfficeColumn { get; set; }
    public string? CityColumn { get; set; }
    public string? ContactPersonColumn { get; set; }
    public string? NotesColumn { get; set; }
    public string? SupplierLeadTimeDaysColumn { get; set; }
    public string? IsActiveColumn { get; set; }

    // Defaults when source file has no explicit type/code columns
    public string? DefaultType { get; set; } = "BuyerBch";
    public string? CodePrefix { get; set; } = "BCH";
}
