using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.AI;
using TradeFlow.Application.Inventory.Contracts;
using TradeFlow.Application.Orders.Contracts;

namespace TradeFlow.Application.AI.Tools;

/// <summary>
/// Request-scoped tool suite bound to the authenticated caller's <c>ICurrentUserContext</c> (via module contracts).
/// Zero tool schemas accept <c>customerId</c>, eliminating Confused Deputy cross-tenant escalation (ADR-0022).
/// State-mutating tools (<c>propose_submit_order</c>, <c>propose_cancel_order</c>) never write to PostgreSQL;
/// they validate preconditions and queue a Human-in-the-Loop confirmation card.
/// </summary>
public sealed class OperationsToolSession
{
    private readonly IOrdersModule _ordersModule;
    private readonly IInventoryModule _inventoryModule;
    private readonly CancellationToken _cancellationToken;
    private readonly List<ExecutedToolCallTrace> _traces = [];
    private readonly List<PendingHitlActionResponse> _pendingConfirmations = [];

    public OperationsToolSession(
        IOrdersModule ordersModule,
        IInventoryModule inventoryModule,
        CancellationToken cancellationToken)
    {
        _ordersModule = ordersModule;
        _inventoryModule = inventoryModule;
        _cancellationToken = cancellationToken;
    }

    public IReadOnlyList<ExecutedToolCallTrace> ExecutedTools => _traces;

    public IReadOnlyList<PendingHitlActionResponse> PendingConfirmations => _pendingConfirmations;

    public IList<AITool> CreateTools() =>
    [
        AIFunctionFactory.Create(GetLiveInventoryAsync, "get_live_inventory",
            "Reads live warehouse inventory stock (on-hand, allocated, and available quantities). Optional 'sku' filters a specific commodity (e.g. SKU-COPPER-002)."),
        AIFunctionFactory.Create(GetMyOrdersSummaryAsync, "get_my_orders_summary",
            "Reads real-time aggregated order counts (Draft, Submitted, Cancelled) and submitted volume by currency for the current authenticated trader's tenant."),
        AIFunctionFactory.Create(ListMyRecentOrdersAsync, "list_my_recent_orders",
            "Lists the current authenticated trader's recent purchase orders with OrderId, Status, Currency, TotalAmount, and LineCount. Optional 'status' filters Draft, Submitted, or Cancelled."),
        AIFunctionFactory.Create(ProposeSubmitOrderAsync, "propose_submit_order",
            "Validates and stages a Human-in-the-Loop confirmation card to submit a Draft order. Does NOT execute submission without human approval."),
        AIFunctionFactory.Create(ProposeCancelOrderAsync, "propose_cancel_order",
            "Validates and stages a Human-in-the-Loop confirmation card to cancel an existing order with a reason. Does NOT cancel without human approval.")
    ];

    [Description("Reads live warehouse stock levels. Pass an optional SKU code (e.g. SKU-COPPER-002) or leave empty to inspect all SKUs.")]
    private async Task<object> GetLiveInventoryAsync(
        [Description("Optional SKU code filter such as SKU-COPPER-002")] string? sku = null)
    {
        var sw = Stopwatch.StartNew();
        var items = await _inventoryModule.GetStockSnapshotsAsync(sku, _cancellationToken);
        sw.Stop();

        _traces.Add(new ExecutedToolCallTrace(
            "get_live_inventory",
            nameof(ToolExecutionKind.ReadAuto),
            string.IsNullOrWhiteSpace(sku) ? "sku=*" : $"sku={sku}",
            $"Returned {items.Count} live inventory SKU(s).",
            Succeeded: true,
            sw.ElapsedMilliseconds));

        return new
        {
            count = items.Count,
            items = items.Select(i => new
            {
                i.Sku,
                i.QuantityOnHand,
                i.AllocatedQuantity,
                i.AvailableQuantity
            })
        };
    }

    [Description("Reads aggregated order counts and trading volume for the currently logged-in trader's corporate tenant.")]
    private async Task<object> GetMyOrdersSummaryAsync()
    {
        var sw = Stopwatch.StartNew();
        var result = await _ordersModule.GetSummaryForCurrentUserAsync(_cancellationToken);
        sw.Stop();

        if (result.IsFailure)
        {
            _traces.Add(new ExecutedToolCallTrace(
                "get_my_orders_summary",
                nameof(ToolExecutionKind.ReadAuto),
                "tenant=from_jwt",
                $"Denied ({result.Error.Code}): {result.Error.Description}",
                Succeeded: false,
                sw.ElapsedMilliseconds));

            return new { error = result.Error.Code, message = result.Error.Description };
        }

        var s = result.Value;
        _traces.Add(new ExecutedToolCallTrace(
            "get_my_orders_summary",
            nameof(ToolExecutionKind.ReadAuto),
            "tenant=from_jwt",
            $"Total={s.TotalOrders}, Draft={s.DraftCount}, Submitted={s.SubmittedCount}, Cancelled={s.CancelledCount}.",
            Succeeded: true,
            sw.ElapsedMilliseconds));

        return s;
    }

