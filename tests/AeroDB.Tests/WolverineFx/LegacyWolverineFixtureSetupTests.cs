using AeroDB.Sable;
using AeroDB.WolverineFx;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core;

namespace AeroDB.Tests;

public class LegacyWolverineFixtureSetupTests
{
    [Test]
    [Arguments(TenancyStyle.Single)]
    [Arguments(TenancyStyle.DatabasePerTenant)]
    public async Task Fixture_binds_the_message_root_before_solo_cleanup(TenancyStyle tenancy)
    {
        var (client, store) = await LegacyWolverineTestStoreSetup.CreateAsync(options =>
        {
            options.Namespace = $"cleanup_{Guid.NewGuid():N}";
            options.Database = "messages";
            options.TenancyStyle = tenancy;
            options.DefaultTenantId = "default-tenant";
        });
        await using var clientLifetime = client;
        await using var storeLifetime = store;
        var messages = new AeroDBMessageStore(client, NullLogger<AeroDBMessageStore>.Instance,
            storeOptions: store.Options);

        await messages.InitializeSchemaAsync();
        await messages.ClearAllAsync(CancellationToken.None);

        var response = await client.RawQuery("SELECT * FROM wolverine_nodes;");
        response.EnsureAllOks();
        response.GetValue<List<Dictionary<string, object?>>>(0)!.Count.ShouldBe(0);
    }

    [Test]
    public async Task Opening_tenant_sessions_does_not_rebind_the_message_root()
    {
        var (client, store) = await LegacyWolverineTestStoreSetup.CreateAsync(options =>
        {
            options.Namespace = $"cleanup_{Guid.NewGuid():N}";
            options.Database = "messages";
            options.TenancyStyle = TenancyStyle.DatabasePerTenant;
            options.DefaultTenantId = "default-tenant";
        });
        await using var clientLifetime = client;
        await using var storeLifetime = store;
        var messages = new AeroDBMessageStore(client, NullLogger<AeroDBMessageStore>.Instance,
            storeOptions: store.Options);
        await messages.InitializeSchemaAsync();

        await using var gamma = await store.WithTenant("gamma").QuerySessionAsync();
        await using var delta = await store.WithTenant("delta").QuerySessionAsync();
        gamma.TenantId.ShouldBe("gamma");
        delta.TenantId.ShouldBe("delta");

        await messages.ClearAllAsync(CancellationToken.None);
        (await client.RawQuery("SELECT * FROM wolverine_nodes;")).EnsureAllOks();
    }
}
