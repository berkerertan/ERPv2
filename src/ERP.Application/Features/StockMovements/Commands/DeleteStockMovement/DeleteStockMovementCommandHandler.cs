using ERP.Application.Abstractions.Persistence;
using ERP.Application.Common.Exceptions;
using ERP.Domain.Enums;
using MediatR;

namespace ERP.Application.Features.StockMovements.Commands.DeleteStockMovement;

public sealed class DeleteStockMovementCommandHandler(IStockMovementRepository stockMovementRepository)
    : IRequestHandler<DeleteStockMovementCommand>
{
    public async Task Handle(DeleteStockMovementCommand request, CancellationToken cancellationToken)
    {
        var movement = await stockMovementRepository.GetByIdAsync(request.StockMovementId, cancellationToken)
            ?? throw new NotFoundException("Stock movement not found.");
        if (movement.TransferRequestId.HasValue) throw new ConflictException("Transfer hareketi tek başına silinemez.");
        if (movement.PurchaseReceiptId.HasValue) throw new ConflictException("Mal kabulü hareketi tek başına silinemez.");
        if (movement.Reason is StockMovementReason.ProductionConsumption or StockMovementReason.ProductionReceipt or StockMovementReason.ProductionWaste)
            throw new ConflictException("İş emrinden oluşan stok hareketi tek başına silinemez.");

        await stockMovementRepository.DeleteAsync(request.StockMovementId, cancellationToken);
    }
}