    [Description("Lists recent purchase orders belonging strictly to the authenticated trader's tenant.")]
    private async Task<object> ListMyRecentOrdersAsync(
        [Description("Optional order status filter: Draft, Submitted, or Cancelled")] string? status = null,
        [Description("Max orders to return (1 to 10)")] int limit = 5)
    {
        var sw = Stopwatch.StartNew();
        var result = await _ordersModule.ListRecentOrdersForCurrentUserAsync(status, Math.Clamp(limit, 1, 10), _cancellationToken);
        sw.Stop();

        if (result.IsFailure)
        {
            _traces.Add(new ExecutedToolCallTrace(
                "list_my_recent_orders",
                nameof(ToolExecutionKind.ReadAuto),
                $"status={status ?? "*"}, limit={limit}",
                $"Denied ({result.Error.Code}): {result.Error.Description}",
                Succeeded: false,
                sw.ElapsedMilliseconds));

            return new { error = result.Error.Code, message = result.Error.Description };
        }

        _traces.Add(new ExecutedToolCallTrace(
            "list_my_recent_orders",
            nameof(ToolExecutionKind.ReadAuto),
            $"status={status ?? "*"}, limit={limit}",
            $"Returned {result.Value.Count} tenant-scoped order(s).",
            Succeeded: true,
            sw.ElapsedMilliseconds));

        return new
        {
            count = result.Value.Count,
            orders = result.Value.Select(o => new
            {
                orderId = o.OrderId,
                shortId = o.OrderId.ToString("N")[..8].ToUpperInvariant(),
                o.Status,
                o.Currency,
                o.TotalAmount,
                o.LineCount,
                o.CreatedAt
            })
        };
    }

    [Description("Stages a Human-in-the-Loop confirmation card to submit a Draft order. Accepts full Order GUID or 8-char short ID.")]
    private async Task<object> ProposeSubmitOrderAsync(
        [Description("Full Order GUID or 8-character short order prefix")] string orderId)
    {
        var sw = Stopwatch.StartNew();
        var resolvedGuid = await ResolveOrderIdAsync(orderId);
        if (resolvedGuid is null)
        {
            sw.Stop();
            _traces.Add(new ExecutedToolCallTrace(
                "propose_submit_order",
                nameof(ToolExecutionKind.WriteHitlProposal),
                $"orderId={orderId}",
                "Order not found or invalid identifier.",
                Succeeded: false,
                sw.ElapsedMilliseconds));

            return new { status = "rejected", message = $"Could not find an authorized order matching '{orderId}'." };
        }

        var precheck = await _ordersModule.PrecheckOrderActionForCurrentUserAsync(
            resolvedGuid.Value,
            OrderActionKind.Submit,
            _cancellationToken);
        sw.Stop();

        if (precheck.IsFailure)
        {
            _traces.Add(new ExecutedToolCallTrace(
                "propose_submit_order",
                nameof(ToolExecutionKind.WriteHitlProposal),
                $"orderId={resolvedGuid}",
                $"Blocked ({precheck.Error.Code}): {precheck.Error.Description}",
                Succeeded: false,
                sw.ElapsedMilliseconds));

            return new { status = "forbidden_or_missing", code = precheck.Error.Code, message = precheck.Error.Description };
        }

        var snap = precheck.Value;
        if (!snap.IsAllowed)
        {
            _traces.Add(new ExecutedToolCallTrace(
                "propose_submit_order",
                nameof(ToolExecutionKind.WriteHitlProposal),
                $"orderId={snap.OrderId}",
                $"Precondition failed: {snap.DenialReason}",
                Succeeded: false,
                sw.ElapsedMilliseconds));

            return new { status = "invalid_state", message = snap.DenialReason };
        }

        if (_pendingConfirmations.All(p => !(p.OrderId == snap.OrderId && p.ActionType == "SubmitOrder")))
        {
            _pendingConfirmations.Add(new PendingHitlActionResponse(
                ProposalId: Guid.NewGuid().ToString("N")[..10],
                ActionType: "SubmitOrder",
                OrderId: snap.OrderId,
                CurrentStatus: snap.CurrentStatus,
                Currency: snap.Currency,
                TotalAmount: snap.TotalAmount,
                LineCount: snap.LineCount,
                CancellationReason: null,
                ConfirmationPrompt: $"Confirm submission & stock reservation for Order {snap.OrderId.ToString()[..8].ToUpperInvariant()} ({snap.TotalAmount:N2} {snap.Currency}, {snap.LineCount} line(s))?"));
        }

        _traces.Add(new ExecutedToolCallTrace(
            "propose_submit_order",
            nameof(ToolExecutionKind.WriteHitlProposal),
            $"orderId={snap.OrderId}",
            "HITL Confirmation Card staged (awaiting explicit human approval; DB untouched).",
            Succeeded: true,
            sw.ElapsedMilliseconds));

        return new
        {
            status = "awaiting_human_confirmation",
            orderId = snap.OrderId,
            totalAmount = snap.TotalAmount,
            currency = snap.Currency,
            note = "Order was NOT submitted yet. Inform the trader that a Confirmation Card has been displayed for their approval."
        };
    }

