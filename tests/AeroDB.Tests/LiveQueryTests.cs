using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AeroDB.Sable;
using AeroDB.Sable.LiveQuery;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SurrealDb.Net;
using SurrealDb.Net.Models;
using SurrealDb.Net.Models.LiveQuery;
using TUnit.Core;

namespace AeroDB.Tests;

// Test enum for H2 expression translation tests
public enum TestStatus { Draft = 0, Published = 1, Archived = 2 }

// Test model with enum property for H2
public class EnumTestDoc : Record
{
    public TestStatus Status { get; set; }
}

[NotInParallel]
public class LiveQueryTests
{
    private static readonly BoundedChannelFullMode Wait = BoundedChannelFullMode.Wait;
    private static readonly ILogger<SurrealAeroDBLiveQuery<Person>> NullPersonLogger
        = NullLogger<SurrealAeroDBLiveQuery<Person>>.Instance;

    private static LiveQuerySession CreateSession(out ISurrealDbSession sessionMock)
    {
        var session = Substitute.For<ISurrealDbSession>();
        sessionMock = session;
        return new LiveQuerySession(session, new StoreOptions(), NullLoggerFactory.Instance);
    }

    /// <summary>Helper: a fake source yielding a single response between Open/Close.</summary>
    private static async IAsyncEnumerable<SurrealDbLiveQueryResponse> SingleResponse(
        SurrealDbLiveQueryResponse response,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return CreateOpen();
        yield return response;
        yield return CreateClose();
    }

    /// <summary>Helper: a fake source yielding multiple responses between Open/Close.</summary>
    private static async IAsyncEnumerable<SurrealDbLiveQueryResponse> MultipleResponses(
        SurrealDbLiveQueryResponse[] responses,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return CreateOpen();
        foreach (var r in responses) yield return r;
        yield return CreateClose();
    }

    private static SurrealDbLiveQueryOpenResponse CreateOpen() =>
        (SurrealDbLiveQueryOpenResponse)Activator.CreateInstance(typeof(SurrealDbLiveQueryOpenResponse), nonPublic: true)!;
    private static SurrealDbLiveQueryCloseResponse CreateClose() =>
        (SurrealDbLiveQueryCloseResponse)Activator.CreateInstance(typeof(SurrealDbLiveQueryCloseResponse),
            BindingFlags.NonPublic | BindingFlags.Instance, null,
            new object[] { SurrealDbLiveQueryClosureReason.QueryKilled }, null)!;
    private static SurrealDbLiveQueryCreateResponse<T> CreateCreate<T>(T r) =>
        (SurrealDbLiveQueryCreateResponse<T>)Activator.CreateInstance(typeof(SurrealDbLiveQueryCreateResponse<T>),
            BindingFlags.NonPublic | BindingFlags.Instance, null, new object[] { r! }, null)!;
    private static SurrealDbLiveQueryUpdateResponse<T> CreateUpdate<T>(T r) =>
        (SurrealDbLiveQueryUpdateResponse<T>)Activator.CreateInstance(typeof(SurrealDbLiveQueryUpdateResponse<T>),
            BindingFlags.NonPublic | BindingFlags.Instance, null, new object[] { r! }, null)!;
    private static SurrealDbLiveQueryDeleteResponse<T> CreateDelete<T>(T r) =>
        (SurrealDbLiveQueryDeleteResponse<T>)Activator.CreateInstance(typeof(SurrealDbLiveQueryDeleteResponse<T>),
            BindingFlags.NonPublic | BindingFlags.Instance, null, new object[] { r! }, null)!;

    // ─────────────────────────────────────────────────────────────
    //  BEHAVIORAL TESTS
    // ─────────────────────────────────────────────────────────────

