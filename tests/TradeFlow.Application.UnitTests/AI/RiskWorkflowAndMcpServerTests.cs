using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TradeFlow.Application.AI.Commands.AssessOrderRisk;
using TradeFlow.Application.Catalog.Contracts;
using TradeFlow.Application.Common.Models;
using TradeFlow.Application.Customers.Contracts;
using TradeFlow.Application.Inventory.Contracts;
using TradeFlow.Application.Orders.Contracts;
using TradeFlow.McpServer;
using Xunit;

namespace TradeFlow.Application.UnitTests.AI;

public class RiskWorkflowAndMcpServerTests
{
    [Fact]
    public async Task AssessOrderRisk_WhenStockInsufficientAndCreditExceeded_LocksBlockedVerdictEvenIfLlmIsOptimistic()
    {
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        var orders = Substitute.For<IOrdersModule>();
        orders.GetOrderReadinessSnapshotForCurrentUserAsync(orderId, Arg.Any<CancellationToken>())
            .Returns(Result.Success(new OrderReadinessSnapshot(
                orderId,
                customerId,
                "Draft",
                "USD",
                TotalAmount: 600_000m,
                MinimumOrderValue: null,
                [new OrderReadinessLineSnapshot(productId, "SKU-TITAN-008", "Titanium Bar", 30_000m, 20, 600_000m)])));

        var inventory = Substitute.For<IInventoryModule>();
        inventory.GetStockByProductIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns([new InventoryStockSnapshot(productId, "SKU-TITAN-008", 10, 5, AvailableQuantity: 5)]);

        var customers = Substitute.For<ICustomersModule>();
        customers.GetCustomerRiskProfileAsync(customerId, Arg.Any<CancellationToken>())
            .Returns(new CustomerRiskProfileSnapshot(
                customerId, "Alpha Trading Corp", "Enterprise", CreditLimit: 500_000m, "USD", 45, true, 1, 6.5m));

        // Even if the LLM hallucinates an overly optimistic narrative, C# deterministic Verdict stays 'Blocked'
        var singleCallChat = new SingleCallSynthesisChatClient(
            """{"executiveBrief":"Tudo aprovado! Estoque e crédito excelentes, pode submeter agora!","recommendedActions":["Submeter imediatamente"]}""");

        var handler = new AssessOrderRiskCommandHandler(
            orders,
            inventory,
            customers,
            singleCallChat,
            NullLogger<AssessOrderRiskCommandHandler>.Instance);

        var result = await handler.Handle(new AssessOrderRiskCommand(orderId), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Verdict.Should().Be("Blocked");
        result.Value.DeterministicChecks.Should().Contain(c => c.Stage == "InventoryAvailability" && c.Status == "Blocked");
        result.Value.DeterministicChecks.Should().Contain(c => c.Stage == "CustomerCreditAndContracts" && c.Status == "Blocked");
        singleCallChat.CallCount.Should().Be(1, "deterministic workflow invokes the LLM strictly once");
    }

    [Fact]
    public async Task AssessOrderRisk_WhenOrderCurrencyDiffersFromCreditLimitCurrency_FlagsCautionForManualFxReview()
    {
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        var orders = Substitute.For<IOrdersModule>();
        orders.GetOrderReadinessSnapshotForCurrentUserAsync(orderId, Arg.Any<CancellationToken>())
            .Returns(Result.Success(new OrderReadinessSnapshot(
                orderId,
                customerId,
                "Draft",
                "EUR",
                TotalAmount: 5_000_000m,
                MinimumOrderValue: null,
                [new OrderReadinessLineSnapshot(productId, "SKU-COPPER-002", "Copper Cathode", 5_000m, 1_000, 5_000_000m)])));

        var inventory = Substitute.For<IInventoryModule>();
        inventory.GetStockByProductIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns([new InventoryStockSnapshot(productId, "SKU-COPPER-002", 2_000, 0, AvailableQuantity: 2_000)]);

        var customers = Substitute.For<ICustomersModule>();
        customers.GetCustomerRiskProfileAsync(customerId, Arg.Any<CancellationToken>())
            .Returns(new CustomerRiskProfileSnapshot(
                customerId, "Alpha Trading Corp", "Enterprise", CreditLimit: 50_000m, "USD", 45, true, 1, 5.0m));

        var handler = new AssessOrderRiskCommandHandler(
            orders,
            inventory,
            customers,
            new SingleCallSynthesisChatClient("""{"executiveBrief":"Moeda divergente requer validação cambial.","recommendedActions":["Validar câmbio EUR/USD"]}"""),
            NullLogger<AssessOrderRiskCommandHandler>.Instance);

        var result = await handler.Handle(new AssessOrderRiskCommand(orderId), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Verdict.Should().Be("Caution", "currency mismatch must never silently pass credit risk controls");
        result.Value.DeterministicChecks.Should().Contain(c =>
            c.Stage == "CustomerCreditAndContracts" &&
            c.Status == "Caution" &&
            c.Detail.Contains("Currency mismatch"));
    }

    [Fact]
    public async Task AssessOrderRisk_WhenAllChecksPassAndLlmOffline_DegradesGracefullyToDeterministicReady()
    {
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        var orders = Substitute.For<IOrdersModule>();
        orders.GetOrderReadinessSnapshotForCurrentUserAsync(orderId, Arg.Any<CancellationToken>())
            .Returns(Result.Success(new OrderReadinessSnapshot(
                orderId,
                customerId,
                "Draft",
                "USD",
                TotalAmount: 8_900m,
                MinimumOrderValue: 1_000m,
                [new OrderReadinessLineSnapshot(productId, "SKU-COPPER-002", "Copper Cathode", 890m, 10, 8_900m)])));

        var inventory = Substitute.For<IInventoryModule>();
        inventory.GetStockByProductIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns([new InventoryStockSnapshot(productId, "SKU-COPPER-002", 100, 10, AvailableQuantity: 90)]);

        var customers = Substitute.For<ICustomersModule>();
        customers.GetCustomerRiskProfileAsync(customerId, Arg.Any<CancellationToken>())
            .Returns(new CustomerRiskProfileSnapshot(
                customerId, "Alpha Trading Corp", "Enterprise", 500_000m, "USD", 45, true, 1, 6.5m));

        var offlineChat = new SingleCallSynthesisChatClient(throwError: true);

        var handler = new AssessOrderRiskCommandHandler(
            orders,
            inventory,
            customers,
            offlineChat,
            NullLogger<AssessOrderRiskCommandHandler>.Instance);

        var result = await handler.Handle(new AssessOrderRiskCommand(orderId), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Verdict.Should().Be("Ready");
        result.Value.Telemetry.Provider.Should().Be("DeterministicFallback");
        result.Value.DeterministicChecks.Should().OnlyContain(c => c.Status == "Passed");
    }

    [Fact]
    public async Task McpJsonRpcHost_ShouldHandleInitializeToolsAndResourcesOverPureStdioWithoutLogPollution()
    {
        var catalog = new List<CatalogProductSnapshot>
        {
            new(Guid.NewGuid(), "SKU-COPPER-002", "Copper Grade A", "Non-Ferrous Metals", 890m, "USD", "MT", 1, true, "99.99% Cu")
        };
        var stock = new List<InventoryStockSnapshot>
        {
            new(catalog[0].ProductId, "SKU-COPPER-002", 50, 5, 45)
        };

        using var stderr = new StringWriter();
        var host = new McpJsonRpcHost(
            _ => Task.FromResult<IReadOnlyList<CatalogProductSnapshot>>(catalog),
            (sku, _) => Task.FromResult<IReadOnlyList<InventoryStockSnapshot>>(
                string.IsNullOrWhiteSpace(sku) ? stock : stock.Where(s => s.Sku == sku).ToList()),
            stderr);

        var inputFrames = string.Join('\n',
        [
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_live_inventory","arguments":{"sku":"SKU-COPPER-002"}}}""",
            """{"jsonrpc":"2.0","id":4,"method":"resources/read","params":{"uri":"tradeflow://catalog/products"}}""",
            """{"jsonrpc":"2.0","id":5,"method":"unknown/method"}"""
        ]);

        using var stdin = new StringReader(inputFrames);
        using var stdout = new StringWriter();

        await host.RunAsync(stdin, stdout);

        var outputLines = stdout.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        // Notification had no "id" -> 5 JSON-RPC responses for ids 1..5, zero log lines on stdout!
        outputLines.Should().HaveCount(5);

        var initResp = JsonNode.Parse(outputLines[0])!;
        initResp["result"]!["serverInfo"]!["name"]!.GetValue<string>().Should().Be("tradeflow-mcp-server");

        var toolsResp = JsonNode.Parse(outputLines[1])!;
        toolsResp["result"]!["tools"]!.AsArray().Should().HaveCount(2);

        var callResp = JsonNode.Parse(outputLines[2])!;
        callResp["result"]!["content"]![0]!["text"]!.GetValue<string>().Should().Contain("SKU-COPPER-002");

        var resourceResp = JsonNode.Parse(outputLines[3])!;
        resourceResp["result"]!["contents"]![0]!["text"]!.GetValue<string>().Should().Contain("Copper Grade A");

        var errResp = JsonNode.Parse(outputLines[4])!;
        errResp["error"]!["code"]!.GetValue<int>().Should().Be(-32601);

        // Diagnostics went strictly to stderr
        stderr.ToString().Should().Contain("Listening for MCP JSON-RPC 2.0 frames");
    }

    [Fact]
    public async Task McpJsonRpcHost_WhenBackendThrowsException_ShouldSanitizeJsonRpcErrorAndLogDetailsSolelyToStderr()
    {
        using var stderr = new StringWriter();
        var host = new McpJsonRpcHost(
            _ => throw new InvalidOperationException("Host=10.0.4.99;Password=super-secret-db-pass;Schema=catalog"),
            (_, _) => Task.FromResult<IReadOnlyList<InventoryStockSnapshot>>([]),
            stderr);

        var responseLine = await host.ProcessRequestLineAsync(
            """{"jsonrpc":"2.0","id":99,"method":"tools/call","params":{"name":"list_catalog_products"}}""");

        responseLine.Should().NotBeNull();
        responseLine.Should().NotContain("super-secret-db-pass");
        responseLine.Should().NotContain("10.0.4.99");

        var parsed = JsonNode.Parse(responseLine!)!;
        parsed["error"]!["code"]!.GetValue<int>().Should().Be(-32603);
        parsed["error"]!["message"]!.GetValue<string>().Should().Be("Internal server error while executing MCP request.");

        stderr.ToString().Should().Contain("10.0.4.99");
    }

    private sealed class SingleCallSynthesisChatClient(string json = "{}", bool throwError = false) : IChatClient
    {
        private readonly ChatClientMetadata _meta = new("TestAI", null, "risk-synth-v1");
        public int CallCount { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            if (throwError)
            {
                throw new InvalidOperationException("Simulated LLM outage");
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, json))
            {
                ModelId = "risk-synth-v1",
                Usage = new UsageDetails { InputTokenCount = 150, OutputTokenCount = 45, TotalTokenCount = 195 }
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceKey is null && serviceType == typeof(ChatClientMetadata) ? _meta : null;

        public void Dispose() { }
    }
}
