using System.ComponentModel;
using TradeFlow.Application.AI.Models;

namespace TradeFlow.Application.AI.Workflows;

public sealed record RiskCheckItem(
    string Stage,
    string Status,
    string Detail,
    long DurationMs);

public sealed record LlmRiskSynthesisSchema(
    [property: Description("Concise 2-3 sentence executive risk summary in Portuguese or English grounded strictly in the verified workflow findings.")]
    string ExecutiveBrief,
    [property: Description("Up to 4 concrete recommended next actions for the trader or risk manager.")]
    IReadOnlyList<string> RecommendedActions);

public sealed record OrderRiskAssessmentResponse(
    Guid OrderId,
    string OrderStatus,
    string Verdict,
    decimal OrderTotalAmount,
    string Currency,
    string? CompanyName,
    decimal? CustomerCreditLimit,
    IReadOnlyList<RiskCheckItem> DeterministicChecks,
    string ExecutiveBrief,
    IReadOnlyList<string> RecommendedActions,
    AiTokenUsageSummary Telemetry);
