using TradeFlow.Application.AI.Models;

namespace TradeFlow.Application.AI.Tools;

public enum ToolExecutionKind
{
    ReadAuto = 1,
    WriteHitlProposal = 2
}

public sealed record ExecutedToolCallTrace(
    string ToolName,
    string Kind,
    string ArgumentsSummary,
    string OutcomeSummary,
    bool Succeeded,
    long DurationMs);

public sealed record PendingHitlActionResponse(
    string ProposalId,
    string ActionType,
    Guid OrderId,
    string CurrentStatus,
    string Currency,
    decimal TotalAmount,
    int LineCount,
    string? CancellationReason,
    string ConfirmationPrompt);

public sealed record OperationsCopilotResponse(
    string AssistantReply,
    IReadOnlyList<ExecutedToolCallTrace> ExecutedTools,
    IReadOnlyList<PendingHitlActionResponse> PendingConfirmations,
    AiTokenUsageSummary Telemetry);
