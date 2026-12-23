using ERP.Domain.Enums;

namespace ERP.API.Contracts.FinanceMovements;

public sealed record UpdateFinanceMovementRequest(
    Guid CariAccountId,
    FinanceMovementType Type,
    decimal Amount,
    string? Description,
    string? ReferenceNo, string Currency = "TRY", decimal? ExchangeRate = null);