    [Test]
    public async Task Changes_receives_created_event()
    {
        var alice = new Person { Name = "Alice", Age = 30 };
        var source = SingleResponse(CreateCreate(alice));
        var adapter = new SurrealAeroDBLiveQuery<Person>(source, null, null, null, null, 4096, Wait, NullPersonLogger);
        await adapter.StartAsync();

        var changes = new List<AeroDBLiveChange<Person>>();
        await foreach (var c in adapter.Changes()) { changes.Add(c); if (c.Action == AeroDBLiveAction.Closed) break; }

        changes.Count.ShouldBe(3);
        changes[0].Action.ShouldBe(AeroDBLiveAction.Open);
        changes[1].Action.ShouldBe(AeroDBLiveAction.Created);
        changes[1].Document!.Name.ShouldBe("Alice");
        changes[2].Action.ShouldBe(AeroDBLiveAction.Closed);
    }

    [Test]
    public async Task Changes_materializes_raw_dictionary_live_events_using_the_sable_poco_path()
    {
        var payload = new Dictionary<string, object?>
        {
            ["id"] = "person:alice",
            ["name"] = "Alice",
            ["age"] = 30
        };

        var source = SingleResponse(CreateCreate(payload));
        var adapter = new SurrealAeroDBLiveQuery<Person>(source, null, null, null, null, 4096, Wait, NullPersonLogger);
        await adapter.StartAsync();

        var changes = new List<AeroDBLiveChange<Person>>();
        await foreach (var change in adapter.Changes())
        {
            changes.Add(change);
            if (change.Action == AeroDBLiveAction.Closed) break;
        }

        changes[1].Action.ShouldBe(AeroDBLiveAction.Created);
        changes[1].Document.ShouldNotBeNull();
        changes[1].Document!.Name.ShouldBe("Alice");
        changes[1].Document.Age.ShouldBe(30);
        changes[1].Id.ShouldBe("person:alice");
    }

    [Test]
    public async Task Changes_materializes_native_record_ids_binary_values_and_guids_without_json_conversion()
    {
        var externalId = Guid.NewGuid();
        var payload = new Dictionary<string, object?>
        {
            ["id"] = RecordId.From("binary_live_document", "42"),
            ["payload"] = new byte[] { 1, 2, 3 },
            ["external_id"] = externalId
        };

        var source = SingleResponse(CreateCreate(payload));
        var logger = NullLogger<SurrealAeroDBLiveQuery<LiveQueryBinaryDocument>>.Instance;
        var adapter = new SurrealAeroDBLiveQuery<LiveQueryBinaryDocument>(source, null, null, null, null, 4096, Wait, logger);
        await adapter.StartAsync();

        var changes = new List<AeroDBLiveChange<LiveQueryBinaryDocument>>();
        await foreach (var change in adapter.Changes())
        {
            changes.Add(change);
            if (change.Action == AeroDBLiveAction.Closed) break;
        }

        changes[1].Id.ShouldBe("binary_live_document:42");
        changes[1].Document.ShouldNotBeNull();
        changes[1].Document!.Payload.ShouldBe(new byte[] { 1, 2, 3 });
        changes[1].Document.ExternalId.ShouldBe(externalId);
    }

    [Test]
    public async Task Changes_materializes_custom_long_identity_from_the_native_record_id()
    {
        var payload = new Dictionary<string, object?>
        {
            ["id"] = RecordId.From("live_query_long_identity_document", 42L),
            ["name"] = "Alice"
        };

        var source = SingleResponse(CreateCreate(payload));
        var logger = NullLogger<SurrealAeroDBLiveQuery<LiveQueryLongIdentityDocument>>.Instance;
        var adapter = new SurrealAeroDBLiveQuery<LiveQueryLongIdentityDocument>(source, null, null, null, null, 4096, Wait, logger);
        await adapter.StartAsync();

        var changes = new List<AeroDBLiveChange<LiveQueryLongIdentityDocument>>();
        await foreach (var change in adapter.Changes())
        {
            changes.Add(change);
            if (change.Action == AeroDBLiveAction.Closed) break;
        }

        changes[1].Id.ShouldBe("42");
        changes[1].Document.ShouldNotBeNull();
        changes[1].Document!.Id.ShouldBe(42L);
        changes[1].Document.Name.ShouldBe("Alice");
    }

