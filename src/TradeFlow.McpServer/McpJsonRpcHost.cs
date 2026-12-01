using System.Text.Json;
using System.Text.Json.Nodes;
using TradeFlow.Application.Catalog.Contracts;
using TradeFlow.Application.Inventory.Contracts;

namespace TradeFlow.McpServer;

/// <summary>
/// Dependency-free Model Context Protocol (MCP) JSON-RPC 2.0 server over stdio (ADR-0023).
/// Exposes strictly read-only Catalog and Inventory tools/resources and writes diagnostics solely to stderr,
/// keeping stdout 100% pure for newline-delimited JSON-RPC frames.
/// </summary>
public sealed class McpJsonRpcHost
{
    public const string ProtocolVersion = "2024-11-05";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly Func<CancellationToken, Task<IReadOnlyList<CatalogProductSnapshot>>> _listCatalogAsync;
    private readonly Func<string?, CancellationToken, Task<IReadOnlyList<InventoryStockSnapshot>>> _getInventoryAsync;
    private readonly TextWriter _errorLog;

    public McpJsonRpcHost(
        Func<CancellationToken, Task<IReadOnlyList<CatalogProductSnapshot>>> listCatalogAsync,
        Func<string?, CancellationToken, Task<IReadOnlyList<InventoryStockSnapshot>>> getInventoryAsync,
        TextWriter? errorLog = null)
    {
        _listCatalogAsync = listCatalogAsync;
        _getInventoryAsync = getInventoryAsync;
        _errorLog = errorLog ?? TextWriter.Null;
    }

    public async Task RunAsync(
        TextReader input,
        TextWriter output,
        CancellationToken cancellationToken = default)
    {
        await _errorLog.WriteLineAsync("[TradeFlow.McpServer] Listening for MCP JSON-RPC 2.0 frames on stdin (logs on stderr).");

        while (!cancellationToken.IsCancellationRequested &&
               await input.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var responseJson = await ProcessRequestLineAsync(line, cancellationToken);
            if (responseJson is not null)
            {
                await output.WriteLineAsync(responseJson);
                await output.FlushAsync(cancellationToken);
            }
        }
    }

