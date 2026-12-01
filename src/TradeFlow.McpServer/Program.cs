using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TradeFlow.Application;
using TradeFlow.Application.Catalog.Contracts;
using TradeFlow.Application.Common.Security;
using TradeFlow.Application.Inventory.Contracts;
using TradeFlow.Infrastructure;
using TradeFlow.McpServer;

// CRITICAL MCP STDIO RULE (ADR-0023):
// Never write logs to stdout! stdout is reserved 100% for JSON-RPC 2.0 frames.
var configuration = new ConfigurationBuilder()
    .AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:Database"] = "Host=localhost;Port=5432;Database=tradeflow;Username=postgres;Password=postgres",
        ["Outbox:BackgroundWorkerEnabled"] = "false"
    })
    .AddEnvironmentVariables()
    .Build();

var services = new ServiceCollection();
services.AddLogging(logging => logging.ClearProviders());
services.AddScoped<ICurrentUserContext, McpReadOnlyUserContext>();
services.AddApplication();
services.AddInfrastructure(configuration);

await using var provider = services.BuildServiceProvider();

var host = new McpJsonRpcHost(
    async ct =>
    {
        await using var scope = provider.CreateAsyncScope();
        var catalog = scope.ServiceProvider.GetRequiredService<ICatalogModule>();
        return await catalog.ListActiveProductsAsync(ct);
    },
    async (sku, ct) =>
    {
        await using var scope = provider.CreateAsyncScope();
        var inventory = scope.ServiceProvider.GetRequiredService<IInventoryModule>();
        return await inventory.GetStockSnapshotsAsync(sku, ct);
    },
    Console.Error);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

await host.RunAsync(Console.In, Console.Out, cts.Token);

internal sealed class McpReadOnlyUserContext : ICurrentUserContext
{
    public bool IsAuthenticated => false;
    public Guid UserId => Guid.Empty;
    public Guid? CustomerId => null;
    public IReadOnlySet<string> Roles { get; } = new HashSet<string>();
    public bool IsInRole(string role) => false;
}
