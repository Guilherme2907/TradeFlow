using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using TradeFlow.Application.AI.Exceptions;
using TradeFlow.Infrastructure.Modules.AI.Configuration;

namespace TradeFlow.Infrastructure.Modules.AI.Providers;

/// <summary>
/// Provider-agnostic <see cref="IChatClient"/> adapter for Google Gemini REST API (<c>v1beta</c>).
/// Supports native constrained decoding (<c>responseJsonSchema</c>), native Function/Tool Calling
/// (<c>functionDeclarations</c> / <c>functionCall</c> / <c>functionResponse</c>), SSE token streaming,
/// token usage reporting, and <c>x-goog-api-key</c> header hygiene (ADR-0020 / ADR-0022).
/// </summary>
public sealed class GeminiChatClient : IChatClient
{
    private static readonly JsonSerializerOptions WireJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly GeminiProviderOptions _options;
    private readonly ChatClientMetadata _metadata;

    public GeminiChatClient(HttpClient httpClient, GeminiProviderOptions options)
    {
        _httpClient = httpClient;
        _options = options;
        _metadata = new ChatClientMetadata(
            providerName: "GoogleGemini",
            providerUri: new Uri(options.BaseUrl),
            defaultModelId: options.Model);
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var apiKey = ResolveApiKey();
        var model = options?.ModelId ?? _options.Model;
        var endpoint = $"{_options.BaseUrl.TrimEnd('/')}/models/{model}:generateContent";

        var payload = BuildRequestPayload(messages, options);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(payload, options: WireJsonOptions)
        };
        request.Headers.Add("x-goog-api-key", apiKey);

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessOrThrowAsync(response, cancellationToken);

        var geminiResponse = await response.Content.ReadFromJsonAsync<GeminiGenerateContentResponse>(WireJsonOptions, cancellationToken);
        var (chatMessage, hasToolCalls) = ParseAssistantMessage(geminiResponse);

        var result = new ChatResponse(chatMessage)
        {
            ModelId = geminiResponse?.ModelVersion ?? model,
            FinishReason = hasToolCalls ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop
        };

        if (geminiResponse?.UsageMetadata is { } usage)
        {
            result.Usage = new UsageDetails
            {
                InputTokenCount = usage.PromptTokenCount,
                OutputTokenCount = usage.CandidatesTokenCount,
                TotalTokenCount = usage.TotalTokenCount ?? (usage.PromptTokenCount + usage.CandidatesTokenCount)
            };
        }

        return result;
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var apiKey = ResolveApiKey();
        var model = options?.ModelId ?? _options.Model;
        var endpoint = $"{_options.BaseUrl.TrimEnd('/')}/models/{model}:streamGenerateContent?alt=sse";