    [Description("Stages a Human-in-the-Loop confirmation card to cancel an order. Accepts full Order GUID or 8-char short ID.")]
    private async Task<object> ProposeCancelOrderAsync(
        [Description("Full Order GUID or 8-character short order prefix")] string orderId,
        [Description("Commercial reason for cancelling the order")] string? reason = null)
    {
        var sw = Stopwatch.StartNew();
        var effectiveReason = string.IsNullOrWhiteSpace(reason)
            ? "Cancelled via Operations Copilot with trader approval"
            : reason.Trim();

        var resolvedGuid = await ResolveOrderIdAsync(orderId);
        if (resolvedGuid is null)
        {
            sw.Stop();
            _traces.Add(new ExecutedToolCallTrace(
                "propose_cancel_order",
                nameof(ToolExecutionKind.WriteHitlProposal),
                $"orderId={orderId}",
                "Order not found or invalid identifier.",
                Succeeded: false,
                sw.ElapsedMilliseconds));

            return new { status = "rejected", message = $"Could not find an authorized order matching '{orderId}'." };
        }

        var precheck = await _ordersModule.PrecheckOrderActionForCurrentUserAsync(
            resolvedGuid.Value,
            OrderActionKind.Cancel,
            _cancellationToken);
        sw.Stop();

        if (precheck.IsFailure)
        {
            _traces.Add(new ExecutedToolCallTrace(
                "propose_cancel_order",
                nameof(ToolExecutionKind.WriteHitlProposal),
                $"orderId={resolvedGuid}",
                $"Blocked ({precheck.Error.Code}): {precheck.Error.Description}",
                Succeeded: false,
                sw.ElapsedMilliseconds));

            return new { status = "forbidden_or_missing", code = precheck.Error.Code, message = precheck.Error.Description };
        }

        var snap = precheck.Value;
        if (!snap.IsAllowed)
        {
            _traces.Add(new ExecutedToolCallTrace(
                "propose_cancel_order",
                nameof(ToolExecutionKind.WriteHitlProposal),
                $"orderId={snap.OrderId}",
                $"Precondition failed: {snap.DenialReason}",
                Succeeded: false,
                sw.ElapsedMilliseconds));

            return new { status = "invalid_state", message = snap.DenialReason };
        }

        if (_pendingConfirmations.All(p => !(p.OrderId == snap.OrderId && p.ActionType == "CancelOrder")))
        {
            _pendingConfirmations.Add(new PendingHitlActionResponse(
                ProposalId: Guid.NewGuid().ToString("N")[..10],
                ActionType: "CancelOrder",
                OrderId: snap.OrderId,
                CurrentStatus: snap.CurrentStatus,
                Currency: snap.Currency,
                TotalAmount: snap.TotalAmount,
                LineCount: snap.LineCount,
                CancellationReason: effectiveReason,
                ConfirmationPrompt: $"Confirm cancellation of Order {snap.OrderId.ToString()[..8].ToUpperInvariant()} ({snap.TotalAmount:N2} {snap.Currency}) — Reason: '{effectiveReason}'?"));
        }

        _traces.Add(new ExecutedToolCallTrace(
            "propose_cancel_order",
            nameof(ToolExecutionKind.WriteHitlProposal),
            $"orderId={snap.OrderId}, reason='{effectiveReason}'",
            "HITL Confirmation Card staged (awaiting explicit human approval; DB untouched).",
            Succeeded: true,
            sw.ElapsedMilliseconds));

        return new
        {
            status = "awaiting_human_confirmation",
            orderId = snap.OrderId,
            reason = effectiveReason,
            note = "Order was NOT cancelled yet. Inform the trader that a Confirmation Card has been displayed for their approval."
        };
    }

    private async Task<Guid?> ResolveOrderIdAsync(string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId))
        {
            return null;
        }

        var cleaned = rawId.Trim().Trim('#');
        if (Guid.TryParse(cleaned, out var fullGuid))
        {
            return fullGuid;
        }

        // Allow matching by short prefix (e.g. first 8 hex characters shown in UI table) within the caller's authorized orders
        var normalizedPrefix = cleaned.Replace("-", string.Empty, StringComparison.Ordinal);
        if (normalizedPrefix.Length < 4)
        {
            return null;
        }

        var recent = await _ordersModule.ListRecentOrdersForCurrentUserAsync(statusFilter: null, limit: 25, _cancellationToken);
        if (recent.IsFailure)
        {
            return null;
        }

        var matches = recent.Value
            .Where(o => o.OrderId.ToString("N").StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase) ||
                        o.OrderId.ToString().StartsWith(cleaned, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return matches.Count == 1 ? matches[0].OrderId : null;
    }
}
