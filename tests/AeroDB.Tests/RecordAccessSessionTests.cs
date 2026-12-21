using AeroDB.Sable;
using NSubstitute;
using Shouldly;
using SurrealDb.Net;
using SurrealDb.Net.Models.Auth;
using TUnit.Core;

namespace AeroDB.Tests;

/// <summary>
/// Regression tests for least-privilege SurrealDB record-access sessions.
/// These tests deliberately use SDK substitutes only: the record credential
/// must be sent to each isolated child, never inherited from a privileged
/// parent connection.
/// </summary>
[NotInParallel]
public sealed class RecordAccessSessionTests
{
    [Test]
    public async Task Record_access_creates_and_signs_in_a_fresh_child_before_selecting_its_configured_target()
    {
        var substitute = Substitute.For(
            new[] { typeof(ISurrealDbClient), typeof(ISurrealDbSession) },
            Array.Empty<object>());
        var client = (ISurrealDbClient)substitute;
        var parent = (ISurrealDbSession)substitute;
        var child = Substitute.For<ISurrealDbSession>();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.SignIn(Arg.Any<RecordAccessSignIn>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Tokens>(null!));
        child.Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await using var store = new DocumentStore(RecordAccessOptions());

        await using var session = await store.CreateAuthenticatedSessionAsync(client, "aero", "vault");

        session.ShouldBeSameAs(child);
        await client.Received(1).CreateSession(Arg.Any<CancellationToken>());
        await parent.DidNotReceive().ForkSession(Arg.Any<CancellationToken>());
        await child.Received(1).SignIn(
            Arg.Is<RecordAccessSignIn>(auth =>
                auth.Access == "vault_service"
                && auth.Username == "vault-worker"
                && auth.Password == "credential-not-logged"
                && auth.Namespace == "aero"
                && auth.Database == "vault"),
            Arg.Any<CancellationToken>());
        await child.Received(1).Use("aero", "vault", Arg.Any<CancellationToken>());
        Received.InOrder(() =>
        {
            child.SignIn(Arg.Any<RecordAccessSignIn>(), Arg.Any<CancellationToken>());
            child.Use("aero", "vault", Arg.Any<CancellationToken>());
        });
    }