        var payload = BuildRequestPayload(messages, options);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(payload, options: WireJsonOptions)
        };
        request.Headers.Add("x-goog-api-key", apiKey);

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessOrThrowAsync(response, cancellationToken);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!cancellationToken.IsCancellationRequested &&
               await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var jsonChunk = line["data:".Length..].Trim();
            if (string.IsNullOrEmpty(jsonChunk) || jsonChunk == "[DONE]")
            {
                continue;
            }

            var chunk = JsonSerializer.Deserialize<GeminiGenerateContentResponse>(jsonChunk, WireJsonOptions);
            var text = ExtractCandidateText(chunk);
            if (!string.IsNullOrEmpty(text))
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, text)
                {
                    ModelId = chunk?.ModelVersion ?? model
                };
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

    private string ResolveApiKey()
    {
        var apiKey = !string.IsNullOrWhiteSpace(_options.ApiKey)
            ? _options.ApiKey
            : Environment.GetEnvironmentVariable("GEMINI_API_KEY");

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new AiProviderException(
                "AI_PROVIDER_NOT_CONFIGURED",
                "Google Gemini API key is not configured. Run 'dotnet user-secrets set \"AI:Gemini:ApiKey\" \"<YOUR_KEY>\" --project src/TradeFlow.Api' or set GEMINI_API_KEY, or switch 'AI:Provider' to 'Ollama'.");
        }

        return apiKey.Trim();
    }

    private static GeminiGenerateContentRequest BuildRequestPayload(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options)
    {
        var systemBuilder = new StringBuilder();
        var contents = new List<GeminiContent>();
        var callIdToFunctionName = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var msg in messages)
        {
            if (msg.Role == ChatRole.System)
            {
                if (!string.IsNullOrWhiteSpace(msg.Text))
                {
                    if (systemBuilder.Length > 0)
                    {
                        systemBuilder.AppendLine();
                    }

                    systemBuilder.Append(msg.Text);
                }

                continue;
            }

            if (msg.Role == ChatRole.Assistant)
            {
                var modelParts = new List<GeminiPart>();
                if (!string.IsNullOrWhiteSpace(msg.Text))
                {
                    modelParts.Add(new GeminiPart(Text: msg.Text));
                }

                foreach (var fc in msg.Contents.OfType<FunctionCallContent>())
                {
                    callIdToFunctionName[fc.CallId] = fc.Name;
                    modelParts.Add(new GeminiPart(
                        FunctionCall: new GeminiFunctionCall(
                            fc.Name,
                            fc.Arguments ?? new Dictionary<string, object?>())));
                }

                if (modelParts.Count > 0)
                {
                    contents.Add(new GeminiContent("model", modelParts));
                }

                continue;
            }

            if (msg.Role == ChatRole.Tool)
            {
                var toolParts = new List<GeminiPart>();
                foreach (var frc in msg.Contents.OfType<FunctionResultContent>())
                {
                    var fnName = callIdToFunctionName.TryGetValue(frc.CallId, out var mapped)
                        ? mapped
                        : frc.CallId;

                    toolParts.Add(new GeminiPart(
                        FunctionResponse: new GeminiFunctionResponse(
                            fnName,
                            new Dictionary<string, object?> { ["result"] = frc.Result })));
                }

                if (toolParts.Count > 0)
                {
                    contents.Add(new GeminiContent("user", toolParts));
                }

                continue;
            }

            contents.Add(new GeminiContent("user", [new GeminiPart(Text: msg.Text)]));
        }

        if (contents.Count == 0)
        {
            contents.Add(new GeminiContent("user", [new GeminiPart(Text: string.Empty)]));
        }

        GeminiContent? systemInstruction = systemBuilder.Length > 0
            ? new GeminiContent(null, [new GeminiPart(Text: systemBuilder.ToString())])
            : null;

        IReadOnlyList<GeminiToolBundle>? tools = null;
        if (options?.Tools is { Count: > 0 })
        {
            var declarations = options.Tools
                .OfType<AIFunctionDeclaration>()
                .Select(fn => new GeminiFunctionDeclaration(
                    fn.Name,
                    fn.Description,
                    SanitizeToolParametersSchema(fn.JsonSchema)))
                .ToList();

            if (declarations.Count > 0)
            {
                tools = [new GeminiToolBundle(declarations)];
            }
        }

        string? responseMimeType = null;
        JsonNode? responseJsonSchema = null;

        if (tools is null && options?.ResponseFormat is ChatResponseFormatJson jsonFormat)
        {
            responseMimeType = "application/json";
            if (jsonFormat.Schema is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } schemaElement)
            {
                responseJsonSchema = SanitizeJsonSchema(schemaElement, stripAdditionalProperties: false);
            }
        }

        var generationConfig = new GeminiGenerationConfig(
            Temperature: options?.Temperature,
            MaxOutputTokens: options?.MaxOutputTokens,
            ResponseMimeType: responseMimeType,
            ResponseJsonSchema: responseJsonSchema);

        return new GeminiGenerateContentRequest(systemInstruction, contents, tools, generationConfig);
    }

    private static JsonNode? SanitizeToolParametersSchema(JsonElement schemaElement)
    {
        if (schemaElement.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return null;
        }

        var sanitized = SanitizeJsonSchema(schemaElement, stripAdditionalProperties: true);
        if (sanitized is JsonObject obj &&
            (obj["properties"] is not JsonObject props || props.Count == 0))
        {
            return null;
        }

        return sanitized;
    }

    private static JsonNode? SanitizeJsonSchema(JsonElement schemaElement, bool stripAdditionalProperties)
    {
        var node = JsonNode.Parse(schemaElement.GetRawText());
        CleanSchemaRecursive(node, stripAdditionalProperties);
        return node;
    }

    private static void CleanSchemaRecursive(JsonNode? node, bool stripAdditionalProperties)
    {
        if (node is JsonObject obj)
        {
            obj.Remove("$schema");
            if (stripAdditionalProperties)
            {
                obj.Remove("additionalProperties");
            }

            foreach (var kvp in obj.ToList())
            {
                CleanSchemaRecursive(kvp.Value, stripAdditionalProperties);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                CleanSchemaRecursive(item, stripAdditionalProperties);
            }
        }
    }

    private static (ChatMessage Message, bool HasToolCalls) ParseAssistantMessage(GeminiGenerateContentResponse? response)
    {
        var parts = response?.Candidates?.FirstOrDefault()?.Content?.Parts ?? [];
        var contents = new List<AIContent>();
        var hasToolCalls = false;
        var idx = 0;

        foreach (var part in parts)
        {
            if (part.FunctionCall is { Name.Length: > 0 } fc)
            {
                hasToolCalls = true;
                var args = ConvertJsonArgsToDictionary(fc.Args);
                contents.Add(new FunctionCallContent($"gemini_call_{++idx}", fc.Name, args));
            }
            else if (!string.IsNullOrEmpty(part.Text))
            {
                contents.Add(new TextContent(part.Text));
            }
        }

        return (new ChatMessage(ChatRole.Assistant, contents), hasToolCalls);
    }

    private static IDictionary<string, object?> ConvertJsonArgsToDictionary(JsonElement? argsElement)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (argsElement is not { ValueKind: JsonValueKind.Object } obj)
        {
            return dict;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            dict[prop.Name] = prop.Value.Clone();
        }

        return dict;
    }

    private static string ExtractCandidateText(GeminiGenerateContentResponse? response)
    {
        var parts = response?.Candidates?.FirstOrDefault()?.Content?.Parts;
        if (parts is null || parts.Count == 0)
        {
            return string.Empty;
        }

        return string.Concat(parts.Select(p => p.Text));
    }

    private static async Task EnsureSuccessOrThrowAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new AiProviderException(
                "AI_RATE_LIMITED",
                "Google Gemini rate limit exceeded (HTTP 429). Please wait a few seconds or use the manual Order Composer.");
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new AiProviderException(
            "AI_UPSTREAM_ERROR",
            $"Google Gemini returned HTTP {(int)response.StatusCode}. Details: {Truncate(body, 280)}");
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "empty response";
        }

        return value.Length <= maxLength ? value : $"{value[..maxLength]}...";
    }

    private sealed record GeminiGenerateContentRequest(
        GeminiContent? SystemInstruction,
        IReadOnlyList<GeminiContent> Contents,
        IReadOnlyList<GeminiToolBundle>? Tools,
        GeminiGenerationConfig GenerationConfig);

    private sealed record GeminiToolBundle(
        IReadOnlyList<GeminiFunctionDeclaration> FunctionDeclarations);

    private sealed record GeminiFunctionDeclaration(
        string Name,
        string? Description,
        JsonNode? Parameters);

    private sealed record GeminiContent(
        string? Role,
        IReadOnlyList<GeminiPart> Parts);

    private sealed record GeminiPart(
        string? Text = null,
        GeminiFunctionCall? FunctionCall = null,
        GeminiFunctionResponse? FunctionResponse = null);

    private sealed record GeminiFunctionCall(
        string Name,
        object? Args);

    private sealed record GeminiFunctionResponse(
        string Name,
        IDictionary<string, object?> Response);

    private sealed record GeminiGenerationConfig(
        float? Temperature,
        int? MaxOutputTokens,
        string? ResponseMimeType,
        JsonNode? ResponseJsonSchema);

    private sealed record GeminiGenerateContentResponse(
        IReadOnlyList<GeminiCandidate>? Candidates,
        GeminiUsageMetadata? UsageMetadata,
        string? ModelVersion);

    private sealed record GeminiCandidate(GeminiContent? Content);

    private sealed record GeminiUsageMetadata(
        long PromptTokenCount,
        long CandidatesTokenCount,
        long? TotalTokenCount);

    private static IDictionary<string, object?> ConvertJsonArgsToDictionary(object? rawArgs)
    {
        if (rawArgs is JsonElement el)
        {
            return ConvertJsonArgsToDictionary((JsonElement?)el);
        }

        if (rawArgs is IDictionary<string, object?> existing)
        {
            return existing;
        }

        return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    }
}
