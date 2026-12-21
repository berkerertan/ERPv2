namespace ERP.Application.Common.Models;

public sealed record CariImportColumnMapping(
    string? CodeColumn,
    string? NameColumn,
    string? PhoneColumn,
    string? TypeColumn,
    string? RiskLimitColumn,
    string? MaturityDaysColumn,
    string? DefaultType,
    string? CodePrefix,
    string? EmailColumn = null,
    string? AddressColumn = null,
    string? TaxNumberColumn = null,
    string? TaxOfficeColumn = null,
    string? CityColumn = null,
    string? ContactPersonColumn = null,
    string? NotesColumn = null,
    string? SupplierLeadTimeDaysColumn = null,
    string? IsActiveColumn = null);
