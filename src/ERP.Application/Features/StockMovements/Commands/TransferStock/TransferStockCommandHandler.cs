using ERP.Application.Abstractions.Persistence;
using ERP.Application.Common.Exceptions;
using ERP.Domain.Entities;
using ERP.Domain.Enums;
using MediatR;

namespace ERP.Application.Features.StockMovements.Commands.TransferStock;

public sealed class TransferStockCommandHandler(
    IWarehouseRepository warehouseRepository,
    IProductRepository productRepository,
    IStockMovementRepository stockMovementRepository)
    : IRequestHandler<TransferStockCommand, TransferStockResult>
{
    public async Task<TransferStockResult> Handle(TransferStockCommand request, CancellationToken cancellationToken)
    {
        var reference = string.IsNullOrWhiteSpace(request.ReferenceNo) ? null : request.ReferenceNo.Trim();
        if (request.RequestId is { } requestId)
        {
            var previous = await stockMovementRepository.GetTransferAsync(requestId, cancellationToken);
            if (previous.Count > 0)
            {
                var outgoing = previous.SingleOrDefault(m => m.Reason == StockMovementReason.TransferOut);
                var incoming = previous.SingleOrDefault(m => m.Reason == StockMovementReason.TransferIn);
                if (outgoing is null || incoming is null || outgoing.WarehouseId != request.SourceWarehouseId ||
                    incoming.WarehouseId != request.DestinationWarehouseId || outgoing.ProductId != request.ProductId ||
                    outgoing.Quantity != request.Quantity || outgoing.UnitPrice != request.UnitPrice ||
                    outgoing.ReferenceNo != (reference ?? $"TRF-{requestId:N}"))
                    throw new ConflictException("İşlem kimliği farklı bir transfer için kullanılmış.");
                return new TransferStockResult(outgoing.Id, incoming.Id, outgoing.ReferenceNo!,
                    DateTime.SpecifyKind(outgoing.MovementDateUtc, DateTimeKind.Utc));
            }
        }
        if (await warehouseRepository.GetByIdAsync(request.SourceWarehouseId, cancellationToken) is null)
        {
            throw new NotFoundException("Source warehouse not found.");
        }

        if (await warehouseRepository.GetByIdAsync(request.DestinationWarehouseId, cancellationToken) is null)
        {
            throw new NotFoundException("Destination warehouse not found.");
        }

        if (await productRepository.GetByIdAsync(request.ProductId, cancellationToken) is null)
        {
            throw new NotFoundException("Product not found.");
        }

        var available = await stockMovementRepository.GetCurrentQuantityAsync(
            request.SourceWarehouseId,
            request.ProductId,
            cancellationToken);

        if (available < request.Quantity)
        {
            throw new ConflictException($"Insufficient stock in source warehouse. Available: {available}, requested: {request.Quantity}.");
        }

        var referenceNo = reference ?? (request.RequestId is { } key ? $"TRF-{key:N}" : $"TRF-{DateTime.UtcNow:yyyyMMddHHmmssfff}");

        var movementDateUtc = DateTime.UtcNow;

        var outMovement = new StockMovement
        {
            WarehouseId = request.SourceWarehouseId,
            TransferRequestId = request.RequestId,
            ProductId = request.ProductId,
            Type = StockMovementType.Out,
            Reason = StockMovementReason.TransferOut,
            Quantity = request.Quantity,
            UnitPrice = request.UnitPrice,
            ReferenceNo = referenceNo,
            MovementDateUtc = movementDateUtc
        };

        var inMovement = new StockMovement
        {
            WarehouseId = request.DestinationWarehouseId,
            TransferRequestId = request.RequestId,
            ProductId = request.ProductId,
            Type = StockMovementType.In,
            Reason = StockMovementReason.TransferIn,
            Quantity = request.Quantity,
            UnitPrice = request.UnitPrice,
            ReferenceNo = referenceNo,
            MovementDateUtc = movementDateUtc
        };

        await stockMovementRepository.AddRangeAsync([outMovement, inMovement], cancellationToken);

        return new TransferStockResult(outMovement.Id, inMovement.Id, referenceNo, movementDateUtc);
    }
}
