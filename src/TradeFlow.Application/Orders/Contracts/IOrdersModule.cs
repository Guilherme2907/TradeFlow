using TradeFlow.Application.Common.Models;

namespace TradeFlow.Application.Orders.Contracts;

public enum OrderActionKind
{
    Submit = 1,
    Cancel = 2
}

public sealed record OrderCurrencyTotalSnapshot(string Currency, int OrderCount, decimal TotalAmount);

public sealed record OrdersSummarySnapshot(
    int TotalOrders,
    int DraftCount,
    int SubmittedCount,
    int CancelledCount,
    IReadOnlyList<OrderCurrencyTotalSnapshot> SubmittedVolumeByCurrency);

public sealed record OrderBriefSnapshot(
    Guid OrderId,
    Guid CustomerId,
    string Status,
    string Currency,
    decimal TotalAmount,
    int LineCount,
    DateTimeOffset CreatedAt);

public sealed record OrderActionPrecheckSnapshot(
    Guid OrderId,
    Guid CustomerId,
    string CurrentStatus,
    string Currency,
    decimal TotalAmount,
    int LineCount,
    bool IsAllowed,
    string? DenialReason);

public sealed record OrderReadinessLineSnapshot(
    Guid ProductId,
    string Sku,
    string ProductName,
    decimal UnitPrice,
    int Quantity,
    decimal LineTotal);

public sealed record OrderReadinessSnapshot(
    Guid OrderId,
    Guid CustomerId,
    string Status,
    string Currency,
    decimal TotalAmount,
    decimal? MinimumOrderValue,
    IReadOnlyList<OrderReadinessLineSnapshot> Lines);

/// <summary>
/// Explicit in-process public contract exposed by the Orders bounded context (ADR-0007 / ADR-0022).
/// Enforces caller RBAC and <c>customer_id</c> BOLA boundaries on every method so external modules
/// (such as AI Tool Calling) can never bypass tenant isolation.
/// </summary>
public interface IOrdersModule
{
    Task<Result<OrdersSummarySnapshot>> GetSummaryForCurrentUserAsync(
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<OrderBriefSnapshot>>> ListRecentOrdersForCurrentUserAsync(
        string? statusFilter = null,
        int limit = 10,
        CancellationToken cancellationToken = default);

    Task<Result<OrderActionPrecheckSnapshot>> PrecheckOrderActionForCurrentUserAsync(
        Guid orderId,
        OrderActionKind actionKind,
        CancellationToken cancellationToken = default);

    Task<Result<OrderReadinessSnapshot>> GetOrderReadinessSnapshotForCurrentUserAsync(
        Guid orderId,
        CancellationToken cancellationToken = default);
}
