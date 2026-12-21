using AeroDB.Sable;
using Shouldly;
using TickerQ.Utilities;
using TickerQ.Utilities.Entities;
using TickerQ.Utilities.Enums;
using TickerQ.Utilities.Interfaces;
using TickerQ.Utilities.Models;
using TUnit.Core;
using Occurrence = TickerQ.Utilities.Entities.CronTickerOccurrenceEntity<TickerQ.Utilities.Entities.CronTickerEntity>;

namespace AeroDB.TickerQ.Tests;

[NotInParallel]
public partial class ProviderTests
{
    private sealed class Clock : ITickerClock
    {
        public DateTime UtcNow { get; set; } = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
    }

    private static async Task<IDocumentStore> Embedded(IDocumentSessionListener? listener = null)
    {
        var store = Documents.For(o =>
        {
            o.Namespace = "scheduler";
            o.Database = "test";
            if (listener != null) o.Listeners.Add(listener);
            o.ClientFactory = () => new SurrealDb.Embedded.InMemory.SurrealDbMemoryClient();
            o.ProjectionBuild.EnsureStateTable = false;
            TickerSchema.Configure(o);
        });
        await store.InitializeAsync();
        return store;
    }

    private static SableTickerProvider Node(IDocumentStore store, Clock clock, string owner = "a",
        string partition = "acme", long epoch = 1) =>
        new(store, partition, epoch, owner, TimeSpan.FromSeconds(30), 25, clock);

    private static async Task Activate(SableTickerProvider provider)
    {
        await provider.BeginReconciliationActivationEpochAsync(1);
        await provider.CommitReconciliationActivationEpochAsync(1);
    }

    private static TimeTickerEntity Job(Clock clock) => new()
    {
        Id = Guid.NewGuid(), Function = "test", ExecutionTime = clock.UtcNow, Request = [0, 255, 128]
    };

    private static InternalFunctionContext Finish(AcquisitionLease lease, TickerType kind = TickerType.TimeTicker)
    {
        var context = new InternalFunctionContext { TickerId = lease.TickerId, Type = kind, AcquisitionToken = lease.AcquisitionToken };
        context.SetProperty(x => x.Status, TickerStatus.Done);
        return context;
    }

