using ERP.Application.Abstractions.Imports;
using ERP.Application.Abstractions.Persistence;
using ERP.Application.Common.Models;
using ERP.Application.Features.CariAccounts.Commands.CreateCariAccount;
using ERP.Domain.Entities;
using ERP.Domain.Enums;
using FluentValidation;
using MediatR;
using System.Globalization;

namespace ERP.Application.Features.CariAccounts.Commands.ImportCariAccounts;

public sealed class ImportCariAccountsCommandHandler(
    ICariAccountRepository repository,
    ICariAccountExcelReader excelReader)
    : IRequestHandler<ImportCariAccountsCommand, CariAccountImportResult>
{
    public async Task<CariAccountImportResult> Handle(ImportCariAccountsCommand request, CancellationToken cancellationToken)
    {
        IReadOnlyList<CariAccountExcelRow> rows;

        try
        {
            using var stream = new MemoryStream(request.FileContent, writable: false);
            rows = await excelReader.ReadAsync(stream, request.ColumnMapping, cancellationToken);
        }
        catch (InvalidDataException ex)
        {
            throw new ValidationException(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ValidationException("Excel file could not be read. Please upload a valid .xlsx file.");
        }

        if (rows.Count == 0)
        {
            return new CariAccountImportResult(0, 0, 0, 0, 0, Array.Empty<string>());
        }

        var validator = new CreateCariAccountCommandValidator();
        var errors = new List<string>();
        var rowCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var created = 0;
        var updated = 0;
        var skipped = 0;

        var defaultTypeText = request.ColumnMapping?.DefaultType;
        if (string.IsNullOrWhiteSpace(defaultTypeText))
        {
            defaultTypeText = nameof(CariType.BuyerBch);
        }

        foreach (var row in rows)
        {
            var name = row.Name.Trim();
            var code = row.Code.Trim();
            var phone = NormalizeText(row.Phone);
            var typeText = row.Type?.Trim();

            if (string.IsNullOrWhiteSpace(name))
            {
                errors.Add($"Row {row.RowNumber}: Name is required.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(code))
            {
                errors.Add($"Satır {row.RowNumber}: Cari kodu gerekli.");
                continue;
            }

            if (code.Length > 25)
            {
                errors.Add($"Row {row.RowNumber}: Code length exceeds 25 characters.");
                continue;
            }

            if (name.Length > 150)
            {
                errors.Add($"Row {row.RowNumber}: Name length exceeds 150 characters.");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(phone) && phone.Length > 30)
            {
                errors.Add($"Row {row.RowNumber}: Phone length exceeds 30 characters.");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(phone) && !IsValidPhone(phone))
            {
                errors.Add($"Row {row.RowNumber}: Invalid phone format '{row.Phone}'.");
                continue;
            }

            if (!rowCodes.Add(code))
            {
                errors.Add($"Row {row.RowNumber}: Duplicate code '{code}' in file.");
                continue;
            }

            var existing = await repository.GetByCodeAsync(code, cancellationToken);

            if (string.IsNullOrWhiteSpace(typeText))
            {
                typeText = existing?.Type.ToString() ?? defaultTypeText;
            }

            if (!TryParseCariType(typeText, out var type))
            {
                errors.Add($"Row {row.RowNumber}: Invalid type '{row.Type}'. Use Supplier, BuyerBch/BCH, Both or 1/2/3.");
                continue;
            }

            if (!TryParseDecimal(row.RiskLimit, out var riskLimit))
            {
                errors.Add($"Row {row.RowNumber}: Invalid risk limit '{row.RiskLimit}'.");
                continue;
            }

            if (!TryParseInt(row.MaturityDays, out var maturityDays))
            {
                errors.Add($"Row {row.RowNumber}: Invalid maturity days '{row.MaturityDays}'.");
                continue;
            }

            if (row.RiskLimit is null && existing is not null) riskLimit = existing.RiskLimit;
            if (row.MaturityDays is null && existing is not null) maturityDays = existing.MaturityDays;

            if (riskLimit < 0)
            {
                errors.Add($"Row {row.RowNumber}: Risk limit cannot be negative.");
                continue;
            }

            if (riskLimit > 9999999999999999.99m)
            {
                errors.Add($"Row {row.RowNumber}: Risk limit exceeds database precision (decimal(18,2)).");
                continue;
            }

            if (maturityDays < 0 || maturityDays > 365)
            {
                errors.Add($"Row {row.RowNumber}: Maturity days must be between 0 and 365.");
                continue;
            }

            if (!TryParseInt(row.SupplierLeadTimeDays, out var leadTimeDays) || leadTimeDays is < 0 or > 120)
            {
                errors.Add($"Satır {row.RowNumber}: Teslim süresi 0–120 gün arasında olmalıdır.");
                continue;
            }
            if (row.SupplierLeadTimeDays is null && existing is not null) leadTimeDays = existing.SupplierLeadTimeDays;

            var isActive = existing?.IsActive ?? true;
            if (!string.IsNullOrWhiteSpace(row.IsActive) && !TryParseActivity(row.IsActive, out isActive))
            {
                errors.Add($"Satır {row.RowNumber}: Cari durum için Aktif, Pasif, 1 veya 0 girin.");
                continue;
            }

            var contact = new CreateCariAccountCommand(code, name, type, riskLimit, maturityDays, leadTimeDays,
                row.Phone is null ? existing?.Phone : phone,
                row.Email, row.Address, row.TaxNumber, row.TaxOffice, row.City, row.ContactPerson, row.Notes);
            var validation = validator.Validate(contact);
            if (!validation.IsValid)
            {
                errors.Add($"Satır {row.RowNumber}: {string.Join("; ", validation.Errors.Select(error => error.ErrorMessage))}");
                continue;
            }

            if (existing is not null && !request.UpsertExisting)
            {
                skipped++;
                continue;
            }

            if (request.PreviewOnly)
            {
                if (existing is null) created++;
                else updated++;
                continue;
            }

            var account = existing ?? new CariAccount { Code = code };
            account.Name = name;
            account.Phone = contact.Phone;
            account.Type = type;
            account.RiskLimit = riskLimit;
            account.MaturityDays = maturityDays;
            account.SupplierLeadTimeDays = leadTimeDays;
            account.IsActive = isActive;
            if (row.Email is not null) account.Email = NormalizeText(row.Email);
            if (row.Address is not null) account.Address = NormalizeText(row.Address);
            if (row.TaxNumber is not null) account.TaxNumber = NormalizeText(row.TaxNumber);
            if (row.TaxOffice is not null) account.TaxOffice = NormalizeText(row.TaxOffice);
            if (row.City is not null) account.City = NormalizeText(row.City);
            if (row.ContactPerson is not null) account.ContactPerson = NormalizeText(row.ContactPerson);
            if (row.Notes is not null) account.Notes = NormalizeText(row.Notes);

            if (existing is null)
            {
                await repository.AddAsync(account, cancellationToken);
                created++;
            }
            else
            {
                account.UpdatedAtUtc = DateTime.UtcNow;
                await repository.UpdateAsync(account, cancellationToken);
                updated++;
            }
        }

        return new CariAccountImportResult(
            rows.Count,
            created,
            updated,
            skipped,
            errors.Count,
            errors);
    }

    private static bool TryParseCariType(string? typeText, out CariType type)
    {
        type = default;

        if (string.IsNullOrWhiteSpace(typeText))
        {
            return false;
        }

        var normalized = Normalize(typeText);

        if (normalized == "1")
        {
            type = CariType.BuyerBch;
            return true;
        }

        if (normalized == "2")
        {
            type = CariType.Supplier;
            return true;
        }

        if (normalized == "3")
        {
            type = CariType.Both;
            return true;
        }

        if (normalized.Contains("TEDARIK") || normalized.Contains("SUPPLIER"))
        {
            type = CariType.Supplier;
            return true;
        }

        if (normalized == "MUSTERI" || normalized.Contains("BCH") || normalized.Contains("ALICI") || normalized.Contains("BUYER") || normalized.Contains("BORCLU"))
        {
            type = CariType.BuyerBch;
            return true;
        }

        if (normalized.Contains("BOTH") || normalized.Contains("HERIKISI") || normalized.Contains("HEPSI"))
        {
            type = CariType.Both;
            return true;
        }

        if (Enum.TryParse<CariType>(typeText, ignoreCase: true, out var enumType) && Enum.IsDefined(enumType))
        {
            type = enumType;
            return true;
        }

        return false;
    }

    private static bool TryParseActivity(string value, out bool isActive)
    {
        var normalized = Normalize(value);
        isActive = normalized is "AKTIF" or "ACTIVE" or "TRUE" or "1" or "EVET";
        return isActive || normalized is "PASIF" or "INACTIVE" or "FALSE" or "0" or "HAYIR";
    }

    private static bool TryParseDecimal(string? value, out decimal result)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            result = 0m;
            return true;
        }

        return decimal.TryParse(value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out result)
            || decimal.TryParse(value, NumberStyles.Number, CultureInfo.GetCultureInfo("tr-TR"), out result);
    }

    private static bool TryParseInt(string? value, out int result)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            result = 0;
            return true;
        }

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result)
            || int.TryParse(value, NumberStyles.Integer, CultureInfo.GetCultureInfo("tr-TR"), out result);
    }

    private static string? NormalizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim();
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static bool IsValidPhone(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsDigit(ch))
            {
                continue;
            }

            if (ch is '+' or '-' or '(' or ')' or ' ')
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static string Normalize(string value)
    {
        return value
            .Trim()
            .ToUpperInvariant()
            .Replace("\u0130", "I")
            .Replace("\u00C7", "C")
            .Replace("\u011E", "G")
            .Replace("\u00D6", "O")
            .Replace("\u015E", "S")
            .Replace("\u00DC", "U")
            .Replace("\u0131", "I")
            .Replace("\u00E7", "C")
            .Replace("\u011F", "G")
            .Replace("\u00F6", "O")
            .Replace("\u015F", "S")
            .Replace("\u00FC", "U")
            .Replace("-", string.Empty)
            .Replace("_", string.Empty)
            .Replace("(", string.Empty)
            .Replace(")", string.Empty)
            .Replace(" ", string.Empty);
    }
}


