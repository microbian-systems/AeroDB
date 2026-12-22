using AeroDB.Sable;
using NSubstitute;
using Shouldly;
using SurrealDb.Embedded.SurrealKv;
using SurrealDb.Net.Exceptions.Embedded;
using SurrealDb.Net;
using SurrealDb.Net.Models.Auth;
using TUnit.Core;

namespace AeroDB.Tests;

[NotInParallel]
public sealed class DocumentStoreInitializationTests
{
    [Test]
    public async Task Authenticated_child_session_signs_in_before_selecting_database()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var child = Substitute.For<ISurrealDbSession>();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.SignIn(Arg.Any<RootAuth>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        child.Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        await using var store = new DocumentStore(new StoreOptions
        {
            Username = "root-user",
            Password = "root-password"
        });

        await using var session = await store.CreateAuthenticatedSessionAsync(client, "app", "cms");

        await child.Received(1).SignIn(
            Arg.Is<RootAuth>(auth => auth.Username == "root-user" && auth.Password == "root-password"),
            Arg.Any<CancellationToken>());
        await child.Received(1).Use("app", "cms", Arg.Any<CancellationToken>());
        Received.InOrder(() =>
        {
            child.SignIn(Arg.Any<RootAuth>(), Arg.Any<CancellationToken>());
            child.Use("app", "cms", Arg.Any<CancellationToken>());
        });
    }

    [Test]
    public async Task Authenticated_child_sessions_keep_their_requested_database_scope()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var firstChild = Substitute.For<ISurrealDbSession>();
        var secondChild = Substitute.For<ISurrealDbSession>();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(
            Task.FromResult(firstChild),
            Task.FromResult(secondChild));
        firstChild.SignIn(Arg.Any<RootAuth>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        secondChild.SignIn(Arg.Any<RootAuth>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        firstChild.Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        secondChild.Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        await using var store = new DocumentStore(new StoreOptions
        {
            Username = "root-user",
            Password = "root-password"
        });
        await using var firstSession = await store.CreateAuthenticatedSessionAsync(client, "tenant-ns", "tenant-a");
        await using var secondSession = await store.CreateAuthenticatedSessionAsync(client, "tenant-ns", "tenant-b");

        firstSession.ShouldBeSameAs(firstChild);
        secondSession.ShouldBeSameAs(secondChild);
        await firstChild.Received(1).Use("tenant-ns", "tenant-a", Arg.Any<CancellationToken>());
        await firstChild.DidNotReceive().Use("tenant-ns", "tenant-b", Arg.Any<CancellationToken>());
        await secondChild.Received(1).Use("tenant-ns", "tenant-b", Arg.Any<CancellationToken>());
        await secondChild.DidNotReceive().Use("tenant-ns", "tenant-a", Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Authenticated_parent_session_is_forked_before_selecting_database()
    {
        var substitute = Substitute.For(
            new[] { typeof(ISurrealDbClient), typeof(ISurrealDbSession) },
            Array.Empty<object>());
        var parent = (ISurrealDbSession)substitute;
        var client = (ISurrealDbClient)substitute;
        var child = Substitute.For<ISurrealDbSession>();
        parent.ForkSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        await using var store = new DocumentStore(new StoreOptions());

        await using var session = await store.CreateAuthenticatedSessionAsync(client, "app", "cms");

        await parent.Received(1).ForkSession(Arg.Any<CancellationToken>());
        await child.Received(1).Use("app", "cms", Arg.Any<CancellationToken>());
        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Failed_child_authentication_disposes_the_isolated_session()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var child = Substitute.For<ISurrealDbSession>();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.SignIn(Arg.Any<RootAuth>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("sign-in failed")));
        child.DisposeAsync().Returns(ValueTask.CompletedTask);

        await using var store = new DocumentStore(new StoreOptions
        {
            Username = "root-user",
            Password = "root-password"
        });

        await Should.ThrowAsync<InvalidOperationException>(
            () => store.CreateAuthenticatedSessionAsync(client, "app", "cms"));

        await child.Received(1).DisposeAsync();
        await child.DidNotReceive().Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Failed_child_database_selection_disposes_the_isolated_session()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var child = Substitute.For<ISurrealDbSession>();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("use failed")));
        child.DisposeAsync().Returns(ValueTask.CompletedTask);

        await using var store = new DocumentStore(new StoreOptions());

        await Should.ThrowAsync<InvalidOperationException>(
            () => store.CreateAuthenticatedSessionAsync(client, "app", "cms"));

        await child.Received(1).DisposeAsync();
    }