    [Test]
    public async Task Roundtrip()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var p = Node(store, clock);
        await Activate(p);
        var job = Job(clock);
        var empty = Job(clock);
        empty.Request = [];
        var other = Job(clock);
        other.Request = null;
        (await p.AddTimeTickers([job, empty, other])).ShouldBe(3);
        (await p.AddTimeTickers([job])).ShouldBe(0);
        (await p.GetTimeTickerRequest(job.Id)).ShouldBe(job.Request);
        (await p.GetTimeTickerRequest(empty.Id)).ShouldBeEmpty();
        (await p.GetTimeTickerRequest(other.Id)).ShouldBeNull();
        (await p.GetEarliestTimeTickers()).Length.ShouldBe(3);
        job.ExecutionTime = clock.UtcNow.AddMinutes(1);
        (await p.UpdateTimeTickers([job])).ShouldBe(1);
        (await p.AcquireImmediateTimeTickersAsync([job.Id])).ShouldBeEmpty();
        (await p.RemoveTimeTickers([empty.Id, other.Id])).ShouldBe(2);
        (await p.GetEarliestTimeTickers()).Single().ExecutionTime.ShouldBe(job.ExecutionTime);
    }

    [Test]
    public async Task RollbackAndEpochFence()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var p = Node(store, clock);
        var job = Job(clock);
        await Should.ThrowAsync<InvalidOperationException>(() => p.AddTimeTickers([job]));
        await Activate(p);
        await Should.ThrowAsync<ArgumentException>(() => p.AddTimeTickers([job, job]));
        (await p.GetTimeTickerById(job.Id)).ShouldBeNull();
        await p.AddTimeTickers([job]);
        var next = Node(store, clock, epoch: 2);
        await next.BeginReconciliationActivationEpochAsync(2);
        await next.AdvanceReconciliationCheckpointAsync(2, "batch1");
        (await p.GetEarliestTimeTickers()).ShouldBeEmpty();
        var restarted = Node(store, clock, epoch: 2);
        (await restarted.GetReconciliationActivationStateAsync()).Checkpoint.ShouldBe("batch1");
        await restarted.CommitReconciliationActivationEpochAsync(2);
        await Should.ThrowAsync<InvalidOperationException>(() => p.RemoveTimeTickers([job.Id]));
        (await restarted.GetEarliestTimeTickers()).Single().Id.ShouldBe(job.Id);
    }

    [Test]
    public async Task SameIdDifferentPartitions()
    {
        await using var store = await Embedded();
        await Isolated(store);
    }

    private static async Task Isolated(IDocumentStore store)
    {
        var clock = new Clock();
        var a = Node(store, clock, partition: "one");
        var b = Node(store, clock, partition: "two");
        await Activate(a);
        await Activate(b);
        var job = Job(clock);
        await a.AddTimeTickers([job]);
        (await b.GetTimeTickerById(job.Id)).ShouldBeNull();
        var foreign = await a.GetTimeTickerById(job.Id);
        await Should.ThrowAsync<ArgumentException>(() => b.AddTimeTickers([foreign]));
        job.Request = [4];
        await b.AddTimeTickers([job]);
        (await b.GetTimeTickerRequest(job.Id)).ShouldBe(new byte[] { 4 });
        await b.RemoveTimeTickers([job.Id]);
        (await a.GetTimeTickerRequest(job.Id)).ShouldBe(new byte[] { 0, 255, 128 });
    }

    [Test]
    public async Task Recovery()
    {
        await using var store = await Embedded();
        await ExerciseRecovery(store, store);
    }

    private static async Task ExerciseRecovery(IDocumentStore store, IDocumentStore store2)
    {
        var clock = new Clock();
        var a = Node(store, clock);
        var b = Node(store2, clock, "b");
        await Activate(a);
        var job = Job(clock);
        await a.AddTimeTickers([job]);
        var id = job.Id;
        var first = (await a.AcquireImmediateTimeTickersAsync([id, id])).Single();
        var lease = new AcquisitionLease(id, first.AcquisitionToken);
        (await b.TransitionQueuedTimeTickersToInProgressAsync([lease])).ShouldBeEmpty();
        (await a.TransitionQueuedTimeTickersToInProgressAsync([lease])).Single().ShouldBe(id);
        (await a.RenewTimeTickerLeases([lease], clock.UtcNow.AddMinutes(1))).ShouldBe(1);
        clock.UtcNow = clock.UtcNow.AddSeconds(31);
        (await b.RecoverStaleTickers(1)).RestartedTimeTickers.ShouldBe(0);
        (await a.GetStillHeldTickerIds([lease], [])).Single().ShouldBe(id);
        clock.UtcNow = clock.UtcNow.AddSeconds(30);
        (await a.CommitTerminalTickerAsync(Finish(lease))).ShouldBeFalse();
        (await b.RecoverStaleTickers(1)).RestartedTimeTickers.ShouldBe(1);
        var second = (await b.AcquireImmediateTimeTickersAsync([id])).Single();
        second.AcquisitionToken.ShouldNotBe(lease.AcquisitionToken);
        var replacement = new AcquisitionLease(id, second.AcquisitionToken);
        (await b.TransitionQueuedTimeTickersToInProgressAsync([replacement])).Single().ShouldBe(id);
        (await a.RenewTimeTickerLeases([lease], clock.UtcNow.AddMinutes(1))).ShouldBe(0);
        (await b.CommitTerminalTickerAsync(Finish(lease))).ShouldBeFalse();
        (await b.CommitTerminalTickerAsync(Finish(replacement))).ShouldBeTrue();
        (await a.GetTimeTickerById(id)).Status.ShouldBe(TickerStatus.Done);
        (await b.CommitTerminalTickerAsync(Finish(replacement))).ShouldBeFalse();
    }

    [Test]
    public async Task ExpiredQueuedLeaseDoesNotConsumeRestartAllowance()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var p = Node(store, clock);
        await Activate(p);
        var job = Job(clock);
        await p.AddTimeTickers([job]);
        await p.AcquireImmediateTimeTickersAsync([job.Id]);
        clock.UtcNow = clock.UtcNow.AddSeconds(31);
        (await p.RecoverStaleTickers(0)).RestartedTimeTickers.ShouldBe(1);
        var owned = (await p.AcquireImmediateTimeTickersAsync([job.Id])).Single();
        await p.TransitionQueuedTimeTickersToInProgressAsync([new(owned.Id, owned.AcquisitionToken)]);
        clock.UtcNow = clock.UtcNow.AddSeconds(31);
        (await p.RecoverStaleTickers(0)).CancelledTimeTickers.ShouldBe(1);
        (await p.GetTimeTickerById(job.Id)).Status.ShouldBe(TickerStatus.Cancelled);
    }

    [Test]
    public async Task ConcurrentCronSlotHasExactlyOneOwner()
    {
        await using var store = await Embedded();
        await RaceCronSlot(store, store);
    }

    private static async Task RaceCronSlot(IDocumentStore first, IDocumentStore second)
    {
        var clock = new Clock();
        var a = Node(first, clock, "first", "slot-race");
        var b = Node(second, clock, "second", "slot-race");
        await Task.WhenAll(a.BeginReconciliationActivationEpochAsync(1), b.BeginReconciliationActivationEpochAsync(1));
        await Task.WhenAll(a.CommitReconciliationActivationEpochAsync(1), b.CommitReconciliationActivationEpochAsync(1));
        var definition = new CronTickerEntity { Id = Guid.NewGuid(), Function = "cron", Expression = "* * * * *" };
        (await a.InsertCronTickers([definition])).ShouldBe(1);
        var saved = (await b.GetAllCronTickerExpressions()).Single();
        async Task<List<Occurrence>> Claim(SableTickerProvider node)
        {
            var context = new InternalManagerContext(saved.Id) { DefinitionRevision = saved.DefinitionRevision };
            return await node.QueueCronTickerOccurrences((clock.UtcNow, [context])).ToListAsync();
        }
        var batches = await Task.WhenAll(Claim(a), Claim(b));
        var acquired = batches.SelectMany(batch => batch).Single();
        var stored = (await a.GetAllCronTickerOccurrences(x => x.CronTickerId == saved.Id)).Single();
        stored.Id.ShouldBe(acquired.Id);
        stored.AcquisitionToken.ShouldBe(acquired.AcquisitionToken);
    }

    [Test]
    public async Task CronSlotIsUnique()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var p = Node(store, clock);
        await Activate(p);
        var definition = new CronTickerEntity { Id = Guid.NewGuid(), Function = "cron", Expression = "* * * * *", Request = [1, 2] };
        (await p.InsertCronTickers([definition])).ShouldBe(1);
        var saved = (await p.GetAllCronTickerExpressions()).Single();
        var context = new InternalManagerContext(saved.Id) { DefinitionRevision = saved.DefinitionRevision };
        var item = (await p.QueueCronTickerOccurrences((clock.UtcNow, [context])).ToListAsync()).Single();
        (await p.QueueCronTickerOccurrences((clock.UtcNow, [context])).ToListAsync()).ShouldBeEmpty();
        (await p.GetCronTickerOccurrenceRequest(item.Id)).ShouldBe(definition.Request);
        var lease = new AcquisitionLease(item.Id, item.AcquisitionToken);
        (await p.TransitionQueuedCronOccurrencesToInProgressAsync([lease])).Single().ShouldBe(item.Id);
        await Should.ThrowAsync<InvalidOperationException>(() => p.RemoveCronTickers([saved.Id]));
        var completed = Finish(lease, TickerType.CronTickerOccurrence);
        completed.ParentId = Guid.NewGuid();
        (await p.CommitTerminalTickerAsync(completed)).ShouldBeFalse();
        completed.ParentId = saved.Id;
        (await p.CommitTerminalTickerAsync(completed)).ShouldBeTrue();
        (await p.RemoveCronTickers([saved.Id])).ShouldBe(1);
        (await p.GetAllCronTickerOccurrences(x => true)).ShouldBeEmpty();
    }
}
