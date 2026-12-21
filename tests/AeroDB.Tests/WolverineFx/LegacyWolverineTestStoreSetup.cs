using AeroDB.Sable;
using SurrealDb.Embedded.InMemory;
using SurrealDb.Net;

namespace AeroDB.Tests;

// Legacy single-store host fixture only. Production tenant routing is unchanged.
internal static class LegacyWolverineTestStoreSetup
{
    internal static async Task<(SurrealDbMemoryClient Client, IDocumentStore Store)> CreateAsync(
        Action<StoreOptions>? configureStore = null)
    {
        var client = new SurrealDbMemoryClient();
        var store = Documents.For(options =>
        {
            // Share the engine, not a mutable namespace/database selection.
            // The root handle belongs to messaging; every document/tenant client
            // gets an independent session, as in the common TestHarness.
            options.ClientFactory = () => (ISurrealDbClient)client.CreateSession().GetAwaiter().GetResult();
            configureStore?.Invoke(options);
        });
        try
        {
            await client.Connect();
            await store.InitializeAsync();
            await client.Use(store.Options.Namespace ?? "test", store.Options.Database ?? "test");
            return (client, store);
        }
        catch
        {
            await store.DisposeAsync();
            await client.DisposeAsync();
            throw;
        }
    }
}