    [Test]
    public async Task Explicit_token_authenticates_a_new_child_before_selecting_database()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var child = Substitute.For<ISurrealDbSession>();
        using var cancellation = new CancellationTokenSource();
        var ct = cancellation.Token;
        client.CreateSession(ct).Returns(Task.FromResult(child));
        await using var store = new DocumentStore(new StoreOptions { Token = "configured-token" });

        await using var result = await store.CreateAuthenticatedSessionAsync(client, "app", "cms", ct);

        result.ShouldBeSameAs(child);
        Received.InOrder(() =>
        {
            child.Authenticate(Arg.Is<Tokens>(t => t.Access == "configured-token" && t.Refresh == null), ct);
            child.Use("app", "cms", ct);
        });
        await child.DidNotReceive().SignIn(Arg.Any<RootAuth>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Rejected_token_cannot_inherit_a_parent_session_or_expose_the_credential()
    {
        var client = Substitute.For<ISurrealDbClient, ISurrealDbSession>();
        var child = Substitute.For<ISurrealDbSession>();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.Authenticate(Arg.Any<Tokens>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("configured-token")));
        await using var store = new DocumentStore(new StoreOptions { Token = "configured-token" });

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            () => store.CreateAuthenticatedSessionAsync(client, "app", "cms"));