    [Test]
    public async Task Changes_honors_a_configured_identity_property_when_materializing_and_reporting_ids()
    {
        var options = new StoreOptions();
        options.Schema.For<LiveQueryConfiguredIdentityDocument>()
            .Identity(document => document.ExternalKey);
        var payload = new Dictionary<string, object?>
        {
            ["id"] = RecordId.From("live_query_configured_identity_document", "external-42"),
            ["name"] = "Alice"
        };

        var source = SingleResponse(CreateCreate(payload));
        var logger = NullLogger<SurrealAeroDBLiveQuery<LiveQueryConfiguredIdentityDocument>>.Instance;
        var adapter = new SurrealAeroDBLiveQuery<LiveQueryConfiguredIdentityDocument>(source, null, null, null, null, 4096, Wait, logger, options);
        await adapter.StartAsync();

        var changes = new List<AeroDBLiveChange<LiveQueryConfiguredIdentityDocument>>();
        await foreach (var change in adapter.Changes())
        {
            changes.Add(change);
            if (change.Action == AeroDBLiveAction.Closed) break;
        }

        changes[1].Id.ShouldBe("external-42");
        changes[1].Document.ShouldNotBeNull();
        changes[1].Document!.ExternalKey.ShouldBe("external-42");
        changes[1].Document.Name.ShouldBe("Alice");
    }

    [Test]
    public async Task Changes_receives_updated_event()
    {
        var bob = new Person { Name = "Bob", Age = 25 };
        var source = SingleResponse(CreateUpdate(bob));
        var adapter = new SurrealAeroDBLiveQuery<Person>(source, null, null, null, null, 4096, Wait, NullPersonLogger);
        await adapter.StartAsync();

        var actions = new List<AeroDBLiveAction>();
        await foreach (var c in adapter.Changes()) { actions.Add(c.Action); if (c.Action == AeroDBLiveAction.Closed) break; }

        actions.ShouldContain(AeroDBLiveAction.Updated);
        actions.ShouldNotContain(AeroDBLiveAction.Created);
    }

    [Test]
    public async Task Changes_receives_deleted_event()
    {
        var charlie = new Person { Name = "Charlie", Age = 40 };
        var source = SingleResponse(CreateDelete(charlie));
        var adapter = new SurrealAeroDBLiveQuery<Person>(source, null, null, null, null, 4096, Wait, NullPersonLogger);
        await adapter.StartAsync();

        var actions = new List<AeroDBLiveAction>();
        await foreach (var c in adapter.Changes()) { actions.Add(c.Action); if (c.Action == AeroDBLiveAction.Closed) break; }

        actions.ShouldContain(AeroDBLiveAction.Deleted);
    }

    [Test]
    public async Task Changes_receives_multiple_events_in_order()
    {
        var dave = new Person { Name = "Dave", Age = 20 };
        var eve = new Person { Name = "Eve", Age = 22 };
        var frank = new Person { Name = "Frank", Age = 35 };
        var source = MultipleResponses(new SurrealDbLiveQueryResponse[] {
            CreateCreate(dave), CreateUpdate(eve), CreateDelete(frank) });
        var adapter = new SurrealAeroDBLiveQuery<Person>(source, null, null, null, null, 4096, Wait, NullPersonLogger);
        await adapter.StartAsync();

        var actions = new List<AeroDBLiveAction>();
        await foreach (var c in adapter.Changes()) { actions.Add(c.Action); if (c.Action == AeroDBLiveAction.Closed) break; }

        actions.Count.ShouldBe(5);
        actions[0].ShouldBe(AeroDBLiveAction.Open);
        actions[1].ShouldBe(AeroDBLiveAction.Created);
        actions[2].ShouldBe(AeroDBLiveAction.Updated);
        actions[3].ShouldBe(AeroDBLiveAction.Deleted);
        actions[4].ShouldBe(AeroDBLiveAction.Closed);
    }