    [Test]
    public async Task Record_access_signs_in_each_isolated_child_without_reusing_parent_authority()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var first = Substitute.For<ISurrealDbSession>();
        var second = Substitute.For<ISurrealDbSession>();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(first), Task.FromResult(second));
        first.SignIn(Arg.Any<RecordAccessSignIn>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<Tokens>(null!));
        second.SignIn(Arg.Any<RecordAccessSignIn>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<Tokens>(null!));
        first.Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        second.Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        await using var store = new DocumentStore(RecordAccessOptions());
        await using var firstSession = await store.CreateAuthenticatedSessionAsync(client, "aero", "vault");
        await using var secondSession = await store.CreateAuthenticatedSessionAsync(client, "aero", "vault");

        firstSession.ShouldBeSameAs(first);
        secondSession.ShouldBeSameAs(second);
        await first.Received(1).SignIn(Arg.Any<RecordAccessSignIn>(), Arg.Any<CancellationToken>());
        await second.Received(1).SignIn(Arg.Any<RecordAccessSignIn>(), Arg.Any<CancellationToken>());
        await first.Received(1).Use("aero", "vault", Arg.Any<CancellationToken>());
        await second.Received(1).Use("aero", "vault", Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Failed_record_access_signin_disposes_child_without_selecting_a_database()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var child = Substitute.For<ISurrealDbSession>();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.SignIn(Arg.Any<RecordAccessSignIn>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Tokens>(new InvalidOperationException("record access rejected")));
        child.DisposeAsync().Returns(ValueTask.CompletedTask);

        await using var store = new DocumentStore(RecordAccessOptions());

        await Should.ThrowAsync<InvalidOperationException>(
            () => store.CreateAuthenticatedSessionAsync(client, "aero", "vault"));

        await child.Received(1).DisposeAsync();
        await child.DidNotReceive().Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Cancelled_record_access_signin_disposes_child_without_selecting_a_database()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var child = Substitute.For<ISurrealDbSession>();
        using var cancellation = new CancellationTokenSource();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.SignIn(Arg.Any<RecordAccessSignIn>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<Tokens>(cancellation.Token);
            });
        child.DisposeAsync().Returns(ValueTask.CompletedTask);

        await using var store = new DocumentStore(RecordAccessOptions());

        await Should.ThrowAsync<TaskCanceledException>(
            () => store.CreateAuthenticatedSessionAsync(client, "aero", "vault", cancellation.Token));

        await child.Received(1).DisposeAsync();
        await child.DidNotReceive().Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Record_access_rejects_cancellation_before_creating_a_child_session()
    {
        var client = Substitute.For<ISurrealDbClient>();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await using var store = new DocumentStore(RecordAccessOptions());

        await Should.ThrowAsync<OperationCanceledException>(
            () => store.CreateAuthenticatedSessionAsync(client, "aero", "vault", cancellation.Token));

        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(null, "vault-worker", "credential-not-logged")]
    [Arguments("vault_service", null, "credential-not-logged")]
    [Arguments("vault_service", "vault-worker", null)]
    [Arguments("", "vault-worker", "credential-not-logged")]
    [Arguments("vault_service", "", "credential-not-logged")]
    [Arguments("vault_service", "vault-worker", "")]
    public async Task Record_access_rejects_incomplete_credentials_before_creating_a_child(
        string? access,
        string? username,
        string? password)
    {
        var client = Substitute.For<ISurrealDbClient>();
        await using var store = new DocumentStore(new StoreOptions
        {
            Namespace = "aero",
            Database = "vault",
            RecordAccess = new RecordAccessCredentials
            {
                Access = access!,
                Username = username!,
                Password = password!
            }
        });

        await Should.ThrowAsync<InvalidOperationException>(
            () => store.CreateAuthenticatedSessionAsync(client, "aero", "vault"));

        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Record_access_never_uses_root_authentication_for_a_record_principal()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var child = Substitute.For<ISurrealDbSession>();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.SignIn(Arg.Any<RecordAccessSignIn>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Tokens>(null!));
        child.Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var options = RecordAccessOptions();
        options.RecordAccess = new RecordAccessCredentials
        {
            Access = options.RecordAccess!.Access,
            Username = "root",
            Password = options.RecordAccess.Password
        };
        await using var store = new DocumentStore(options);

        await using var session = await store.CreateAuthenticatedSessionAsync(client, "aero", "vault");

        session.ShouldBeSameAs(child);
        await child.DidNotReceive().SignIn(Arg.Any<RootAuth>(), Arg.Any<CancellationToken>());
        await child.Received(1).SignIn(
            Arg.Is<RecordAccessSignIn>(auth => auth.Username == "root"),
            Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments("Token")]
    [Arguments("RootCredentials")]
    public async Task Record_access_rejects_conflicting_authentication_configuration_before_creating_a_child(string conflict)
    {
        var client = Substitute.For<ISurrealDbClient>();
        var options = RecordAccessOptions();
        if (conflict == "Token")
        {
            options.Token = "configured-token";
        }
        else
        {
            options.Username = "root-user";
            options.Password = "root-password";
        }

        await using var store = new DocumentStore(options);

        await Should.ThrowAsync<InvalidOperationException>(
            () => store.CreateAuthenticatedSessionAsync(client, "aero", "vault"));

        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments("other", "vault")]
    [Arguments("aero", "other")]
    public async Task Record_access_rejects_cross_target_session_creation_before_creating_a_child(string namespaceName, string databaseName)
    {
        var client = Substitute.For<ISurrealDbClient>();
        await using var store = new DocumentStore(RecordAccessOptions());

        await Should.ThrowAsync<InvalidOperationException>(
            () => store.CreateAuthenticatedSessionAsync(client, namespaceName, databaseName));

        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task Record_access_requires_a_configured_namespace_and_database_before_creating_a_child(
        bool omitNamespace,
        bool omitDatabase)
    {
        var client = Substitute.For<ISurrealDbClient>();
        var options = RecordAccessOptions();
        if (omitNamespace)
            options.Namespace = null;
        if (omitDatabase)
            options.Database = null;
        await using var store = new DocumentStore(options);

        await Should.ThrowAsync<InvalidOperationException>(
            () => store.CreateAuthenticatedSessionAsync(client, "aero", "vault"));

        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Record_access_rejects_database_per_tenant_before_creating_a_child()
    {
        var client = Substitute.For<ISurrealDbClient>();
        var options = RecordAccessOptions();
        options.TenancyStyle = TenancyStyle.DatabasePerTenant;
        await using var store = new DocumentStore(options);

        await Should.ThrowAsync<InvalidOperationException>(
            () => store.CreateAuthenticatedSessionAsync(client, "aero", "vault"));

        await client.DidNotReceive().CreateSession(Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Record_access_signin_failure_or_cancellation_is_preserved_when_child_cleanup_also_fails(
        bool cancelled)
    {
        const string secret = "record-access-secret-must-not-escape";
        var client = Substitute.For<ISurrealDbClient>();
        var child = Substitute.For<ISurrealDbSession>();
        using var cancellation = new CancellationTokenSource();
        client.CreateSession(Arg.Any<CancellationToken>()).Returns(Task.FromResult(child));
        child.SignIn(Arg.Any<RecordAccessSignIn>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (cancelled)
                {
                    cancellation.Cancel();
                    return Task.FromCanceled<Tokens>(cancellation.Token);
                }

                return Task.FromException<Tokens>(
                    new InvalidOperationException($"record access rejected: {secret}"));
            });
        child.DisposeAsync().Returns(
            ValueTask.FromException(new InvalidOperationException($"cleanup failed: {secret}")));

        await using var store = new DocumentStore(RecordAccessOptions());

        var exception = await Should.ThrowAsync<Exception>(
            () => store.CreateAuthenticatedSessionAsync(client, "aero", "vault", cancellation.Token));

        if (cancelled)
            exception.ShouldBeOfType<TaskCanceledException>();
        else
            exception.ShouldBeOfType<InvalidOperationException>();

        exception.Message.ShouldNotContain(secret);
        exception.Message.Contains("cleanup", StringComparison.OrdinalIgnoreCase).ShouldBeFalse();
        exception.InnerException.ShouldBeNull();
        await child.Received(1).DisposeAsync();
        await child.DidNotReceive().Use(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Invalid_record_access_configuration_is_rejected_before_client_factory_runs()
    {
        var factoryCalls = 0;
        var options = RecordAccessOptions();
        options.Token = "conflicting-token";
        options.ClientFactory = () =>
        {
            factoryCalls++;
            return Substitute.For<ISurrealDbClient>();
        };
        await using var store = new DocumentStore(options);

        await Should.ThrowAsync<InvalidOperationException>(() => store.InitializeAsync());

        factoryCalls.ShouldBe(0);
    }

    private static StoreOptions RecordAccessOptions() => new()
    {
        Namespace = "aero",
        Database = "vault",
        RecordAccess = new RecordAccessCredentials
        {
            Access = "vault_service",
            Username = "vault-worker",
            Password = "credential-not-logged"
        }
    };
}