        exception.ToString().ShouldNotContain("configured-token");
        await ((ISurrealDbSession)client).DidNotReceive().ForkSession(Arg.Any<CancellationToken>());
        await child.DidNotReceive().Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await child.Received(1).DisposeAsync();
    }

    [Test]
    public async Task Token_and_root_credentials_are_rejected_before_connecting()
    {
        var client = Substitute.For<ISurrealDbClient>();
        await using var store = new DocumentStore(new StoreOptions
        {
            ClientFactory = () => client, Token = "configured-token", Username = "root", Password = "password"
        });
        await Should.ThrowAsync<InvalidOperationException>(() => store.InitializeAsync());
        await client.DidNotReceive().Connect(Arg.Any<CancellationToken>());
        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Cancelling_bearer_authentication_disposes_the_child_and_preserves_cancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var ct = cancellation.Token;
        var client = Substitute.For<ISurrealDbClient>();
        var child = Substitute.For<ISurrealDbSession>();
        client.CreateSession(ct).Returns(Task.FromResult(child));
        child.Authenticate(Arg.Any<Tokens>(), ct).Returns(_ =>
        {
            cancellation.Cancel();
            return Task.FromException(new OperationCanceledException("configured-token", ct));
        });
        await using var store = new DocumentStore(new StoreOptions { Token = "configured-token" });

        var failure = await Should.ThrowAsync<OperationCanceledException>(
            () => store.CreateAuthenticatedSessionAsync(client, "app", "cms", ct));

        failure.CancellationToken.ShouldBe(ct);
        failure.ToString().ShouldNotContain("configured-token");
        await child.Received(1).DisposeAsync();
        await child.DidNotReceive().Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments("token")]
    [Arguments("endpoint")]
    [Arguments("factory")]
    public async Task A_bearer_store_rejects_credential_or_target_changes(string setting)
    {
        var client = Substitute.For<ISurrealDbClient>();
        await using var store = new DocumentStore(new StoreOptions { Token = "configured-token" });
        switch (setting)
        {
            case "token": store.Options.Token = null; break;
            case "endpoint": store.Options.Endpoint = "wss://other.invalid"; break;
            case "factory": store.Options.ClientFactory = () => client; break;
        }
        await Should.ThrowAsync<InvalidOperationException>(
            () => store.CreateAuthenticatedSessionAsync(client, "app", "cms"));
        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Tenant_bearer_failure_is_redacted_disposed_and_retryable()
    {
        var rejected = Substitute.For<ISurrealDbClient>();
        var accepted = Substitute.For<ISurrealDbClient>();
        rejected.Authenticate(Arg.Any<Tokens>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("configured-token")));
        var created = 0;
        var options = new StoreOptions
        {
            Namespace = "tenant", Token = "configured-token", TenancyStyle = TenancyStyle.DatabasePerTenant,
            ClientFactory = () => ++created == 1 ? rejected : accepted
        };
        await using var selector = new DatabasePerTenantSelector(options);
        var failure = await Should.ThrowAsync<InvalidOperationException>(
            () => selector.GetOrCreateClientAsync("a"));
        failure.ToString().ShouldNotContain("configured-token");
        await rejected.Received(1).DisposeAsync();
        await rejected.DidNotReceive().Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        (await selector.GetOrCreateClientAsync("a")).ShouldBeSameAs(accepted);
        Received.InOrder(() =>
        {
            accepted.Authenticate(Arg.Is<Tokens>(t => t.Access == "configured-token"), Arg.Any<CancellationToken>());
            accepted.Use("tenant", "tenant_a", Arg.Any<CancellationToken>());
        });
        options.Token = null;
        await Should.ThrowAsync<InvalidOperationException>(() => selector.GetOrCreateClientAsync("b"));
        created.ShouldBe(2);
    }

    [Test]
    public async Task Advanced_public_session_factory_uses_the_configured_document_store_delegate()
    {
        await using var store = await TestHarness.CreateStoreAsync();
        var delegatedSession = Substitute.For<ISurrealDbSession>();
        delegatedSession.DisposeAsync().Returns(ValueTask.CompletedTask);
        var delegateCalls = 0;
        store.Options.Advanced.CreateSessionAsync = _ =>
        {
            delegateCalls++;
            return Task.FromResult(delegatedSession);
        };

        await using var session = await store.Advanced.CreateSessionAsync();

        session.ShouldBeSameAs(delegatedSession);
        delegateCalls.ShouldBe(1);
    }

    [Test]
    public Task Live_query_uses_configured_database_for_conjoined_tenancy()
    {
        var options = new StoreOptions
        {
            TenancyStyle = TenancyStyle.Conjoined,
            Namespace = "app",
            Database = "configured-db",
            DefaultTenantId = "tenant-a"
        };

        DocumentStore.GetLiveQueryDatabaseName(options, options.DefaultTenantId)
            .ShouldBe("configured-db");

        return Task.CompletedTask;
    }

    [Test]
    public Task Live_query_uses_tenant_database_for_database_per_tenant_tenancy()
    {
        var options = new StoreOptions
        {
            TenancyStyle = TenancyStyle.DatabasePerTenant,
            Namespace = "app",
            Database = "configured-db"
        };

        DocumentStore.GetLiveQueryDatabaseName(options, "tenant-a")
            .ShouldBe("app_tenant-a");

        return Task.CompletedTask;
    }

    [Test]
    public async Task Concurrent_initialize_call_waits_for_active_initialization()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var store = Documents.For(options =>
        {
            options.ClientFactory = () => new SurrealDb.Embedded.InMemory.SurrealDbMemoryClient();
            options.AsyncConfigurators.Add(new BlockingConfigurator(entered, release));
        });

        var firstInitialization = store.InitializeAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var concurrentInitialization = store.InitializeAsync();

        try
        {
            concurrentInitialization.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            release.TrySetResult();
        }

        await Task.WhenAll(firstInitialization, concurrentInitialization);
    }

    [Test]
    public async Task Failed_initialization_releases_embedded_database_within_bounded_retry()
    {
        var dataPath = Path.Combine(
            Path.GetTempPath(),
            $"aerodb_failed_initialization_{Guid.NewGuid():N}");
        var store = Documents.For(options =>
        {
            options.ClientFactory = () => new SurrealDbKvClient(dataPath);
            options.Schema.For<FailureDocument>()
                .FullTextIndex(x => x.Name, "missing_failure_analyzer");
        });

        try
        {
            await Should.ThrowAsync<InvalidOperationException>(() => store.InitializeAsync());
            Should.Throw<InvalidOperationException>(() => _ = store.Client);

            await using var nextClient = new SurrealDbKvClient(dataPath);
            Func<Task> connectAgain = () => ConnectAfterNativeCleanupAsync(nextClient);

            await connectAgain.ShouldNotThrowAsync();
        }
        finally
        {
            await store.DisposeAsync();
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, recursive: true);
        }
    }

    private static async Task ConnectAfterNativeCleanupAsync(SurrealDbKvClient client)
    {
        // The pinned embedded SDK removes its native engine on a background Rust
        // task. DisposeAsync completes before that task releases SurrealKV's lock.
        // Retry only this transient lock condition, with at most 1.575s of backoff.
        var delay = TimeSpan.FromMilliseconds(25);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await client.Connect();
                return;
            }
            catch (SurrealDbEmbeddedException exception)
                when (attempt < 7
                    && (exception.Message.Contains("locked a portion of the file", StringComparison.OrdinalIgnoreCase)
                        || exception.Message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
                        || exception.Message.Contains("already locked by another process", StringComparison.OrdinalIgnoreCase)))
            {
                await Task.Delay(delay);
                delay += delay;
            }
        }
    }

    private sealed class BlockingConfigurator(
        TaskCompletionSource entered,
        TaskCompletionSource release) : IAsyncConfigureAeroDB
    {
        public async Task ConfigureAsync(StoreOptions options, CancellationToken ct = default)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        }
    }

    private sealed class FailureDocument
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }
}