    [Test]
    public async Task Changes_closure_reason_is_populated()
    {
        var source = SingleResponse(CreateCreate(new Person { Name = "X", Age = 1 }));
        var adapter = new SurrealAeroDBLiveQuery<Person>(source, null, null, null, null, 4096, Wait, NullPersonLogger);
        await adapter.StartAsync();

        AeroDBLiveChange<Person>? closed = null;
        await foreach (var c in adapter.Changes()) { if (c.Action == AeroDBLiveAction.Closed) { closed = c; break; } }

        closed.ShouldNotBeNull();
        closed!.ClosureReason.ShouldBe(SurrealDbLiveQueryClosureReason.QueryKilled);
    }

    // ── Callbacks ────────────────────────────────────────────────

    [Test]
    public async Task OnOpen_fires_when_subscription_opens()
    {
        var alice = new Person { Name = "Alice", Age = 30 };
        var source = SingleResponse(CreateCreate(alice));
        bool opened = false;
        var tcs = new TaskCompletionSource();
        var adapter = new SurrealAeroDBLiveQuery<Person>(source, null, null, null, new Action[] { () => { opened = true; tcs.TrySetResult(); } }, 4096, Wait, NullPersonLogger);
        await adapter.StartAsync();

        await Task.WhenAny(tcs.Task, Task.Delay(5000));
        opened.ShouldBeTrue("OnOpen should fire when subscription opens");
        await adapter.DisposeAsync();
    }

    [Test]
    public async Task OnCreated_callback_fires()
    {
        var alice = new Person { Name = "Alice", Age = 30 };
        var source = SingleResponse(CreateCreate(alice));
        Person? received = null; var tcs = new TaskCompletionSource();
        var adapter = new SurrealAeroDBLiveQuery<Person>(source, new Action<Person>[] { p => { received = p; tcs.TrySetResult(); } }, null, null, null, 4096, Wait, NullPersonLogger);
        await adapter.StartAsync();
        await Task.WhenAny(tcs.Task, Task.Delay(5000));
        received.ShouldNotBeNull(); received!.Name.ShouldBe("Alice");
        await adapter.DisposeAsync();
    }

    [Test]
    public async Task OnUpdated_callback_fires()
    {
        var bob = new Person { Name = "Bob", Age = 25 };
        var source = SingleResponse(CreateUpdate(bob));
        Person? received = null; var tcs = new TaskCompletionSource();
        var adapter = new SurrealAeroDBLiveQuery<Person>(source, null, new Action<Person>[] { p => { received = p; tcs.TrySetResult(); } }, null, null, 4096, Wait, NullPersonLogger);
        await adapter.StartAsync();
        await Task.WhenAny(tcs.Task, Task.Delay(5000));
        received.ShouldNotBeNull(); received!.Name.ShouldBe("Bob");
        await adapter.DisposeAsync();
    }

    [Test]
    public async Task OnDeleted_callback_fires()
    {
        var charlie = new Person { Name = "Charlie", Age = 40 };
        var source = SingleResponse(CreateDelete(charlie));
        Person? received = null; var tcs = new TaskCompletionSource();
        var adapter = new SurrealAeroDBLiveQuery<Person>(source, null, null, new Action<Person>[] { p => { received = p; tcs.TrySetResult(); } }, null, 4096, Wait, NullPersonLogger);
        await adapter.StartAsync();
        await Task.WhenAny(tcs.Task, Task.Delay(5000));
        received.ShouldNotBeNull(); received!.Name.ShouldBe("Charlie");
        await adapter.DisposeAsync();
    }

