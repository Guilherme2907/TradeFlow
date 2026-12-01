using System.Diagnostics;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using TradeFlow.Application.AI.Exceptions;
using TradeFlow.Application.AI.Models;
using TradeFlow.Application.AI.Tools;
using TradeFlow.Application.Common.Models;
using TradeFlow.Application.Common.Security;
using TradeFlow.Application.Inventory.Contracts;
using TradeFlow.Application.Orders.Contracts;

namespace TradeFlow.Application.AI.Commands.ExecuteOperationsCopilot;

public sealed record ExecuteOperationsCopilotCommand(string Message)
    : IRequest<Result<OperationsCopilotResponse>>;

public sealed class ExecuteOperationsCopilotCommandValidator : AbstractValidator<ExecuteOperationsCopilotCommand>
{
    public ExecuteOperationsCopilotCommandValidator()
    {
        RuleFor(x => x.Message)
            .NotEmpty().WithMessage("Assistant message is required.")
            .MaximumLength(1500).WithMessage("Message cannot exceed 1,500 characters.");
    }
}

public sealed class ExecuteOperationsCopilotCommandHandler
    : IRequestHandler<ExecuteOperationsCopilotCommand, Result<OperationsCopilotResponse>>
{
    public const int MaxToolIterations = 4;

    private const string SystemPrompt = """
        You are the TradeFlow B2B Operations Copilot with live tool access.
        RULES:
        1. Always call the provided tools to inspect live inventory, order summaries, or recent orders — NEVER guess numbers or order IDs.
        2. Tenant security is enforced automatically by the backend JWT context; if a tool reports 'forbidden_or_missing' or 'invalid_state', explain the exact reason clearly without inventing workarounds.
        3. Write actions ('propose_submit_order', 'propose_cancel_order') NEVER modify the database directly; they stage a Human-in-the-Loop Confirmation Card in the UI. Always tell the trader to review and click Confirm on the card if they wish to proceed.
        4. If the trader asks to cancel or submit 'my latest draft order' without giving an ID, call 'list_my_recent_orders' first to find its 'orderId', then call the appropriate 'propose_*' tool with that exact 'orderId'.
        5. Reply concisely in the SAME language as the user's message.
        """;

    private readonly IChatClient _baseChatClient;
    private readonly IOrdersModule _ordersModule;
    private readonly IInventoryModule _inventoryModule;
    private readonly ICurrentUserContext _currentUser;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ExecuteOperationsCopilotCommandHandler> _logger;

    public ExecuteOperationsCopilotCommandHandler(
        IChatClient baseChatClient,
        IOrdersModule ordersModule,
        IInventoryModule inventoryModule,
        ICurrentUserContext currentUser,
        ILoggerFactory loggerFactory,
        ILogger<ExecuteOperationsCopilotCommandHandler> logger)
    {
        _baseChatClient = baseChatClient;
        _ordersModule = ordersModule;
        _inventoryModule = inventoryModule;
        _currentUser = currentUser;
        _loggerFactory = loggerFactory;
        _logger = logger;
    }

    public async Task<Result<OperationsCopilotResponse>> Handle(
        ExecuteOperationsCopilotCommand request,
        CancellationToken cancellationToken)
    {
        if (!_currentUser.IsAuthenticated)
        {
            return Result.Failure<OperationsCopilotResponse>(
                Error.Unauthorized("AUTH_REQUIRED", "Authentication is required to use Operations Copilot."));
        }

        // Request-scoped tool session + per-request FunctionInvokingChatClient (prevents Captive Dependency & caps loops at 4!)
        var toolSession = new OperationsToolSession(_ordersModule, _inventoryModule, cancellationToken);
        using var toolInvokingClient = new ChatClientBuilder(_baseChatClient)
            .UseFunctionInvocation(_loggerFactory, client =>
            {
                client.MaximumIterationsPerRequest = MaxToolIterations;
                client.AllowConcurrentInvocation = false;
            })
            .Build();

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, SystemPrompt),
            new(ChatRole.User, request.Message.Trim())
        };

        var options = new ChatOptions
        {
            Temperature = 0.0f,
            MaxOutputTokens = 500,
            Tools = toolSession.CreateTools()
        };

        var sw = Stopwatch.StartNew();

        try
        {
            var response = await toolInvokingClient.GetResponseAsync(messages, options, cancellationToken);
            sw.Stop();

            var providerName = _baseChatClient.GetService<ChatClientMetadata>()?.ProviderName ?? "AI";
            var modelId = response.ModelId
                ?? _baseChatClient.GetService<ChatClientMetadata>()?.DefaultModelId
                ?? "unknown";

            var inputTokens = response.Usage?.InputTokenCount ?? 0;
            var outputTokens = response.Usage?.OutputTokenCount ?? 0;
            var totalTokens = response.Usage?.TotalTokenCount ?? (inputTokens + outputTokens);

            var replyText = string.IsNullOrWhiteSpace(response.Text)
                ? $"Completed {toolSession.ExecutedTools.Count} tool operation(s)."
                : response.Text.Trim();

            return Result.Success(new OperationsCopilotResponse(
                replyText,
                toolSession.ExecutedTools,
                toolSession.PendingConfirmations,
                new AiTokenUsageSummary(
                    providerName,
                    modelId,
                    inputTokens,
                    outputTokens,
                    totalTokens,
                    sw.ElapsedMilliseconds)));
        }
        catch (AiProviderException ex)
        {
            _logger.LogWarning(ex, "[OperationsCopilot] Upstream AI error {ErrorCode}.", ex.ErrorCode);
            return Result.Failure<OperationsCopilotResponse>(Error.Unavailable(ex.ErrorCode, ex.Message));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[OperationsCopilot] Tool-calling execution failed.");
            return Result.Failure<OperationsCopilotResponse>(
                Error.Unavailable(
                    "AI_OPERATIONS_UNAVAILABLE",
                    "Operations Copilot is temporarily unavailable. You can still inspect and manage orders manually."));
        }
    }
}
