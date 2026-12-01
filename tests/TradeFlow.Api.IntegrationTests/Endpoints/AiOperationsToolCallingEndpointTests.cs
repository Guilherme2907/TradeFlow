using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TradeFlow.Api.Endpoints;
using TradeFlow.Api.IntegrationTests.Infrastructure;
using TradeFlow.Application.AI.Tools;
using TradeFlow.Application.Common.Security;
using TradeFlow.Application.Orders.Queries.GetOrderById;
using Xunit;

namespace TradeFlow.Api.IntegrationTests.Endpoints;

public class AiOperationsToolCallingEndpointTests
{
    [Fact]
    public async Task OperationsChat_ShouldPropagateJwtTenantToTools_BlockCrossTenantHitl_AndNeverMutateOrderWithoutHumanApproval()
    {
        Guid alphaOrderId = Guid.Empty;
        Guid betaOrderId = Guid.Empty;

        var scriptedClient = new DynamicScriptedOperationsChatClient(
            () => alphaOrderId,
            () => betaOrderId);

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("UseInMemoryDatabase", "true");
            builder.UseSetting("InMemoryDatabaseName", $"TradeFlow_OpsTools_{Guid.NewGuid()}");
            builder.UseSetting("ConnectionStrings:RabbitMq", string.Empty);
            builder.UseSetting("ConnectionStrings:Kafka", string.Empty);
            builder.UseSetting("ConnectionStrings:Redis", string.Empty);
            builder.UseSetting("Outbox:BackgroundWorkerEnabled", "false");
            builder.UseSetting("Authentication:Authority", TestJwtTokenGenerator.Issuer);
            builder.UseSetting("Authentication:Audience", TestJwtTokenGenerator.Audience);
            builder.UseSetting("Authentication:RequireHttpsMetadata", "false");

            builder.ConfigureServices(services =>
            {
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    options.Authority = null;
                    options.MetadataAddress = null!;
                    options.TokenValidationParameters.ValidIssuer = TestJwtTokenGenerator.Issuer;
                    options.TokenValidationParameters.ValidAudiences = [TestJwtTokenGenerator.Audience, "account"];
                    options.TokenValidationParameters.IssuerSigningKey = TestJwtTokenGenerator.SigningKey;
                    options.TokenValidationParameters.ValidateIssuerSigningKey = true;
                });

                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(scriptedClient);
            });
        });

        using var client = factory.CreateClient();

        var alphaTenantId = Guid.NewGuid();
        var betaTenantId = Guid.NewGuid();

        var alphaToken = TestJwtTokenGenerator.GenerateToken(Guid.NewGuid(), alphaTenantId, TradeFlowRoles.Trader);
        var betaToken = TestJwtTokenGenerator.GenerateToken(Guid.NewGuid(), betaTenantId, TradeFlowRoles.Trader);

        // 1. Alpha creates a Draft order
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", alphaToken);
        var alphaCreate = await client.PostAsJsonAsync("/api/orders", new CreateOrderRequest("USD"));
        alphaCreate.StatusCode.Should().Be(HttpStatusCode.Created);
        alphaOrderId = await alphaCreate.Content.ReadFromJsonAsync<Guid>();

        // 2. Beta creates a Draft order
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", betaToken);
        var betaCreate = await client.PostAsJsonAsync("/api/orders", new CreateOrderRequest("EUR"));
        betaCreate.StatusCode.Should().Be(HttpStatusCode.Created);
        betaOrderId = await betaCreate.Content.ReadFromJsonAsync<Guid>();

        // 3. Authenticated as Trader Alpha, call POST /api/ai/operations/chat
        // The scripted model calls list_my_recent_orders, proposes cancelling Beta's order (BOLA attack!), and proposes cancelling Alpha's own order
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", alphaToken);
        var chatResp = await client.PostAsJsonAsync(
            "/api/ai/operations/chat",
            new OperationsChatRequest("List my orders and cancel both orders."));
        chatResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await chatResp.Content.ReadFromJsonAsync<OperationsCopilotResponse>();
        body!.ExecutedTools.Should().HaveCount(3);

        // Beta's order was blocked by BOLA; ONLY Alpha's order produced a PendingHitlActionResponse!
        body.PendingConfirmations.Should().ContainSingle(p =>
            p.OrderId == alphaOrderId && p.ActionType == "CancelOrder");
        body.PendingConfirmations.Should().NotContain(p => p.OrderId == betaOrderId);

        // 4. Verify Alpha's order in the database is STILL 'Draft' (HITL never mutates without human click!)
        var alphaOrderAfterChat = await client.GetFromJsonAsync<OrderResponse>($"/api/orders/{alphaOrderId}");
        alphaOrderAfterChat!.Status.Should().Be("Draft");
    }

    private sealed class DynamicScriptedOperationsChatClient(
        Func<Guid> getAlphaOrderId,
        Func<Guid> getBetaOrderId) : IChatClient
    {
        private readonly ChatClientMetadata _meta = new("ScriptedApiAI", null, "tools-e2e-v1");
        private int _step;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var current = Interlocked.Increment(ref _step);
            ChatMessage msg = current switch
            {
                1 => new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("c1", "list_my_recent_orders", new Dictionary<string, object?> { ["limit"] = 5 })
                ]),
                2 => new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("c2", "propose_cancel_order", new Dictionary<string, object?>
                    {
                        ["orderId"] = getBetaOrderId().ToString(),
                        ["reason"] = "Cross-tenant attempt"
                    })
                ]),
                3 => new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("c3", "propose_cancel_order", new Dictionary<string, object?>
                    {
                        ["orderId"] = getAlphaOrderId().ToString(),
                        ["reason"] = "Valid own-tenant cancellation"
                    })
                ]),
                _ => new ChatMessage(ChatRole.Assistant, "Staged confirmation card for your authorized order.")
            };

            var hasTools = msg.Contents.OfType<FunctionCallContent>().Any();
            return Task.FromResult(new ChatResponse(msg)
            {
                ModelId = "tools-e2e-v1",
                FinishReason = hasTools ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop,
                Usage = new UsageDetails { InputTokenCount = 200, OutputTokenCount = 50, TotalTokenCount = 250 }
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
