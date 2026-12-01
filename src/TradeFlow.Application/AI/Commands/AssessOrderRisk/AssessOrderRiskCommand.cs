using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using TradeFlow.Application.AI.Models;
using TradeFlow.Application.AI.Workflows;
using TradeFlow.Application.Common.Models;
using TradeFlow.Application.Customers.Contracts;
using TradeFlow.Application.Inventory.Contracts;
using TradeFlow.Application.Orders.Contracts;

namespace TradeFlow.Application.AI.Commands.AssessOrderRisk;

public sealed record AssessOrderRiskCommand(Guid OrderId) : IRequest<Result<OrderRiskAssessmentResponse>>;

public sealed class AssessOrderRiskCommandValidator : AbstractValidator<AssessOrderRiskCommand>
{
    public AssessOrderRiskCommandValidator()
    {
        RuleFor(x => x.OrderId).NotEmpty().WithMessage("OrderId is required.");
    }
}

/// <summary>
/// Deterministic Multi-Stage Workflow + Evaluator for pre-submission Trade Risk &amp; Readiness (ADR-0023).
/// Executes deterministic Inventory, Customer Credit/Contract, and Order Invariant checks in C# first,
/// locks the authoritative <c>Verdict</c> (<c>Ready</c> | <c>Caution</c> | <c>Blocked</c>), and invokes
/// <see cref="IChatClient"/> strictly once for executive synthesis (with deterministic fallback if AI is offline).
/// </summary>
public sealed class AssessOrderRiskCommandHandler
    : IRequestHandler<AssessOrderRiskCommand, Result<OrderRiskAssessmentResponse>>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonElement SynthesisSchema = AIJsonUtilities.CreateJsonSchema(
        typeof(LlmRiskSynthesisSchema),
        serializerOptions: JsonOptions);

    private readonly IOrdersModule _ordersModule;
    private readonly IInventoryModule _inventoryModule;
    private readonly ICustomersModule _customersModule;
    private readonly IChatClient _chatClient;
    private readonly ILogger<AssessOrderRiskCommandHandler> _logger;

    public AssessOrderRiskCommandHandler(
        IOrdersModule ordersModule,
        IInventoryModule inventoryModule,
        ICustomersModule customersModule,
        IChatClient chatClient,
        ILogger<AssessOrderRiskCommandHandler> logger)
    {
        _ordersModule = ordersModule;
        _inventoryModule = inventoryModule;
        _customersModule = customersModule;
        _chatClient = chatClient;
        _logger = logger;
    }

    public async Task<Result<OrderRiskAssessmentResponse>> Handle(
        AssessOrderRiskCommand request,
        CancellationToken cancellationToken)
    {
        // Stage 1: Tenant-verified Order Fetch (enforces ADR-0013 BOLA)
        var orderResult = await _ordersModule.GetOrderReadinessSnapshotForCurrentUserAsync(
            request.OrderId,
            cancellationToken);

        if (orderResult.IsFailure)
        {
            return Result.Failure<OrderRiskAssessmentResponse>(orderResult.Error);
        }

        var order = orderResult.Value;
        var checks = new List<RiskCheckItem>();

        // Stage 2A: Deterministic Order Lifecycle & Minimum Value Gate
        var swOrder = Stopwatch.StartNew();
        if (order.Lines.Count == 0)
        {
            checks.Add(new RiskCheckItem("OrderInvariants", "Blocked", "Order has 0 line items.", swOrder.ElapsedMilliseconds));
        }
        else if (order.MinimumOrderValue.HasValue && order.TotalAmount < order.MinimumOrderValue.Value)
        {
            checks.Add(new RiskCheckItem(
                "OrderInvariants",
                "Blocked",
                $"Order total ({order.TotalAmount:N2} {order.Currency}) is below minimum order value ({order.MinimumOrderValue.Value:N2} {order.Currency}).",
                swOrder.ElapsedMilliseconds));
        }
        else if (!string.Equals(order.Status, "Draft", StringComparison.OrdinalIgnoreCase))
        {
            checks.Add(new RiskCheckItem(
                "OrderInvariants",
                "Caution",
                $"Order is already '{order.Status}' (not a modifiable Draft).",
                swOrder.ElapsedMilliseconds));
        }
        else
        {
            checks.Add(new RiskCheckItem(
                "OrderInvariants",
                "Passed",
                $"Draft order with {order.Lines.Count} line(s) totaling {order.TotalAmount:N2} {order.Currency}.",
                swOrder.ElapsedMilliseconds));
        }

        // Stage 2B: Deterministic Live Inventory Stock Check (indexed batch query by ProductId)
        var swInv = Stopwatch.StartNew();
        if (order.Lines.Count == 0)
        {
            swInv.Stop();
            checks.Add(new RiskCheckItem(
                "InventoryAvailability",
                "Caution",
                "No order lines present to evaluate warehouse stock.",
                swInv.ElapsedMilliseconds));
        }
        else
        {
            var groupedLines = order.Lines
                .GroupBy(l => l.ProductId)
                .Select(g => (
                    ProductId: g.Key,
                    Sku: g.First().Sku,
                    RequestedQuantity: g.Sum(x => x.Quantity)))
                .ToList();

            var productIds = groupedLines.Select(x => x.ProductId).ToList();
            var stockList = await _inventoryModule.GetStockByProductIdsAsync(productIds, cancellationToken);
            var stockByProductId = stockList.ToDictionary(s => s.ProductId);
            var stockIssues = new List<string>();

            foreach (var item in groupedLines)
            {
                if (!stockByProductId.TryGetValue(item.ProductId, out var stock))
                {
                    stockIssues.Add($"{item.Sku}: no inventory record found");
                }
                else if (stock.AvailableQuantity < item.RequestedQuantity)
                {
                    stockIssues.Add($"{item.Sku}: requested {item.RequestedQuantity}, available {stock.AvailableQuantity}");
                }
            }

            swInv.Stop();
            checks.Add(stockIssues.Count > 0
                ? new RiskCheckItem("InventoryAvailability", "Blocked", $"Insufficient stock -> {string.Join("; ", stockIssues)}.", swInv.ElapsedMilliseconds)
                : new RiskCheckItem("InventoryAvailability", "Passed", $"All {groupedLines.Count} commodity SKU(s) have sufficient available stock.", swInv.ElapsedMilliseconds));
        }

        // Stage 2C: Deterministic Customer Credit Limit & Contract Check
        var swCust = Stopwatch.StartNew();
        var customer = await _customersModule.GetCustomerRiskProfileAsync(order.CustomerId, cancellationToken);
        swCust.Stop();

        if (customer is null)
        {
            checks.Add(new RiskCheckItem(
                "CustomerCreditAndContracts",
                "Caution",
                "No corporate credit profile registered in Customers module for this tenant.",
                swCust.ElapsedMilliseconds));
        }
        else if (!customer.IsActive)
        {
            checks.Add(new RiskCheckItem(
                "CustomerCreditAndContracts",
                "Blocked",
                $"Corporate account '{customer.CompanyName}' is inactive.",
                swCust.ElapsedMilliseconds));
        }
        else if (!string.Equals(customer.Currency, order.Currency, StringComparison.OrdinalIgnoreCase))
        {
            checks.Add(new RiskCheckItem(
                "CustomerCreditAndContracts",
                "Caution",
                $"Currency mismatch: order is in {order.Currency} while {customer.CompanyName} credit limit ({customer.CreditLimit:N2} {customer.Currency}) is in {customer.Currency}. Manual FX treasury verification required.",
                swCust.ElapsedMilliseconds));
        }
        else if (order.TotalAmount > customer.CreditLimit)
        {
            checks.Add(new RiskCheckItem(
                "CustomerCreditAndContracts",
                "Blocked",
                $"Order total ({order.TotalAmount:N2} {order.Currency}) exceeds {customer.CompanyName} credit limit ({customer.CreditLimit:N2} {customer.Currency}).",
                swCust.ElapsedMilliseconds));
        }
        else if (customer.ActiveContractsCount == 0)
        {
            checks.Add(new RiskCheckItem(
                "CustomerCreditAndContracts",
                "Caution",
                $"{customer.CompanyName} ({customer.Tier}, credit limit {customer.CreditLimit:N2} {customer.Currency}) has no active commercial contracts.",
                swCust.ElapsedMilliseconds));
        }
        else
        {
            checks.Add(new RiskCheckItem(
                "CustomerCreditAndContracts",
                "Passed",
                $"{customer.CompanyName} ({customer.Tier}, Net {customer.PaymentTermsDays}d, limit {customer.CreditLimit:N2} {customer.Currency}, {customer.ActiveContractsCount} active contract(s), max rebate {customer.MaxActiveDiscountPercent:F1}%).",
                swCust.ElapsedMilliseconds));
        }

        // Stage 3: Authoritative Deterministic Risk Verdict Gate (LLM cannot override this!)
        var authoritativeVerdict = checks.Any(c => c.Status == "Blocked")
            ? "Blocked"
            : checks.Any(c => c.Status == "Caution")
                ? "Caution"
                : "Ready";

        // Stage 4: Single-Call LLM Executive Synthesis (with graceful deterministic fallback)
        var (brief, actions, telemetry) = await SynthesizeExecutiveReportAsync(
            order,
            customer,
            authoritativeVerdict,
            checks,
            cancellationToken);

        return Result.Success(new OrderRiskAssessmentResponse(
            order.OrderId,
            order.Status,
            authoritativeVerdict,
            order.TotalAmount,
            order.Currency,
            customer?.CompanyName,
            customer?.CreditLimit,
            checks,
            brief,
            actions,
            telemetry));
    }

    private async Task<(string Brief, IReadOnlyList<string> Actions, AiTokenUsageSummary Telemetry)> SynthesizeExecutiveReportAsync(
        OrderReadinessSnapshot order,
        CustomerRiskProfileSnapshot? customer,
        string verdict,
        IReadOnlyList<RiskCheckItem> checks,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are the TradeFlow Senior Trade Risk Advisor.");
        sb.AppendLine($"The deterministic C# risk gate has ALREADY computed Verdict = '{verdict}'. Never contradict this verdict.");
        sb.AppendLine("Write a concise Portuguese executive brief (2-3 sentences) and 2-4 concrete recommended actions based strictly on the verified checks below:");
        sb.AppendLine($"- Order: {order.OrderId} | Status: {order.Status} | Total: {order.TotalAmount:N2} {order.Currency} | Lines: {order.Lines.Count}");
        if (customer is not null)
        {
            sb.AppendLine($"- Customer: {customer.CompanyName} | Tier: {customer.Tier} | Credit Limit: {customer.CreditLimit:N2} {customer.Currency}");
        }

        foreach (var check in checks)
        {
            sb.AppendLine($"- [{check.Status}] {check.Stage}: {check.Detail}");
        }

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, sb.ToString()),
            new(ChatRole.User, "Gere o parecer executivo de risco e os próximos passos recomendados para este pedido.")
        };

        var options = new ChatOptions
        {
            Temperature = 0.0f,
            MaxOutputTokens = 350,
            ResponseFormat = ChatResponseFormat.ForJsonSchema(
                schema: SynthesisSchema,
                schemaName: "trade_risk_synthesis",
                schemaDescription: "Executive risk summary and recommended actions grounded in deterministic workflow checks.")
        };

        var sw = Stopwatch.StartNew();
        try
        {
            var response = await _chatClient.GetResponseAsync(messages, options, cancellationToken);
            sw.Stop();

            var cleanJson = StripMarkdownFence(response.Text);
            var parsed = JsonSerializer.Deserialize<LlmRiskSynthesisSchema>(cleanJson, JsonOptions);
            if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.ExecutiveBrief))
            {
                var provider = _chatClient.GetService<ChatClientMetadata>()?.ProviderName ?? "AI";
                var modelId = response.ModelId
                    ?? _chatClient.GetService<ChatClientMetadata>()?.DefaultModelId
                    ?? "unknown";

                var inTok = response.Usage?.InputTokenCount ?? 0;
                var outTok = response.Usage?.OutputTokenCount ?? 0;
                var totTok = response.Usage?.TotalTokenCount ?? (inTok + outTok);

                return (
                    parsed.ExecutiveBrief.Trim(),
                    parsed.RecommendedActions?.Where(a => !string.IsNullOrWhiteSpace(a)).Take(4).ToList() ?? [],
                    new AiTokenUsageSummary(provider, modelId, inTok, outTok, totTok, sw.ElapsedMilliseconds));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AssessOrderRisk] LLM synthesis unavailable; falling back to deterministic summary.");
        }

        sw.Stop();
        var fallbackBrief = verdict switch
        {
            "Blocked" => $"Pedido bloqueado pelo gate determinístico de risco ({string.Join(" | ", checks.Where(c => c.Status == "Blocked").Select(c => c.Detail))}).",
            "Caution" => $"Pedido em estado de atenção ({string.Join(" | ", checks.Where(c => c.Status == "Caution").Select(c => c.Detail))}).",
            _ => $"Pedido aprovado em todas as verificações determinísticas ({order.Lines.Count} linha(s), {order.TotalAmount:N2} {order.Currency}) e pronto para submissão."
        };

        var fallbackActions = checks
            .Where(c => c.Status != "Passed")
            .Select(c => $"Resolver {c.Stage}: {c.Detail}")
            .DefaultIfEmpty("Prosseguir com a submissão do pedido para reserva de estoque.")
            .ToList();

        return (
            fallbackBrief,
            fallbackActions,
            new AiTokenUsageSummary("DeterministicFallback", "rule-engine", 0, 0, 0, sw.ElapsedMilliseconds));
    }

    private static string StripMarkdownFence(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "{}";
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var nl = trimmed.IndexOf('\n');
            if (nl >= 0)
            {
                trimmed = trimmed[(nl + 1)..];
            }

            if (trimmed.EndsWith("```", StringComparison.Ordinal))
            {
                trimmed = trimmed[..^3];
            }
        }

        return trimmed.Trim();
    }
}
