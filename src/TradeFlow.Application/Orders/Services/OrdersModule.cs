using TradeFlow.Application.Common.Models;
using TradeFlow.Application.Common.Security;
using TradeFlow.Application.Orders.Contracts;
using TradeFlow.Domain.Orders;

namespace TradeFlow.Application.Orders.Services;

public sealed class OrdersModule : IOrdersModule
{
    private readonly IOrderRepository _orderRepository;
    private readonly ICurrentUserContext _currentUser;

    public OrdersModule(
        IOrderRepository orderRepository,
        ICurrentUserContext currentUser)
    {
        _orderRepository = orderRepository;
        _currentUser = currentUser;
    }

    public async Task<Result<OrdersSummarySnapshot>> GetSummaryForCurrentUserAsync(
        CancellationToken cancellationToken = default)
    {
        var scopeResult = ResolveReadTenantScope();
        if (scopeResult.IsFailure)
        {
            return Result.Failure<OrdersSummarySnapshot>(scopeResult.Error);
        }

        var orders = await _orderRepository.ListAsync(scopeResult.Value, cancellationToken);
        var byCurrency = orders
            .Where(o => o.Status == OrderStatus.Submitted)
            .GroupBy(o => o.Currency)
            .Select(g => new OrderCurrencyTotalSnapshot(
                g.Key,
                g.Count(),
                g.Sum(x => x.TotalAmount.Amount)))
            .OrderByDescending(x => x.TotalAmount)
            .ToList();

        return Result.Success(new OrdersSummarySnapshot(
            orders.Count,
            orders.Count(o => o.Status == OrderStatus.Draft),
            orders.Count(o => o.Status == OrderStatus.Submitted),
            orders.Count(o => o.Status == OrderStatus.Cancelled),
            byCurrency));
    }

    public async Task<Result<IReadOnlyList<OrderBriefSnapshot>>> ListRecentOrdersForCurrentUserAsync(
        string? statusFilter = null,
        int limit = 10,
        CancellationToken cancellationToken = default)
    {
        var scopeResult = ResolveReadTenantScope();
        if (scopeResult.IsFailure)
        {
            return Result.Failure<IReadOnlyList<OrderBriefSnapshot>>(scopeResult.Error);
        }

        var orders = await _orderRepository.ListAsync(scopeResult.Value, cancellationToken);
        IEnumerable<Order> filtered = orders;

        if (!string.IsNullOrWhiteSpace(statusFilter) &&
            Enum.TryParse<OrderStatus>(statusFilter.Trim(), ignoreCase: true, out var parsedStatus))
        {
            filtered = filtered.Where(o => o.Status == parsedStatus);
        }

        var snapshots = filtered
            .Take(Math.Clamp(limit, 1, 25))
            .Select(o => new OrderBriefSnapshot(
                o.Id.Value,
                o.CustomerId.Value,
                o.Status.ToString(),
                o.Currency,
                o.TotalAmount.Amount,
                o.Lines.Count,
                o.CreatedAt))
            .ToList();

        return Result.Success<IReadOnlyList<OrderBriefSnapshot>>(snapshots);
    }

