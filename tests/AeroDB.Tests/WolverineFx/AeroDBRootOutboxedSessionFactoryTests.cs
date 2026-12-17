using AeroDB.Sable;
using AeroDB.WolverineFx;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using SurrealDb.Net;
using TUnit.Core;
using Wolverine;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;

namespace AeroDB.Tests;

/// <summary>
/// Contract tests for the ROOT-only outboxed-session boundary. The main
/// coordinator store is deliberately distinct from the per-customer factory.
/// </summary>
public sealed class AeroDBRootOutboxedSessionFactoryTests
{
    [Test]
    public void Composite_registration_exposes_one_root_factory_without_registering_another_message_store()
    {
        var options = new WolverineOptions();
        options.Services.AddSingleton(DocumentStore(out _));
        options.Services.AddLogging();

        options.PersistMessagesWithAeroDBTenancy(
            Substitute.For<IAeroDBTenantStoreDirectory>(),
            Substitute.For<IAeroDBTenantDocumentStoreFactory>());

        options.Services.Count(descriptor => descriptor.ServiceType == typeof(IAeroDBRootOutboxedSessionFactory))
            .ShouldBe(1);
        options.Services.Count(descriptor => descriptor.ServiceType == typeof(IMessageStore))
            .ShouldBe(1);
    }

