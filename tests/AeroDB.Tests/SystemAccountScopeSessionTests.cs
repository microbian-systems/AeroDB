using AeroDB.Sable;
using NSubstitute;
using Shouldly;
using SurrealDb.Net;
using SurrealDb.Net.Models.Auth;
using TUnit.Core;

namespace AeroDB.Tests;

/// <summary>
/// Regression coverage for explicitly scoped SurrealDB system accounts.
/// Scoped credentials must create fresh, scoped child sessions rather than
/// inherit a possibly wider parent session.
/// </summary>
[NotInParallel]
public sealed class SystemAccountScopeSessionTests
{
    [Test]
    public void Scoped_system_authentication_defaults_to_root_for_existing_store_options()
    {
        var options = new StoreOptions();

        options.SystemAuthenticationScope.ShouldBe(SystemAuthenticationScope.Root);
    }

    [Test]
    public async Task Database_scoped_credentials_sign_in_a_fresh_child_before_selecting_the_fixed_database()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var child = Substitute.For<ISurrealDbSession>();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.SignIn(Arg.Any<DatabaseAuth>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Tokens>(null!));
        child.Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await using var store = new DocumentStore(ScopedOptions(SystemAuthenticationScope.Database));
        await using var session = await store.CreateAuthenticatedSessionAsync(client, "aero", "vault");