    public async Task<Result<OrderActionPrecheckSnapshot>> PrecheckOrderActionForCurrentUserAsync(
        Guid orderId,
        OrderActionKind actionKind,
        CancellationToken cancellationToken = default)
    {
        if (!_currentUser.IsAuthenticated)
        {
            return Result.Failure<OrderActionPrecheckSnapshot>(
                Error.Unauthorized("AUTH_REQUIRED", "Authentication is required."));
        }

        var order = await _orderRepository.GetByIdAsync(new OrderId(orderId), cancellationToken);
        if (order is null)
        {
            return Result.Failure<OrderActionPrecheckSnapshot>(
                Error.NotFound("ORDER_NOT_FOUND", $"Order '{orderId}' was not found."));
        }

        if (actionKind == OrderActionKind.Submit)
        {
            var canSubmitRole = _currentUser.IsInRole(TradeFlowRoles.Trader) || _currentUser.IsInRole(TradeFlowRoles.Admin);
            if (!canSubmitRole)
            {
                return Result.Failure<OrderActionPrecheckSnapshot>(
                    Error.Forbidden("ORDER_SUBMIT_FORBIDDEN", "Your role does not have permission to submit purchase orders."));
            }

            if (!_currentUser.IsInRole(TradeFlowRoles.Admin) &&
                (_currentUser.CustomerId is null || order.CustomerId.Value != _currentUser.CustomerId.Value))
            {
                return Result.Failure<OrderActionPrecheckSnapshot>(
                    Error.Forbidden("ORDER_TENANT_FORBIDDEN", "You do not have permission to access or submit an order belonging to another tenant."));
            }

            string? denial = null;
            if (order.Status != OrderStatus.Draft)
            {
                denial = $"Order is currently '{order.Status}' (only 'Draft' orders can be submitted).";
            }
            else if (order.Lines.Count == 0)
            {
                denial = "Order has 0 line items. Add at least one commodity line before submitting.";
            }
            else if (order.MinimumOrderValue.HasValue && order.TotalAmount < order.MinimumOrderValue.Value)
            {
                denial = $"Order total ({order.TotalAmount.Amount:F2} {order.Currency}) is below minimum order value ({order.MinimumOrderValue.Value.Amount:F2} {order.Currency}).";
            }

            return Result.Success(new OrderActionPrecheckSnapshot(
                order.Id.Value,
                order.CustomerId.Value,
                order.Status.ToString(),
                order.Currency,
                order.TotalAmount.Amount,
                order.Lines.Count,
                IsAllowed: denial is null,
                denial));
        }

        // Cancel precheck
        var canCancelAcrossTenants = _currentUser.IsInRole(TradeFlowRoles.RiskManager) ||
                                     _currentUser.IsInRole(TradeFlowRoles.Admin);
        var isTrader = _currentUser.IsInRole(TradeFlowRoles.Trader);

        if (!canCancelAcrossTenants && !isTrader)
        {
            return Result.Failure<OrderActionPrecheckSnapshot>(
                Error.Forbidden("ORDER_CANCEL_FORBIDDEN", "Your role does not have permission to cancel orders."));
        }

        if (!canCancelAcrossTenants &&
            (_currentUser.CustomerId is null || order.CustomerId.Value != _currentUser.CustomerId.Value))
        {
            return Result.Failure<OrderActionPrecheckSnapshot>(
                Error.Forbidden("ORDER_TENANT_FORBIDDEN", "You do not have permission to cancel an order belonging to another tenant."));
        }

        string? cancelDenial = order.Status is OrderStatus.Approved or OrderStatus.Cancelled or OrderStatus.Rejected
            ? $"Order in status '{order.Status}' can no longer be cancelled."
            : null;

        return Result.Success(new OrderActionPrecheckSnapshot(
            order.Id.Value,
            order.CustomerId.Value,
            order.Status.ToString(),
            order.Currency,
            order.TotalAmount.Amount,
            order.Lines.Count,
            IsAllowed: cancelDenial is null,
            cancelDenial));
    }

    public async Task<Result<OrderReadinessSnapshot>> GetOrderReadinessSnapshotForCurrentUserAsync(
        Guid orderId,
        CancellationToken cancellationToken = default)
    {
        if (!_currentUser.IsAuthenticated)
        {
            return Result.Failure<OrderReadinessSnapshot>(
                Error.Unauthorized("AUTH_REQUIRED", "Authentication is required."));
        }

        var order = await _orderRepository.GetByIdAsync(new OrderId(orderId), cancellationToken);
        if (order is null)
        {
            return Result.Failure<OrderReadinessSnapshot>(
                Error.NotFound("ORDER_NOT_FOUND", $"Order '{orderId}' was not found."));
        }

        var isPrivileged = _currentUser.IsInRole(TradeFlowRoles.Admin) ||
                           _currentUser.IsInRole(TradeFlowRoles.ComplianceAuditor) ||
                           _currentUser.IsInRole(TradeFlowRoles.RiskManager);

        if (!isPrivileged &&
            (_currentUser.CustomerId is null || order.CustomerId.Value != _currentUser.CustomerId.Value))
        {
            return Result.Failure<OrderReadinessSnapshot>(
                Error.Forbidden("ORDER_TENANT_FORBIDDEN", "You do not have permission to assess an order belonging to another tenant."));
        }

        var lines = order.Lines
            .Select(l => new OrderReadinessLineSnapshot(
                l.ProductId.Value,
                l.Sku,
                l.ProductName,
                l.UnitPrice.Amount,
                l.Quantity,
                l.LineTotal.Amount))
            .ToList();

        return Result.Success(new OrderReadinessSnapshot(
            order.Id.Value,
            order.CustomerId.Value,
            order.Status.ToString(),
            order.Currency,
            order.TotalAmount.Amount,
            order.MinimumOrderValue?.Amount,
            lines));
    }

    private Result<CustomerId?> ResolveReadTenantScope()
    {
        if (!_currentUser.IsAuthenticated)
        {
            return Result.Failure<CustomerId?>(
                Error.Unauthorized("AUTH_REQUIRED", "Authentication is required."));
        }

        var isPrivileged = _currentUser.IsInRole(TradeFlowRoles.Admin) ||
                           _currentUser.IsInRole(TradeFlowRoles.ComplianceAuditor) ||
                           _currentUser.IsInRole(TradeFlowRoles.RiskManager);

        if (isPrivileged)
        {
            return Result.Success<CustomerId?>(null);
        }

        if (_currentUser.CustomerId is null)
        {
            return Result.Failure<CustomerId?>(
                Error.Forbidden("ORDER_TENANT_MISSING", "Authenticated trader token is missing the required customer_id claim."));
        }

        return Result.Success<CustomerId?>(new CustomerId(_currentUser.CustomerId.Value));
    }
}