    public async Task<string?> ProcessRequestLineAsync(
        string rawJsonLine,
        CancellationToken cancellationToken = default)
    {
        JsonNode? requestNode;
        try
        {
            requestNode = JsonNode.Parse(rawJsonLine);
        }
        catch (JsonException ex)
        {
            await _errorLog.WriteLineAsync($"[TradeFlow.McpServer] Invalid JSON frame: {ex.Message}");
            return BuildErrorResponse(null, -32700, "Parse error");
        }

        if (requestNode is not JsonObject obj)
        {
            return BuildErrorResponse(null, -32600, "Invalid Request");
        }

        var idNode = obj["id"]?.DeepClone();
        var method = obj["method"]?.GetValue<string>();
        var paramsObj = obj["params"] as JsonObject;

        // JSON-RPC notifications (no "id") receive no response
        if (idNode is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(method))
        {
            return BuildErrorResponse(idNode, -32600, "Missing method");
        }

        try
        {
            JsonNode resultNode = method switch
            {
                "initialize" => HandleInitialize(),
                "ping" => new JsonObject(),
                "tools/list" => HandleToolsList(),
                "tools/call" => await HandleToolsCallAsync(paramsObj, cancellationToken),
                "resources/list" => HandleResourcesList(),
                "resources/read" => await HandleResourcesReadAsync(paramsObj, cancellationToken),
                _ => throw new McpMethodNotFoundException(method)
            };

            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idNode,
                ["result"] = resultNode
            }.ToJsonString(JsonOptions);
        }
        catch (McpMethodNotFoundException ex)
        {
            return BuildErrorResponse(idNode, -32601, $"Method not found: {ex.Method}");
        }
        catch (McpInvalidParamsException ex)
        {
            return BuildErrorResponse(idNode, -32602, ex.Message);
        }
        catch (Exception ex)
        {
            await _errorLog.WriteLineAsync($"[TradeFlow.McpServer] Error handling '{method}': {ex.Message}");
            return BuildErrorResponse(idNode, -32603, "Internal server error while executing MCP request.");
        }
    }

    private static JsonObject HandleInitialize()
    {
        return new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false },
                ["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "tradeflow-mcp-server",
                ["version"] = "1.0.0"
            }
        };
    }

    private static JsonObject HandleToolsList()
    {
        return new JsonObject
        {
            ["tools"] = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = "list_catalog_products",
                    ["description"] = "Lists active TradeFlow B2B industrial commodities, SKUs, reference prices, currencies, and MOQs (read-only).",
                    ["inputSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["category"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] = "Optional category filter (e.g. Base Metals, Energy Materials)."
                            }
                        }
                    }
                },
                new JsonObject
                {
                    ["name"] = "get_live_inventory",
                    ["description"] = "Reads live warehouse stock levels (on-hand, allocated, and available units) for TradeFlow SKUs (read-only).",
                    ["inputSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["sku"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] = "Optional exact or partial SKU filter (e.g. SKU-COPPER-002)."
                            }
                        }
                    }
                }
            }
        };
    }

    private async Task<JsonObject> HandleToolsCallAsync(JsonObject? paramsObj, CancellationToken cancellationToken)
    {
        var toolName = paramsObj?["name"]?.GetValue<string>();
        var args = paramsObj?["arguments"] as JsonObject;

        if (string.IsNullOrWhiteSpace(toolName))
        {
            throw new McpInvalidParamsException("Tool 'name' is required.");
        }

        string textResult;
        switch (toolName)
        {
            case "list_catalog_products":
                var categoryFilter = args?["category"]?.GetValue<string>();
                var products = await _listCatalogAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(categoryFilter))
                {
                    products = products
                        .Where(p => p.Category.Contains(categoryFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }

                textResult = JsonSerializer.Serialize(products, JsonOptions);
                break;

            case "get_live_inventory":
                var sku = args?["sku"]?.GetValue<string>();
                var stock = await _getInventoryAsync(sku, cancellationToken);
                textResult = JsonSerializer.Serialize(stock, JsonOptions);
                break;

            default:
                throw new McpInvalidParamsException($"Unknown read-only MCP tool '{toolName}'.");
        }

        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = textResult
                }
            },
            ["isError"] = false
        };
    }

    private static JsonObject HandleResourcesList()
    {
        return new JsonObject
        {
            ["resources"] = new JsonArray
            {
                new JsonObject
                {
                    ["uri"] = "tradeflow://catalog/products",
                    ["name"] = "TradeFlow Active Commodity Catalog",
                    ["description"] = "Live JSON snapshot of active industrial commodities, prices, and MOQs.",
                    ["mimeType"] = "application/json"
                },
                new JsonObject
                {
                    ["uri"] = "tradeflow://architecture/overview",
                    ["name"] = "TradeFlow Modular Monolith Architecture",
                    ["description"] = "Bounded contexts, schema isolation, and AI guardrails summary.",
                    ["mimeType"] = "text/markdown"
                }
            }
        };
    }

    private async Task<JsonObject> HandleResourcesReadAsync(JsonObject? paramsObj, CancellationToken cancellationToken)
    {
        var uri = paramsObj?["uri"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(uri))
        {
            throw new McpInvalidParamsException("Resource 'uri' is required.");
        }

        return uri switch
        {
            "tradeflow://catalog/products" => new JsonObject
            {
                ["contents"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["uri"] = uri,
                        ["mimeType"] = "application/json",
                        ["text"] = JsonSerializer.Serialize(await _listCatalogAsync(cancellationToken), JsonOptions)
                    }
                }
            },
            "tradeflow://architecture/overview" => new JsonObject
            {
                ["contents"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["uri"] = uri,
                        ["mimeType"] = "text/markdown",
                        ["text"] = "# TradeFlow Modular Monolith\n- Bounded Contexts: Orders (`orders`), Inventory (`inventory`), Catalog (`catalog`), Customers (`customers`), AI (`ai`).\n- Security: OAuth2/OIDC JWT + customer_id tenant isolation + HITL write gates."
                    }
                }
            },
            _ => throw new McpInvalidParamsException($"Unknown MCP resource URI '{uri}'.")
        };
    }

    private static string BuildErrorResponse(JsonNode? idNode, int code, string message)
    {
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        }.ToJsonString(JsonOptions);
    }

    private sealed class McpMethodNotFoundException(string method) : Exception
    {
        public string Method { get; } = method;
    }

    private sealed class McpInvalidParamsException(string message) : Exception(message);
}