    [Test]
    public async Task Root_factory_rejects_a_customer_tagged_context_before_opening_the_main_document_session()
    {
        var documentStore = DocumentStore(out var client);
        var factory = Factory(documentStore, client, out _);
        var context = Context("customer-42");

        await Should.ThrowAsync<InvalidOperationException>(() => factory.OpenSessionAsync(context));

        await documentStore.DidNotReceive().OpenSessionAsync(
            Arg.Any<SessionOptions>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Root_factory_honors_pre_cancellation_before_opening_the_main_document_session()
    {
        var documentStore = DocumentStore(out var client);
        var factory = Factory(documentStore, client, out _);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            factory.OpenSessionAsync(Context(null), cancellation.Token));

        await documentStore.DidNotReceive().OpenSessionAsync(
            Arg.Any<SessionOptions>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Root_factory_accepts_the_reserved_main_marker_without_tenant_routing()
    {
        var documentStore = DocumentStore(out var client);
        var factory = Factory(documentStore, client, out _);
        var session = Substitute.For<IDocumentSession>();
        documentStore.OpenSessionAsync(Arg.Any<SessionOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(session));

        var opened = await factory.OpenSessionAsync(Context("main"));

        opened.ShouldBeSameAs(session);
        documentStore.DidNotReceive().WithTenant(Arg.Any<string>());
    }

    [Test]
    public async Task Root_factory_accepts_the_reserved_default_marker_without_tenant_routing()
    {
        var documentStore = DocumentStore(out var client);
        var factory = Factory(documentStore, client, out _);
        var session = Substitute.For<IDocumentSession>();
        documentStore.OpenSessionAsync(Arg.Any<SessionOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(session));

        var opened = await factory.OpenSessionAsync(Context("default"));

        opened.ShouldBeSameAs(session);
        documentStore.DidNotReceive().WithTenant(Arg.Any<string>());
    }

    [Test]
    public async Task Root_factory_rejects_whitespace_tenant_tags_before_opening_the_main_document_session()
    {
        var documentStore = DocumentStore(out var client);
        var factory = Factory(documentStore, client, out _);

        await Should.ThrowAsync<InvalidOperationException>(() => factory.OpenSessionAsync(Context(" ")));

        await documentStore.DidNotReceive().OpenSessionAsync(
            Arg.Any<SessionOptions>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Root_factory_disposes_an_opened_session_when_the_context_becomes_customer_tagged_during_open()
    {
        var documentStore = DocumentStore(out var client);
        var factory = Factory(documentStore, client, out _);
        var session = Substitute.For<IDocumentSession>();
        var pendingSession = new TaskCompletionSource<IDocumentSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        documentStore.OpenSessionAsync(Arg.Any<SessionOptions>(), Arg.Any<CancellationToken>())
            .Returns(pendingSession.Task);
        var context = Context("main");
        var previousStorage = context.Storage;
        var previousTransaction = context.Transaction;

        var opening = factory.OpenSessionAsync(context);
        context.TenantId = "customer-42";
        pendingSession.SetResult(session);

        await Should.ThrowAsync<InvalidOperationException>(() => opening);
        await session.Received(1).DisposeAsync();
        ReferenceEquals(context.Storage, previousStorage).ShouldBeTrue();
        ReferenceEquals(context.Transaction, previousTransaction).ShouldBeTrue();
    }

    [Test]
    public async Task Root_factory_disposes_an_opened_session_when_cancellation_arrives_after_a_provider_ignores_it()
    {
        var documentStore = DocumentStore(out var client);
        var factory = Factory(documentStore, client, out _);
        var session = Substitute.For<IDocumentSession>();
        var pendingSession = new TaskCompletionSource<IDocumentSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        documentStore.OpenSessionAsync(Arg.Any<SessionOptions>(), Arg.Any<CancellationToken>())
            .Returns(pendingSession.Task);
        var context = Context("main");
        var previousStorage = context.Storage;
        var previousTransaction = context.Transaction;
        using var cancellation = new CancellationTokenSource();

        var opening = factory.OpenSessionAsync(context, cancellation.Token);
        cancellation.Cancel();
        pendingSession.SetResult(session);

        await Should.ThrowAsync<OperationCanceledException>(() => opening);
        await session.Received(1).DisposeAsync();
        ReferenceEquals(context.Storage, previousStorage).ShouldBeTrue();
        ReferenceEquals(context.Transaction, previousTransaction).ShouldBeTrue();
    }

    [Test]
    public async Task Root_factory_never_disposes_the_borrowed_main_client_when_its_session_is_disposed()
    {
        var documentStore = DocumentStore(out var client);
        var factory = Factory(documentStore, client, out _);
        var session = Substitute.For<IDocumentSession>();
        documentStore.OpenSessionAsync(Arg.Any<SessionOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(session));

        await using (var opened = await factory.OpenSessionAsync(Context("main")))
        {
            opened.ShouldBeSameAs(session);
        }

        await client.DidNotReceive().DisposeAsync();
    }

    [Test]
    public async Task Root_factory_enlists_the_borrowed_main_store_and_the_opened_session_in_one_outbox_transaction()
    {
        var documentStore = DocumentStore(out var client);
        var factory = Factory(documentStore, client, out var rawMainStore);
        var session = Substitute.For<IDocumentSession>();
        documentStore.OpenSessionAsync(Arg.Any<SessionOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(session));
        var context = Context(null);
        var envelope = new Envelope
        {
            Id = Guid.NewGuid(),
            MessageType = "contractorai.invitation.acceptance/v1",
            Destination = new Uri("loopback://root-invitation"),
            Data = "root-outbox"u8.ToArray()
        };

        var opened = await factory.OpenSessionAsync(context);
        var transaction = context.Transaction.ShouldBeOfType<AeroDBEnvelopeTransaction>();
        await transaction.PersistOutgoingAsync(envelope);

        opened.ShouldBeSameAs(session);
        context.Storage.ShouldBeSameAs(rawMainStore);
        session.Received(1).QueueRecordMutation(
            Arg.Is<ValidatedRecordMutation>(mutation => IsExpectedOutgoingMutation(mutation, envelope)));
        session.DidNotReceiveWithAnyArgs().QueueSqlCommand(default!, default!, default!);
        await documentStore.Received(1).OpenSessionAsync(
            Arg.Is<SessionOptions>(options =>
                options.Tracking == DocumentTracking.None
                && options.Listeners.Single() is FlushOutgoingMessagesOnAeroDBCommit),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Root_factory_is_not_the_customer_factory_and_customer_routing_remains_registered()
    {
        var options = new WolverineOptions();
        options.Services.AddSingleton(DocumentStore(out _));
        options.Services.AddLogging();
        options.PersistMessagesWithAeroDBTenancy(
            Substitute.For<IAeroDBTenantStoreDirectory>(),
            Substitute.For<IAeroDBTenantDocumentStoreFactory>());

        await using var provider = options.Services.BuildServiceProvider();

        provider.GetRequiredService<IAeroDBRootOutboxedSessionFactory>()
            .ShouldBeOfType<AeroDBRootOutboxedSessionFactory>();
        provider.GetRequiredService<IAeroDBTenantedOutboxedSessionFactory>()
            .ShouldBeOfType<AeroDBTenantedOutboxedSessionFactory>();
    }

    private static IAeroDBRootOutboxedSessionFactory Factory(
        IDocumentStore documentStore,
        ISurrealDbClient client,
        out AeroDBMessageStore rawMainStore)
    {
        rawMainStore = new AeroDBMessageStore(
            client,
            NullLogger<AeroDBMessageStore>.Instance,
            loggerFactory: null,
            storeOptions: documentStore.Options,
            ownsClient: false);
        var composite = new AeroDBCompositeMainMessageStore(
            rawMainStore,
            new AeroDBMainStoreIdentity(documentStore.Options.Namespace!, documentStore.Options.Database!));

        return new AeroDBRootOutboxedSessionFactory(documentStore, composite);
    }

    private static bool IsExpectedOutgoingMutation(ValidatedRecordMutation mutation, Envelope envelope)
    {
        if (mutation.Kind != ValidatedRecordMutationKind.Create
            || !string.Equals(mutation.Target.Table, "wolverine_outgoing_envelopes", StringComparison.Ordinal)
            || !mutation.Target.TryDeserializeId<string>(out var id)
            || !string.Equals(id, envelope.Id.ToString("D"), StringComparison.Ordinal))
        {
            return false;
        }

        return mutation.Content.TryGetValue("body", out var body)
            && body is string encodedBody
            && Convert.FromBase64String(encodedBody).SequenceEqual(envelope.Data!)
            && mutation.Content.TryGetValue("message_type", out var messageType)
            && string.Equals(messageType?.ToString(), envelope.MessageType, StringComparison.Ordinal)
            && mutation.Content.TryGetValue("destination", out var destination)
            && string.Equals(destination?.ToString(), envelope.Destination?.ToString(), StringComparison.Ordinal);
    }

    private static IDocumentStore DocumentStore(out ISurrealDbClient client)
    {
        client = Substitute.For<ISurrealDbClient>();
        var documentStore = Substitute.For<IDocumentStore>();
        documentStore.Client.Returns(client);
        documentStore.Options.Returns(new StoreOptions
        {
            Endpoint = "ws://root-factory.test/rpc",
            Namespace = "aero",
            Database = "main"
        });
        return documentStore;
    }

    private static MessageContext Context(string? tenantId)
    {
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(new WolverineOptions());
        var context = new MessageContext(runtime);
        if (tenantId is not null)
            context.TenantId = tenantId;

        return context;
    }
}