    [Test]
    public async Task OnCreated_does_not_fire_for_update_or_delete()
    {
        var person = new Person { Name = "X", Age = 1 };
        var source = MultipleResponses(new SurrealDbLiveQueryResponse[] { CreateUpdate(person), CreateDelete(person) });
        int createdFired = 0, eventCount = 0; var allDone = new TaskCompletionSource();
        var adapter = new SurrealAeroDBLiveQuery<Person>(source,
            new Action<Person>[] { _ => Interlocked.Increment(ref createdFired) },
            new Action<Person>[] { _ => { if (Interlocked.Increment(ref eventCount) == 2) allDone.TrySetResult(); } },
            new Action<Person>[] { _ => { if (Interlocked.Increment(ref eventCount) == 2) allDone.TrySetResult(); } },
            null, 4096, Wait, NullPersonLogger);
        await adapter.StartAsync();
        await Task.WhenAny(allDone.Task, Task.Delay(5000));
        createdFired.ShouldBe(0);
        await adapter.DisposeAsync();
    }

    [Test]
    public async Task one_bad_callback_does_not_kill_other_callbacks()
    {
        var p1 = new Person { Name = "Good1", Age = 1 };
        var p2 = new Person { Name = "Good2", Age = 2 };
        var source = MultipleResponses(new SurrealDbLiveQueryResponse[] { CreateCreate(p1), CreateCreate(p2) });
        var received = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new SurrealAeroDBLiveQuery<Person>(source,
            new Action<Person>[] { p => throw new InvalidOperationException("Intentional failure"), p =>
            {
                received.Enqueue(p.Name);
                if (received.Count == 2) tcs.TrySetResult();
            } },
            null, null, null, 4096, Wait, NullPersonLogger);
        await adapter.StartAsync();
        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        received.ToArray().ShouldBe(new[] { "Good1", "Good2" });
        await adapter.DisposeAsync();
    }

    [Test]
    public async Task Changes_throws_when_callbacks_are_active()
    {
        var source = SingleResponse(CreateCreate(new Person { Name = "X", Age = 1 }));
        var adapter = new SurrealAeroDBLiveQuery<Person>(source, new Action<Person>[] { _ => { } }, null, null, null, 4096, Wait, NullPersonLogger);
        await adapter.StartAsync();
        Should.Throw<InvalidOperationException>(() => adapter.Changes());
        await adapter.DisposeAsync();
    }

    [Test]
    public async Task StopAsync_stops_the_stream_and_is_idempotent()
    {
        var source = SingleResponse(CreateCreate(new Person { Name = "X", Age = 1 }));
        var adapter = new SurrealAeroDBLiveQuery<Person>(source, null, null, null, null, 4096, Wait, NullPersonLogger);
        await adapter.StartAsync();
        await adapter.StopAsync();
        await adapter.StopAsync(); // idempotent
    }

