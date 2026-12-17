using Shouldly;
using SurrealDb.Embedded.InMemory;
using SurrealDb.Net.Models.Response;

namespace AeroDB.Tests;

public class OfficialEmbeddedDriverTests
{
    [Test]
    public async Task Forked_session_can_commit_a_transaction_and_read_through_the_parent_session()
    {
        await using var client = new SurrealDbMemoryClient();
        await using var session = await client.CreateSession();
        await session.Use("driver_regression", "embedded");
        await using var fork = await session.ForkSession();
        await fork.Use("driver_regression", "embedded");
        await using var transaction = await fork.BeginTransaction();

        var result = await transaction.RawQuery("CREATE uuid_probe:committed;");
        result.HasErrors.ShouldBeFalse((result.FirstError as SurrealDbErrorResult)?.Details);
        await transaction.Commit();

        (await session.Select<object>("uuid_probe")).ShouldHaveSingleItem();
    }

    [Test]
    public async Task Completed_embedded_query_export_and_import_release_caller_cancellation_registrations()
    {
        await using var client = new SurrealDbMemoryClient();
        await client.Use("driver_regression", "embedded");
        using var query = new CancellationTokenSource();
        using var export = new CancellationTokenSource();
        using var import = new CancellationTokenSource();

        (await client.RawQuery("CREATE cancellation_probe:retained;", cancellationToken: query.Token)).EnsureAllOks();
        var snapshot = await client.Export(cancellationToken: export.Token);
        await client.Delete("cancellation_probe");
        await client.Import(snapshot, cancellationToken: import.Token);

        query.Cancel();
        export.Cancel();
        import.Cancel();
        (await client.Select<object>("cancellation_probe")).ShouldHaveSingleItem();
    }
}
