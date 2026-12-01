using TradeFlow.Application.Common.Models;

namespace TradeFlow.Application.Inventory.Contracts;

public sealed record InventoryStockSnapshot(
    Guid ProductId,
    string Sku,
    int QuantityOnHand,
    int AllocatedQuantity,
    int AvailableQuantity);

/// <summary>
/// Public in-process contract interface exposed by the Inventory bounded context.
/// Consumed by external modules (Orders, AI Operations Copilot) without coupling to internal Inventory domain entities.
/// </summary>
public interface IInventoryModule
{
    Task<Result> ReserveStockAsync(
        ReserveStockRequest request,
        CancellationToken cancellationToken = default);

    Task<Result> ReleaseStockAsync(
        Guid orderId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<InventoryStockSnapshot>> GetStockSnapshotsAsync(
        string? skuFilter = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<InventoryStockSnapshot>> GetStockByProductIdsAsync(
        IReadOnlyCollection<Guid> productIds,
        CancellationToken cancellationToken = default);
}
