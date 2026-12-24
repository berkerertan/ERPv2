using ERP.Application.Abstractions.Auditing;
using ERP.Application.Abstractions.Notifications;
using ERP.Application.Abstractions.Persistence;
using ERP.Application.Common.Exceptions;
using ERP.Domain.Entities;
using ERP.Domain.Enums;
using MediatR;

namespace ERP.Application.Features.SalesOrders.Commands.ApproveSalesOrder;

public sealed class ApproveSalesOrderCommandHandler(
    ISalesOrderRepository salesOrderRepository,
    IStockMovementRepository stockMovementRepository,
    ICariAccountRepository cariAccountRepository,
    IProductRepository productRepository,
    IBusinessActivityService businessActivityService,
    IUserNotificationService userNotificationService)
    : IRequestHandler<ApproveSalesOrderCommand>
{
    public async Task Handle(ApproveSalesOrderCommand request, CancellationToken cancellationToken)
    {
        var order = await salesOrderRepository.GetWithItemsAsync(request.SalesOrderId, cancellationToken)
            ?? throw new NotFoundException("Sales order not found.");

        if (order.Status != OrderStatus.Draft)
        {
            throw new ConflictException("Only draft sales orders can be approved.");
        }

        var buyerBchCari = await cariAccountRepository.LockForBalanceUpdateAsync(order.CustomerCariAccountId, cancellationToken)
            ?? throw new NotFoundException("Buyer/BCH cari account not found.");

        var picks = request.Picks ?? [];
        var lots = picks.Count == 0 ? [] : await stockMovementRepository.LoadPicksAsync(
            order, picks.Select(x => x.BalanceId).ToArray(), cancellationToken);
        if (lots.Count != picks.Count) throw new ConflictException("Sipariş deposunda uygun raf veya lot bulunamadı.");
        var quantities = picks.ToDictionary(x => x.BalanceId, x => x.Quantity);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3));
        foreach (var lot in lots)
        {
            if (lot.ExpiryDate < today || lot.Available < quantities[lot.Balance.Id] ||
                !order.Items.Any(x => x.ProductId == lot.ProductId))
                throw new ConflictException("Lot tarihi, ürün veya raftaki miktar uygun değil.");
        }

        var availableByProduct = new Dictionary<Guid, decimal>();
        var movements = new List<StockMovement>();
        foreach (var group in order.Items.GroupBy(x => x.ProductId).OrderBy(x => x.Key))
        {
            var sources = lots.Where(x => x.ProductId == group.Key).OrderBy(x => x.ExpiryDate ?? DateOnly.MaxValue)
                .ThenBy(x => x.Balance.Id).ToList();
            var picked = sources.Sum(x => quantities[x.Balance.Id]);
            var required = group.Sum(x => x.Quantity);
            if (picked > required) throw new ConflictException("Toplanan miktar sipariş miktarını aşıyor.");
            var available = await stockMovementRepository.GetAvailableQuantityAsync(
                order.WarehouseId, group.Key, order.Id, cancellationToken);
            availableByProduct[group.Key] = available + picked;
            if (available + picked < required ||
                (picked > 0 && await stockMovementRepository.GetCurrentQuantityAsync(order.WarehouseId, group.Key, cancellationToken) < required))
                throw new ConflictException($"Insufficient stock for product {group.Key}.");

            foreach (var item in group)
            {
                var remaining = item.Quantity;
                foreach (var source in sources)
                {
                    if (remaining == 0) break;
                    var quantity = Math.Min(remaining, quantities[source.Balance.Id]);
                    if (quantity == 0) continue;
                    quantities[source.Balance.Id] -= quantity;
                    source.Balance.Quantity -= quantity;
                    source.Balance.UpdatedAtUtc = DateTime.UtcNow;
                    remaining -= quantity;
                    movements.Add(CreateMovement(order, item, quantity, source.Balance));
                }
                if (remaining > 0) movements.Add(CreateMovement(order, item, remaining, null));
            }
        }
        await stockMovementRepository.AddRangeAsync(movements, cancellationToken);

        var total = order.Items.Sum(x => x.Quantity * x.UnitPrice);
        buyerBchCari.CurrentBalance += total;
        await cariAccountRepository.UpdateAsync(buyerBchCari, cancellationToken);

        order.StockReserved = false;
        order.Status = OrderStatus.Approved;
        order.ApprovedAtUtc = DateTime.UtcNow;
        order.ApprovedByUserId = request.ApprovedByUserId;
        order.ApprovedByUserName = NormalizeText(request.ApprovedByUserName, 100);
        order.CancelledAtUtc = null;
        order.CancelledByUserId = null;
        order.CancelledByUserName = null;
        order.CancellationReason = null;
        await salesOrderRepository.UpdateAsync(order, cancellationToken);

        await businessActivityService.LogAsync(
            new BusinessActivityLogEntry(
                order.TenantAccountId,
                request.ApprovedByUserId,
                request.ApprovedByUserName,
                "APPROVE",
                $"/sales-orders/{order.Id}",
                $"{order.OrderNo} numarali satis siparisi onaylandi. Musteri: {buyerBchCari.Name}. Toplam: {total:N2} TRY."),
            cancellationToken);

        await userNotificationService.PublishAsync(
            "success",
            "Satis siparisi onaylandi",
            $"{order.OrderNo} numarali siparis onaylandi. Musteri: {buyerBchCari.Name}. Toplam: {total:N2} TRY.",
            "/sales-orders",
            cancellationToken);

        foreach (var group in order.Items.GroupBy(x => x.ProductId))
        {
            var product = await productRepository.GetByIdAsync(group.Key, cancellationToken);
            if (product is null)
            {
                continue;
            }

            var threshold = product.CriticalStockLevel > 0
                ? product.CriticalStockLevel
                : product.MinimumStockLevel;

            if (threshold <= 0 || !availableByProduct.TryGetValue(group.Key, out var currentStock))
            {
                continue;
            }

            var remaining = currentStock - group.Sum(x => x.Quantity);
            if (remaining > threshold)
            {
                continue;
            }

            await userNotificationService.PublishAsync(
                "warning",
                "Kritik stok uyarisi",
                $"{product.Name} urunu kritik seviyeye yaklasti. Kalan stok: {remaining:N2} {product.Unit}. Esik: {threshold:N2} {product.Unit}.",
                "/products",
                cancellationToken);
        }
    }

    private static StockMovement CreateMovement(SalesOrder order, SalesOrderItem item, decimal quantity, WarehouseLotBalance? source) =>
        new()
        {
            TenantAccountId = order.TenantAccountId,
            WarehouseId = order.WarehouseId,
            ProductId = item.ProductId,
            SalesOrderItemId = item.Id,
            WarehouseLocationId = source?.WarehouseLocationId,
            StockLotId = source?.StockLotId,
            Type = StockMovementType.Out,
            Reason = StockMovementReason.SalesApproval,
            Quantity = quantity,
            UnitPrice = item.UnitPrice,
            ReferenceNo = order.OrderNo,
            MovementDateUtc = DateTime.UtcNow
        };

    private static string? NormalizeText(string? value, int maxLength)
    {
        var normalized = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        return normalized.Length > maxLength ? normalized[..maxLength] : normalized;
    }
}
