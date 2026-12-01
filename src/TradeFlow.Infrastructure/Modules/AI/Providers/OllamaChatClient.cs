using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using TradeFlow.Application.AI.Exceptions;
using TradeFlow.Infrastructure.Modules.AI.Configuration;

namespace TradeFlow.Infrastructure.Modules.AI.Providers;

/// <summary>
/// Provider-agnostic <see cref="IChatClient"/> adapter for local Ollama inference (<c>/api/chat</c>).
/// Supports structured JSON schemas, NDJSON streaming, and native Function/Tool Calling (<c>tools</c> / <c>tool_calls</c>)
/// for local models such as <c>llama3.2</c> and <c>qwen2.5</c> (ADR-0020 / ADR-0022).
/// </summary>
public sealed class OllamaChatClient : IChatClient
{
    private static readonly JsonSerializerOptions WireJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly OllamaProviderOptions _options;
    private readonly ChatClientMetadata _metadata;

    public OllamaChatClient(HttpClient httpClient, OllamaProviderOptions options)
    {
        _httpClient = httpClient;
        _options = options;
        _metadata = new ChatClientMetadata(
            providerName: "Ollama",
            providerUri: new Uri(options.BaseUrl),
            defaultModelId: options.Model);
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var model = options?.ModelId ?? _options.Model;
        var endpoint = $"{_options.BaseUrl.TrimEnd('/')}/api/chat";
        var payload = BuildRequestPayload(model, messages, options, stream: false);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.PostAsJsonAsync(endpoint, payload, WireJsonOptions, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new AiProviderException(
                "AI_OLLAMA_UNREACHABLE",
                $"Could not connect to local Ollama server at '{_options.BaseUrl}'. Ensure Ollama is running ('ollama serve' and 'ollama pull {model}').",
                ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var err = await response.Content.ReadAsStringAsync(cancellationToken);
                throw new AiProviderException(
                    "AI_UPSTREAM_ERROR",
                    $"Ollama returned HTTP {(int)response.StatusCode}: {err}");
            }

            var ollamaResponse = await response.Content.ReadFromJsonAsync<OllamaChatResponse>(WireJsonOptions, cancellationToken);
            var (assistantMessage, hasToolCalls) = ParseAssistantMessage(ollamaResponse);

            var result = new ChatResponse(assistantMessage)
            {
                ModelId = ollamaResponse?.Model ?? model,
                FinishReason = hasToolCalls ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop
            };

            if (ollamaResponse is not null)
            {
                var inputTokens = ollamaResponse.PromptEvalCount ?? 0;
                var outputTokens = ollamaResponse.EvalCount ?? 0;
                result.Usage = new UsageDetails
                {
                    InputTokenCount = inputTokens,
                    OutputTokenCount = outputTokens,
                    TotalTokenCount = inputTokens + outputTokens
                };
            }

            return result;
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var model = options?.ModelId ?? _options.Model;
        var endpoint = $"{_options.BaseUrl.TrimEnd('/')}/api/chat";
        var payload = BuildRequestPayload(model, messages, options, stream: true);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(payload, options: WireJsonOptions)
        };

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new AiProviderException(
                "AI_UPSTREAM_ERROR",
                $"Ollama streaming returned HTTP {(int)response.StatusCode}: {err}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!cancellationToken.IsCancellationRequested &&
               await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var chunk = JsonSerializer.Deserialize<OllamaChatResponse>(line, WireJsonOptions);
            var text = chunk?.Message?.Content;
            if (!string.IsNullOrEmpty(text))
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, text)
                {
                    ModelId = chunk?.Model ?? model
                };
            }