        session.ShouldBeSameAs(child);
        await child.Received(1).SignIn(
            Arg.Is<DatabaseAuth>(auth =>
                auth.Username == "vault-provisioner"
                && auth.Password == "synthetic-only-password"
                && auth.Namespace == "aero"
                && auth.Database == "vault"),
            Arg.Any<CancellationToken>());
        await child.DidNotReceive().SignIn(Arg.Any<RootAuth>(), Arg.Any<CancellationToken>());
        await child.DidNotReceive().SignIn(Arg.Any<NamespaceAuth>(), Arg.Any<CancellationToken>());
        Received.InOrder(() =>
        {
            child.SignIn(Arg.Any<DatabaseAuth>(), Arg.Any<CancellationToken>());
            child.Use("aero", "vault", Arg.Any<CancellationToken>());
        });
    }

    [Test]
    public async Task Namespace_scoped_credentials_sign_in_a_fresh_child_before_selecting_the_fixed_target()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var child = Substitute.For<ISurrealDbSession>();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.SignIn(Arg.Any<NamespaceAuth>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Tokens>(null!));
        child.Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await using var store = new DocumentStore(ScopedOptions(SystemAuthenticationScope.Namespace));
        await using var session = await store.CreateAuthenticatedSessionAsync(client, "aero", "vault");

        session.ShouldBeSameAs(child);
        await child.Received(1).SignIn(
            Arg.Is<NamespaceAuth>(auth =>
                auth.Username == "vault-provisioner"
                && auth.Password == "synthetic-only-password"
                && auth.Namespace == "aero"),
            Arg.Any<CancellationToken>());
        await child.DidNotReceive().SignIn(Arg.Any<RootAuth>(), Arg.Any<CancellationToken>());
        await child.DidNotReceive().SignIn(Arg.Any<DatabaseAuth>(), Arg.Any<CancellationToken>());
        Received.InOrder(() =>
        {
            child.SignIn(Arg.Any<NamespaceAuth>(), Arg.Any<CancellationToken>());
            child.Use("aero", "vault", Arg.Any<CancellationToken>());
        });
    }

    [Test]
    public async Task Scoped_system_credentials_never_fork_or_inherit_an_authenticated_parent()
    {
        var substitute = Substitute.For(
            new[] { typeof(ISurrealDbClient), typeof(ISurrealDbSession) },
            Array.Empty<object>());
        var client = (ISurrealDbClient)substitute;
        var parent = (ISurrealDbSession)substitute;
        var child = Substitute.For<ISurrealDbSession>();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.SignIn(Arg.Any<DatabaseAuth>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Tokens>(null!));
        child.Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await using var store = new DocumentStore(ScopedOptions(SystemAuthenticationScope.Database));
        await using var session = await store.CreateAuthenticatedSessionAsync(client, "aero", "vault");

        session.ShouldBeSameAs(child);
        await client.Received(1).CreateSession(Arg.Any<CancellationToken>());
        await parent.DidNotReceive().ForkSession(Arg.Any<CancellationToken>());
        await child.Received(1).SignIn(Arg.Any<DatabaseAuth>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Scoped_system_authentication_rejects_target_changes_before_creating_a_child()
    {
        var client = Substitute.For<ISurrealDbClient>();
        await using var store = new DocumentStore(ScopedOptions(SystemAuthenticationScope.Database));

        await Should.ThrowAsync<InvalidOperationException>(
            () => store.CreateAuthenticatedSessionAsync(client, "other", "vault"));
        await Should.ThrowAsync<InvalidOperationException>(
            () => store.CreateAuthenticatedSessionAsync(client, "aero", "other"));

        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Namespace_scoped_credentials_allow_another_database_in_the_same_fixed_namespace()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var child = Substitute.For<ISurrealDbSession>();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.SignIn(Arg.Any<NamespaceAuth>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Tokens>(null!));
        child.Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await using var store = new DocumentStore(ScopedOptions(SystemAuthenticationScope.Namespace));
        await using var session = await store.CreateAuthenticatedSessionAsync(client, "aero", "other");

        session.ShouldBeSameAs(child);
        await child.Received(1).SignIn(
            Arg.Is<NamespaceAuth>(auth => auth.Namespace == "aero"),
            Arg.Any<CancellationToken>());
        await child.Received(1).Use("aero", "other", Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Namespace_scoped_credentials_reject_another_namespace_before_creating_a_child()
    {
        var client = Substitute.For<ISurrealDbClient>();
        await using var store = new DocumentStore(ScopedOptions(SystemAuthenticationScope.Namespace));

        await Should.ThrowAsync<InvalidOperationException>(
            () => store.CreateAuthenticatedSessionAsync(client, "other", "vault"));

        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Scoped_system_authentication_rejects_incomplete_credentials_before_creating_a_child()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var options = ScopedOptions(SystemAuthenticationScope.Database);
        options.Password = null;

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () =>
            {
                await using var store = new DocumentStore(options);
                await store.CreateAuthenticatedSessionAsync(client, "aero", "vault");
            });

        exception.Message.ShouldNotContain("synthetic-only-password");
        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(SystemAuthenticationScope.Namespace, "Endpoint")]
    [Arguments(SystemAuthenticationScope.Namespace, "Namespace")]
    [Arguments(SystemAuthenticationScope.Namespace, "Database")]
    [Arguments(SystemAuthenticationScope.Namespace, "Username")]
    [Arguments(SystemAuthenticationScope.Namespace, "Password")]
    [Arguments(SystemAuthenticationScope.Database, "Endpoint")]
    [Arguments(SystemAuthenticationScope.Database, "Namespace")]
    [Arguments(SystemAuthenticationScope.Database, "Database")]
    [Arguments(SystemAuthenticationScope.Database, "Username")]
    [Arguments(SystemAuthenticationScope.Database, "Password")]
    public async Task Scoped_system_authentication_rejects_missing_or_whitespace_required_configuration_before_creating_a_child(
        SystemAuthenticationScope scope,
        string missingProperty)
    {
        var options = ScopedOptions(scope);
        switch (missingProperty)
        {
            case "Endpoint":
                options.Endpoint = " ";
                break;
            case "Namespace":
                options.Namespace = " ";
                break;
            case "Database":
                options.Database = " ";
                break;
            case "Username":
                options.Username = " ";
                break;
            case "Password":
                options.Password = " ";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(missingProperty));
        }

        var client = Substitute.For<ISurrealDbClient>();

        await Should.ThrowAsync<InvalidOperationException>(
            async () =>
            {
                await using var store = new DocumentStore(options);
                await store.CreateAuthenticatedSessionAsync(client, "aero", "vault");
            });

        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Scoped_system_authentication_rejects_an_unknown_scope_before_creating_a_child()
    {
        var options = ScopedOptions((SystemAuthenticationScope)999);
        var client = Substitute.For<ISurrealDbClient>();

        await Should.ThrowAsync<InvalidOperationException>(
            async () =>
            {
                await using var store = new DocumentStore(options);
                await store.CreateAuthenticatedSessionAsync(client, "aero", "vault");
            });

        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Scoped_system_authentication_rejects_conflicting_token_record_access_and_database_per_tenant_before_creating_a_child()
    {
        var tokenClient = Substitute.For<ISurrealDbClient>();
        var tokenOptions = ScopedOptions(SystemAuthenticationScope.Database);
        tokenOptions.Token = "synthetic-token";

        await Should.ThrowAsync<InvalidOperationException>(
            async () =>
            {
                await using var tokenStore = new DocumentStore(tokenOptions);
                await tokenStore.CreateAuthenticatedSessionAsync(tokenClient, "aero", "vault");
            });
        await tokenClient.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());

        var recordClient = Substitute.For<ISurrealDbClient>();
        var recordOptions = ScopedOptions(SystemAuthenticationScope.Database);
        recordOptions.RecordAccess = new RecordAccessCredentials
        {
            Access = "runtime",
            Username = "worker",
            Password = "synthetic-record-password"
        };

        await Should.ThrowAsync<InvalidOperationException>(
            async () =>
            {
                await using var recordStore = new DocumentStore(recordOptions);
                await recordStore.CreateAuthenticatedSessionAsync(recordClient, "aero", "vault");
            });
        await recordClient.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());

        var tenancyClient = Substitute.For<ISurrealDbClient>();
        var tenancyOptions = ScopedOptions(SystemAuthenticationScope.Database);
        tenancyOptions.TenancyStyle = TenancyStyle.DatabasePerTenant;

        await Should.ThrowAsync<InvalidOperationException>(
            async () =>
            {
                await using var tenancyStore = new DocumentStore(tenancyOptions);
                await tenancyStore.CreateAuthenticatedSessionAsync(tenancyClient, "aero", "vault");
            });
        await tenancyClient.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Cancelled_scoped_system_signin_disposes_the_child_without_selecting_a_database()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var child = Substitute.For<ISurrealDbSession>();
        using var cancellation = new CancellationTokenSource();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.SignIn(Arg.Any<DatabaseAuth>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<Tokens>(cancellation.Token);
            });
        child.DisposeAsync().Returns(ValueTask.CompletedTask);

        await using var store = new DocumentStore(ScopedOptions(SystemAuthenticationScope.Database));

        await Should.ThrowAsync<TaskCanceledException>(
            () => store.CreateAuthenticatedSessionAsync(client, "aero", "vault", cancellation.Token));

        await child.Received(1).DisposeAsync();
        await child.DidNotReceive().Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Scoped_system_authentication_preserves_a_redacted_signin_failure_when_child_cleanup_also_fails(bool cancelled)
    {
        var client = Substitute.For<ISurrealDbClient>();
        var child = Substitute.For<ISurrealDbSession>();
        using var cancellation = new CancellationTokenSource();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.SignIn(Arg.Any<DatabaseAuth>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (cancelled)
                {
                    cancellation.Cancel();
                    return Task.FromCanceled<Tokens>(cancellation.Token);
                }

                return Task.FromException<Tokens>(
                    new InvalidOperationException("scoped sign-in rejected: synthetic-only-password"));
            });
        child.DisposeAsync().Returns(
            ValueTask.FromException(new InvalidOperationException("child cleanup leaked synthetic-only-password")));

        await using var store = new DocumentStore(ScopedOptions(SystemAuthenticationScope.Database));

        var exception = await Should.ThrowAsync<Exception>(
            () => store.CreateAuthenticatedSessionAsync(client, "aero", "vault", cancellation.Token));

        if (cancelled)
            exception.ShouldBeOfType<TaskCanceledException>();
        else
            exception.ShouldBeOfType<InvalidOperationException>();

        exception.Message.ShouldNotContain("synthetic-only-password");
        exception.InnerException.ShouldBeNull();
        await child.Received(1).DisposeAsync();
        await child.DidNotReceive().Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Scoped_system_authentication_rejects_options_mutated_after_store_construction_before_any_child_is_created()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var options = ScopedOptions(SystemAuthenticationScope.Database);
        await using var store = new DocumentStore(options);

        options.SystemAuthenticationScope = SystemAuthenticationScope.Root;
        options.Username = "mutated-root-user";
        options.Password = "mutated-root-password";
        options.Namespace = "other";
        options.Database = "other";
        options.Endpoint = "http://127.0.0.1:8001";
        options.TenancyStyle = TenancyStyle.DatabasePerTenant;
        options.ClientFactory = () => Substitute.For<ISurrealDbClient>();

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            () => store.CreateAuthenticatedSessionAsync(client, "aero", "vault"));

        exception.Message.ShouldNotContain("synthetic-only-password");
        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Root_store_cannot_be_mutated_into_a_scoped_system_store_before_any_parent_is_forked()
    {
        var substitute = Substitute.For(
            new[] { typeof(ISurrealDbClient), typeof(ISurrealDbSession) },
            Array.Empty<object>());
        var client = (ISurrealDbClient)substitute;
        var parent = (ISurrealDbSession)substitute;
        var options = new StoreOptions
        {
            Username = "root-only-user",
            Password = "synthetic-root-password"
        };
        await using var store = new DocumentStore(options);

        options.SystemAuthenticationScope = SystemAuthenticationScope.Database;
        options.Namespace = "aero";
        options.Database = "vault";

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            () => store.CreateAuthenticatedSessionAsync(client, "aero", "vault"));

        exception.Message.ShouldNotContain("synthetic-root-password");
        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
        await parent.DidNotReceive().ForkSession(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Scoped_primary_client_factory_signs_in_at_database_scope_before_selecting_its_fixed_target()
    {
        var client = Substitute.For<ISurrealDbClient>();
        client.Connect(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        client.SignIn(Arg.Any<DatabaseAuth>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Tokens>(null!));
        client.Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var options = ScopedOptions(SystemAuthenticationScope.Database);
        options.Schema.AutoCreate = false;
        options.ClientFactory = () => client;

        await using var store = new DocumentStore(options);
        await store.InitializeAsync();

        await client.Received(1).SignIn(
            Arg.Is<DatabaseAuth>(auth =>
                auth.Username == "vault-provisioner"
                && auth.Password == "synthetic-only-password"
                && auth.Namespace == "aero"
                && auth.Database == "vault"),
            Arg.Any<CancellationToken>());
        Received.InOrder(() =>
        {
            client.Connect(Arg.Any<CancellationToken>());
            client.SignIn(Arg.Any<DatabaseAuth>(), Arg.Any<CancellationToken>());
            client.Use("aero", "vault", Arg.Any<CancellationToken>());
        });
    }

    [Test]
    public async Task Scoped_system_authentication_rejects_a_foreign_per_schema_database_before_the_client_factory_runs()
    {
        var factoryCalls = 0;
        var options = ScopedOptions(SystemAuthenticationScope.Database);
        options.Schema.AutoCreate = false;
        options.Schema.For<ScopedSystemAccountDocument>().Schema("other");
        options.ClientFactory = () =>
        {
            factoryCalls++;
            return Substitute.For<ISurrealDbClient>();
        };

        await using var store = new DocumentStore(options);

        await Should.ThrowAsync<InvalidOperationException>(() => store.InitializeAsync());

        factoryCalls.ShouldBe(0);
    }

    private static StoreOptions ScopedOptions(SystemAuthenticationScope scope) => new()
    {
        Endpoint = "http://127.0.0.1:8000",
        Namespace = "aero",
        Database = "vault",
        Username = "vault-provisioner",
        Password = "synthetic-only-password",
        SystemAuthenticationScope = scope
    };

    private sealed class ScopedSystemAccountDocument
    {
        public string Id { get; set; } = string.Empty;
    }
}
