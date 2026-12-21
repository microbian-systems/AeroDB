using AeroDB.Sable;
using AeroDB.Tests;
using AeroDB.WolverineFx;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SurrealDb.Embedded.InMemory;
using SurrealDb.Net.Models.Response;

// Diagnostic executable only: current receipt binaries, synthetic embedded data,
// no reflection, production account, network endpoint or provider credential.
await using var store = await TestHarness.CreateStoreAsync(options =>
{
    options.Namespace = "regression_audit";
    options.Database = "regression_audit";
    options.LoggerFactory = LoggerFactory.Create(builder =>
        builder.AddConsole().SetMinimumLevel(LogLevel.Debug));
});
await using var session = await store.OpenSessionAsync(
    new SessionOptions { Tracking = DocumentTracking.None });
var raw = ((InternalSessionBase)session).Session;

foreach (var sql in new[]
{
    "DEFINE TABLE raw_view_order SCHEMALESS;",
    "CREATE raw_view_order CONTENT { product: 'Apple', amount: 10, category: 'food' };",
    "CREATE raw_view_order CONTENT { product: 'Banana', amount: 5, category: 'food' };"
})
{
    var response = await raw.RawQuery(sql);
    PrintResponse(sql, response);
    response.EnsureAllOks();
}

var manager = new SchemaManager();
var view = new StoreOptions().Views.For<RawViewOrder>("food_orders_view")
    .RawView("SELECT product, amount FROM raw_view_order WHERE category = 'food'");
await manager.EnsureViewAsync(raw, view);
PrintResponse("DEFINE TABLE IF NOT EXISTS food_orders_view AS SELECT product, amount FROM raw_view_order WHERE category = 'food';",
    await raw.RawQuery("DEFINE TABLE IF NOT EXISTS food_orders_view AS SELECT product, amount FROM raw_view_order WHERE category = 'food';"));

await using var reader = await store.QuerySessionAsync();
try
{
    var rows = await reader.View<RawViewOrder>("food_orders_view").ToListAsync();
    Console.WriteLine($"VIEW rows={rows.Count}");
}
catch (Exception error)
{
    Console.WriteLine($"VIEW ERROR: {error.GetType().Name}: {error.Message}");
}

try
{
    var rows = await Queryable.Where(reader.Query<RawViewOrder>(), item => item.Amount > 5)
        .AggregateQuery(builder => builder.Count().As("cnt").Sum(item => item.Amount).As("total"))
        .ToListAsync();
    Console.WriteLine($"AGGREGATE rows={rows.Count}");
}
catch (Exception error)
{
    Console.WriteLine($"AGGREGATE ERROR: {error.GetType().Name}: {error.Message}");
}

foreach (var sql in new[]
{
    "SELECT * FROM food_orders_view;",
    "SELECT * FROM food_orders_view WHERE amount > 5;",
    "SELECT count() AS cnt, math::sum(amount) AS total FROM raw_view_order WHERE amount > 5;",
    "SELECT count() AS cnt, math::sum(amount) AS total FROM raw_view_order WHERE amount > 5 GROUP ALL;"
})
{
    PrintResponse(sql, await raw.RawQuery(sql));
}

// Match the legacy host fixture's DatabasePerTenant setup: Sable deliberately
// leaves its root client unbound, while the independently forked schema session
// binds a database. Inspect cleanup on that root without involving Wolverine.
await using var tenantClient = new SurrealDbMemoryClient();
await tenantClient.Connect();
await using var tenantStore = Documents.For(options =>
{
    options.ClientFactory = () => tenantClient;
    options.TenancyStyle = TenancyStyle.DatabasePerTenant;
    options.DefaultTenantId = "default-tenant";
});
await tenantStore.InitializeAsync();
var messages = new AeroDBMessageStore(tenantClient, NullLogger<AeroDBMessageStore>.Instance);
await messages.InitializeSchemaAsync();
PrintResponse("UNBOUND ROOT CLEANUP",
    await tenantClient.RawQuery("DELETE FROM wolverine_nodes; DELETE FROM wolverine_agent_restrictions; DELETE FROM wolverine_node_records;"));

static void PrintResponse(string sql, SurrealDbResponse response)
{
    Console.WriteLine($"RAW [{(response.HasErrors ? "ERROR" : "OK")}] {sql}");
    foreach (var result in response.Errors)
    {
        if (result is SurrealDbErrorResult error)
            Console.WriteLine(error.Details);
        else if (result is SurrealDbProtocolErrorResult protocol)
            Console.WriteLine($"{protocol.Details} {protocol.Information}");
    }
}