            if (chunk?.Done == true)
            {
                yield break;
            }
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is not null)
        {
            return null;
        }

        if (serviceType == typeof(ChatClientMetadata))
        {
            return _metadata;
        }

        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
    }

    private static OllamaChatRequest BuildRequestPayload(
        string model,
        IEnumerable<ChatMessage> messages,
        ChatOptions? options,
        bool stream)
    {
        var wireMessages = new List<OllamaMessage>();

        foreach (var msg in messages)
        {
            if (msg.Role == ChatRole.Tool)
            {
                foreach (var frc in msg.Contents.OfType<FunctionResultContent>())
                {
                    var serialized = frc.Result is string s
                        ? s
                        : JsonSerializer.Serialize(frc.Result, WireJsonOptions);
                    wireMessages.Add(new OllamaMessage("tool", serialized));
                }

                continue;
            }

            if (msg.Role == ChatRole.Assistant)
            {
                var fcs = msg.Contents.OfType<FunctionCallContent>().ToList();
                IReadOnlyList<OllamaToolCall>? toolCalls = fcs.Count > 0
                    ? fcs.Select(fc => new OllamaToolCall(
                        new OllamaFunctionInvocation(
                            fc.Name,
                            fc.Arguments ?? new Dictionary<string, object?>())))
                        .ToList()
                    : null;

                wireMessages.Add(new OllamaMessage("assistant", msg.Text ?? string.Empty, toolCalls));
                continue;
            }

            var role = msg.Role == ChatRole.System ? "system" : "user";
            wireMessages.Add(new OllamaMessage(role, msg.Text ?? string.Empty));
        }

        IReadOnlyList<OllamaToolDefinition>? tools = null;
        if (options?.Tools is { Count: > 0 })
        {
            var mapped = options.Tools
                .OfType<AIFunctionDeclaration>()
                .Select(fn => new OllamaToolDefinition(
                    "function",
                    new OllamaToolFunctionSpec(fn.Name, fn.Description, fn.JsonSchema)))
                .ToList();

            if (mapped.Count > 0)
            {
                tools = mapped;
            }
        }

        object? format = null;
        if (tools is null && options?.ResponseFormat is ChatResponseFormatJson jsonFormat)
        {
            format = jsonFormat.Schema is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } schemaElement
                ? schemaElement
                : "json";
        }

        var modelOptions = options?.Temperature.HasValue == true
            ? new OllamaModelOptions(options.Temperature.Value)
            : null;

        return new OllamaChatRequest(model, wireMessages, stream, format, tools, modelOptions);
    }

    private static (ChatMessage Message, bool HasToolCalls) ParseAssistantMessage(OllamaChatResponse? response)
    {
        var contents = new List<AIContent>();
        var hasToolCalls = false;

        if (!string.IsNullOrEmpty(response?.Message?.Content))
        {
            contents.Add(new TextContent(response.Message.Content));
        }

        var wireCalls = response?.Message?.ToolCalls;
        if (wireCalls is { Count: > 0 })
        {
            var idx = 0;
            foreach (var tc in wireCalls)
            {
                if (string.IsNullOrWhiteSpace(tc.Function?.Name))
                {
                    continue;
                }

                hasToolCalls = true;
                var args = ConvertArgs(tc.Function.Arguments);
                contents.Add(new FunctionCallContent($"ollama_call_{++idx}", tc.Function.Name, args));
            }
        }

        return (new ChatMessage(ChatRole.Assistant, contents), hasToolCalls);
    }

    private static IDictionary<string, object?> ConvertArgs(object? raw)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (raw is JsonElement { ValueKind: JsonValueKind.Object } el)
        {
            foreach (var p in el.EnumerateObject())
            {
                dict[p.Name] = p.Value.Clone();
            }

            return dict;
        }

        if (raw is IDictionary<string, object?> existing)
        {
            return existing;
        }

        return dict;
    }

    private sealed record OllamaChatRequest(
        string Model,
        IReadOnlyList<OllamaMessage> Messages,
        bool Stream,
        object? Format,
        IReadOnlyList<OllamaToolDefinition>? Tools,
        OllamaModelOptions? Options);

    private sealed record OllamaToolDefinition(
        string Type,
        OllamaToolFunctionSpec Function);

    private sealed record OllamaToolFunctionSpec(
        string Name,
        string? Description,
        JsonElement Parameters);

    private sealed record OllamaMessage(
        string Role,
        string Content,
        [property: JsonPropertyName("tool_calls")] IReadOnlyList<OllamaToolCall>? ToolCalls = null);

    private sealed record OllamaToolCall(OllamaFunctionInvocation? Function);

    private sealed record OllamaFunctionInvocation(
        string Name,
        object? Arguments);

    private sealed record OllamaModelOptions(float Temperature);

    private sealed record OllamaChatResponse(
        string? Model,
        OllamaMessage? Message,
        bool Done,
        [property: JsonPropertyName("prompt_eval_count")] long? PromptEvalCount,
        [property: JsonPropertyName("eval_count")] long? EvalCount);
}
