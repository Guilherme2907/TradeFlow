using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using TradeFlow.Api.Endpoints;
using TradeFlow.Api.IntegrationTests.Infrastructure;
using TradeFlow.Application.AI.Workflows;
using TradeFlow.Application.Common.Security;
using Xunit;

namespace TradeFlow.Api.IntegrationTests.Endpoints;

public class AiRiskWorkflowEndpointTests
{
    [Fact]
    public async Task AssessOrderRisk_ShouldEnforceTenantIsolationAndDetectReadyVsBlockedOrders()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("UseInMemoryDatabase", "true");
            builder.UseSetting("InMemoryDatabaseName", $"TradeFlow_RiskTest_{Guid.NewGuid()}");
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
            });
        });

        using var client = factory.CreateClient();

        var alphaTenantId = Guid.NewGuid();
        var betaTenantId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        var adminToken = TestJwtTokenGenerator.GenerateToken(Guid.NewGuid(), Guid.NewGuid(), TradeFlowRoles.Admin);
        var alphaToken = TestJwtTokenGenerator.GenerateToken(Guid.NewGuid(), alphaTenantId, TradeFlowRoles.Trader);
        var betaToken = TestJwtTokenGenerator.GenerateToken(Guid.NewGuid(), betaTenantId, TradeFlowRoles.Trader);

        // 1. Seed inventory (10 units) & Alpha corporate account ($50,000 credit limit + active contract)
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        await client.PostAsJsonAsync("/api/inventory", new CreateInventoryItemRequest(productId, "SKU-COPPER-002", 10));
        await client.PostAsJsonAsync("/api/customers", new CreateCustomerAccountRequest(
            "Alpha Trading Corp", "US-ALPHA-RISK", "Enterprise", 50_000m, "USD", 45, alphaTenantId));
        await client.PostAsJsonAsync($"/api/customers/{alphaTenantId}/contracts", new AddCustomerContractRequest(
            "MSA-ALPHA-RISK", "Alpha MSA", "Standard terms", 5m, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1)));

        // 2. Alpha creates order within stock & credit -> Ready
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", alphaToken);
        var createOkOrder = await client.PostAsJsonAsync("/api/orders", new CreateOrderRequest("USD"));
        var okOrderId = await createOkOrder.Content.ReadFromJsonAsync<Guid>();
        await client.PostAsJsonAsync($"/api/orders/{okOrderId}/lines", new AddOrderLineRequest(
            productId, "SKU-COPPER-002", "Copper Grade A", 1000m, 5));

        var readyResp = await client.PostAsJsonAsync($"/api/ai/orders/{okOrderId}/assess-risk", new { });
        readyResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var readyBody = await readyResp.Content.ReadFromJsonAsync<OrderRiskAssessmentResponse>();
        readyBody!.Verdict.Should().Be("Ready");

        // 3. Beta attempts to assess Alpha's order -> 403 Forbidden (BOLA)
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", betaToken);
        var forbiddenResp = await client.PostAsJsonAsync($"/api/ai/orders/{okOrderId}/assess-risk", new { });
        forbiddenResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 4. Alpha creates order exceeding stock (20 > 10) & credit ($100k > $50k) -> Blocked
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", alphaToken);
        var createBadOrder = await client.PostAsJsonAsync("/api/orders", new CreateOrderRequest("USD"));
        var badOrderId = await createBadOrder.Content.ReadFromJsonAsync<Guid>();
        await client.PostAsJsonAsync($"/api/orders/{badOrderId}/lines", new AddOrderLineRequest(
            productId, "SKU-COPPER-002", "Copper Grade A", 5000m, 20));

        var blockedResp = await client.PostAsJsonAsync($"/api/ai/orders/{badOrderId}/assess-risk", new { });
        blockedResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var blockedBody = await blockedResp.Content.ReadFromJsonAsync<OrderRiskAssessmentResponse>();
        blockedBody!.Verdict.Should().Be("Blocked");
    }
}