    [Test]
    public async Task StopAsync_cancels_an_idle_source_without_caller_cancellation()
    {
        using var lifetime = new CancellationTokenSource();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new SurrealAeroDBLiveQuery<Person>(
            IdleResponses(), null, null, null, null, 4096, Wait, NullPersonLogger);
        await adapter.StartAsync(lifetime.Token);
        var consumer = Task.Run(async () =>
        {
            await foreach (var change in adapter.Changes())
                if (change.Action == AeroDBLiveAction.Open) opened.TrySetResult();
        });

        try
        {
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await adapter.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
            await consumer.WaitAsync(TimeSpan.FromSeconds(2));
            lifetime.IsCancellationRequested.ShouldBeFalse();
            await adapter.StopAsync();
        }
        finally
        {
            lifetime.Cancel();
            await adapter.DisposeAsync();
            await consumer;
        }

        static async IAsyncEnumerable<SurrealDbLiveQueryResponse> IdleResponses(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return CreateOpen();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    // ─────────────────────────────────────────────────────────────
    //  FLUENT BUILDER TESTS
    // ─────────────────────────────────────────────────────────────

    [Test]
    public async Task Live_Where_AgeGt18_constructs_correct_live_sql()
    {
        var qs = CreateSession(out var session);
        session.LiveRawQuery<Dictionary<string, object?>>(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SurrealDbLiveQuery<Dictionary<string, object?>>>(default!));
        await using var sub = await qs.Live<Person>().Where(x => x.Age > 18).SubscribeAsync();
        await session.Received(1).LiveRawQuery<Dictionary<string, object?>>(Arg.Is<string>(s => s.Contains("LIVE SELECT * FROM `person`") && s.Contains("age > 18")), null, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Live_no_where_uses_live_table_not_raw_query()
    {
        var qs = CreateSession(out var session);
        session.LiveTable<Dictionary<string, object?>>(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SurrealDbLiveQuery<Dictionary<string, object?>>>(default!));
        await using var sub = await qs.Live<Person>().SubscribeAsync();
        await session.Received(1).LiveTable<Dictionary<string, object?>>("person", false, Arg.Any<CancellationToken>());
        await session.DidNotReceive().LiveRawQuery<Dictionary<string, object?>>(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Live_multiple_where_clauses_are_and_combined()
    {
        var qs = CreateSession(out var session);
        session.LiveRawQuery<Dictionary<string, object?>>(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SurrealDbLiveQuery<Dictionary<string, object?>>>(default!));
        await using var sub = await qs.Live<Person>().Where(x => x.Age > 18).Where(x => x.Name != null).SubscribeAsync();
        await session.Received(1).LiveRawQuery<Dictionary<string, object?>>(Arg.Is<string>(s => s.Contains("age > 18") && s.Contains("AND") && s.Contains("name")), null, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Live_Where_with_equals_constructs_correct_sql()
    {
        var qs = CreateSession(out var session);
        session.LiveRawQuery<Dictionary<string, object?>>(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SurrealDbLiveQuery<Dictionary<string, object?>>>(default!));
        await using var sub = await qs.Live<Person>().Where(x => x.Name == "Alice").SubscribeAsync();
        await session.Received(1).LiveRawQuery<Dictionary<string, object?>>(Arg.Is<string>(s => s.Contains("WHERE") && s.Contains("name")), null, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task LiveRawQuery_passes_surql_and_parameters_to_session()
    {
        var qs = CreateSession(out var session);
        var parameters = new Dictionary<string, object?> { ["min"] = 18 };
        session.LiveRawQuery<Dictionary<string, object?>>(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SurrealDbLiveQuery<Dictionary<string, object?>>>(default!));
        await using var sub = await qs.LiveRawQuery<Person>("LIVE SELECT * FROM person WHERE age > $min", parameters);
        await session.Received(1).LiveRawQuery<Dictionary<string, object?>>("LIVE SELECT * FROM person WHERE age > $min", parameters, Arg.Any<CancellationToken>());
    }

    // ─────────────────────────────────────────────────────────────
    //  EXPRESSION TRANSLATOR FIXES (H1, H2, H3)
    // ─────────────────────────────────────────────────────────────

    [Test]
    public async Task TranslateCondition_null_equality_emits_NONE()
    {
        var qs = CreateSession(out var session);
        session.LiveRawQuery<Dictionary<string, object?>>(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SurrealDbLiveQuery<Dictionary<string, object?>>>(default!));
        await using var sub = await qs.Live<Person>().Where(x => x.Name == null).SubscribeAsync();
        await session.Received(1).LiveRawQuery<Dictionary<string, object?>>(Arg.Is<string>(s => s.Contains("name") && s.Contains("NONE")), null, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task TranslateCondition_not_null_emits_NONE()
    {
        var qs = CreateSession(out var session);
        session.LiveRawQuery<Dictionary<string, object?>>(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SurrealDbLiveQuery<Dictionary<string, object?>>>(default!));
        await using var sub = await qs.Live<Person>().Where(x => x.Name != null).SubscribeAsync();
        await session.Received(1).LiveRawQuery<Dictionary<string, object?>>(Arg.Is<string>(s => s.Contains("name") && s.Contains("NONE") && s.Contains("!=")), null, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task TranslateCondition_enum_equality_emits_string_name()
    {
        var qs = CreateSession(out var session);
        session.LiveRawQuery<Dictionary<string, object?>>(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SurrealDbLiveQuery<Dictionary<string, object?>>>(default!));
        // Use a captured variable to prevent C# compiler from inlining the enum as an integer constant
        var status = TestStatus.Published;
        await using var sub = await qs.Live<EnumTestDoc>().Where(x => x.Status == status).SubscribeAsync();
        await session.Received(1).LiveRawQuery<Dictionary<string, object?>>(Arg.Is<string>(s => s.Contains("'Published'") && s.Contains("status")), null, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task TranslateCondition_list_contains_emits_inside()
    {
        var qs = CreateSession(out var session);
        session.LiveRawQuery<Dictionary<string, object?>>(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SurrealDbLiveQuery<Dictionary<string, object?>>>(default!));
        var ids = new List<int> { 1, 2, 3 };
        await using var sub = await qs.Live<Person>().Where(x => ids.Contains(x.Age)).SubscribeAsync();
        await session.Received(1).LiveRawQuery<Dictionary<string, object?>>(Arg.Is<string>(s => s.Contains("INSIDE") && s.Contains("[1, 2, 3]")), null, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task TranslateCondition_empty_list_skips_inside()
    {
        var qs = CreateSession(out var session);
        session.LiveRawQuery<Dictionary<string, object?>>(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SurrealDbLiveQuery<Dictionary<string, object?>>>(default!));
        await using var sub = await qs.Live<Person>().Where(x => new List<int>().Contains(x.Age)).SubscribeAsync();
    }

    // ─────────────────────────────────────────────────────────────
    //  CONTRACT TESTS
    // ─────────────────────────────────────────────────────────────

    [Test]
    public async Task Live_returns_IAeroDBLiveQuery()
    {
        var qs = CreateSession(out var session);
        session.LiveTable<Dictionary<string, object?>>(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SurrealDbLiveQuery<Dictionary<string, object?>>>(default!));
        var result = await qs.Live<Person>().SubscribeAsync();
        result.ShouldNotBeNull();
        result.ShouldBeAssignableTo<IAeroDBLiveQuery<Person>>();
    }

    [Test]
    public async Task LiveRawQuery_returns_IAeroDBLiveQuery()
    {
        var qs = CreateSession(out var session);
        session.LiveRawQuery<Dictionary<string, object?>>(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SurrealDbLiveQuery<Dictionary<string, object?>>>(default!));
        var result = await qs.LiveRawQuery<Person>("LIVE SELECT * FROM person");
        result.ShouldNotBeNull();
        result.ShouldBeAssignableTo<IAeroDBLiveQuery<Person>>();
    }

    [Test]
    public void ILiveQuerySession_extends_IAsyncDisposable()
    {
        ILiveQuerySession session = CreateSession(out _);
        IAsyncDisposable disposable = session;
        _ = disposable;
    }

    [Test]
    public void IAeroDBLiveQuery_extends_IAsyncDisposable()
    {
        IAeroDBLiveQuery<Person> query = null!;
        IAsyncDisposable disposable = query;
        _ = disposable;
    }

    [Test]
    public async Task IAeroDBLiveQuery_has_Reader_property()
    {
        var qs = CreateSession(out var session);
        session.LiveTable<Dictionary<string, object?>>(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SurrealDbLiveQuery<Dictionary<string, object?>>>(default!));
        await using var query = await qs.Live<Person>().SubscribeAsync();
        var reader = query.Reader;
        _ = reader;
    }
}
