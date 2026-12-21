using System.Text.Json.Nodes;
using AeroDB.Sable;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TickerQ.Utilities.Entities;
using TickerQ.Utilities.Enums;
using TickerQ.Utilities.Models;
using TUnit.Core;
using Occurrence = TickerQ.Utilities.Entities.CronTickerOccurrenceEntity<TickerQ.Utilities.Entities.CronTickerEntity>;

namespace AeroDB.TickerQ.Tests;

public partial class ProviderTests
{
    private sealed class FailAfterCommit : DocumentSessionListenerBase
    {
        public bool Armed { get; set; }
        public int Failures { get; private set; }
        public override Task AfterCommitAsync(IDocumentSession session, IChangeSet changes, CancellationToken ct)
        {
            if (!Armed) return Task.CompletedTask;
            Failures++;
            throw new TimeoutException("Synthetic post-commit callback timeout.");
        }
    }

    [Test]
    public async Task AcknowledgedSaveWithCallbackFailureIsNotRetried()
    {
        var listener = new FailAfterCommit();
        await using var store = await Embedded(listener);
        var clock = new Clock();
        var p = Node(store, clock);
        await Activate(p);
        var job = Job(clock);
        await p.AddTimeTickers([job]);
        listener.Armed = true;
        await Should.ThrowAsync<PostCommitCallbackException>(() => p.AcquireImmediateTimeTickersAsync([job.Id]));
        listener.Failures.ShouldBe(1);
        listener.Armed = false;
        var next = Node(store, clock, "next");
        (await next.AcquireImmediateTimeTickersAsync([job.Id])).ShouldBeEmpty();
        (await next.GetTimeTickerById(job.Id)).Status.ShouldBe(TickerStatus.Queued);
        clock.UtcNow = clock.UtcNow.AddSeconds(31);
        (await next.RecoverStaleTickers(1)).RestartedTimeTickers.ShouldBe(1);
    }

    [Test]
    public async Task SchedulerFaultReleasesOnlyCurrentQueuedGeneration()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var p = Node(store, clock);
        await Activate(p);
        var job = Job(clock);
        await p.AddTimeTickers([job]);
        var first = (await p.AcquireImmediateTimeTickersAsync([job.Id])).Single();
        var release = new InternalFunctionContext { TickerId = job.Id, Type = TickerType.TimeTicker,
            AcquisitionToken = first.AcquisitionToken, ReleaseLock = true };
        release.SetProperty(x => x.Status, TickerStatus.Idle);
        (await p.UpdateTimeTicker(release)).ShouldBe(1);
        var second = (await p.AcquireImmediateTimeTickersAsync([job.Id])).Single();
        (await p.UpdateTimeTicker(release)).ShouldBe(0);
        (await p.GetTimeTickerById(job.Id)).AcquisitionToken.ShouldBe(second.AcquisitionToken);
    }

    [Test]
    public async Task DuplicateCronSlotRollsBackBatch()
    {
        await using var store = await Embedded();
        await SlotRollback(store);
    }

    private static async Task SlotRollback(IDocumentStore store)
    {
        var clock = new Clock();
        var p = Node(store, clock, partition: "rollback");
        await Activate(p);
        var cron = new CronTickerEntity { Id = Guid.NewGuid(), Function = "cron", Expression = "* * * * *" };
        await p.InsertCronTickers([cron]);
        Occurrence At(int minute) => new()
        {
            Id = Guid.NewGuid(), CronTickerId = cron.Id, DefinitionRevision = cron.DefinitionRevision,
            ExecutionTime = clock.UtcNow.AddMinutes(minute)
        };
        var original = At(0);
        await p.InsertCronTickerOccurrences([original]);
        var valid = At(1);
        await Should.ThrowAsync<InvalidOperationException>(() => p.InsertCronTickerOccurrences([valid, At(0)]));
        (await p.GetAllCronTickerOccurrences(x => true)).Single().Id.ShouldBe(original.Id);
        (await p.InsertCronTickerOccurrences([valid])).ShouldBe(1);
    }

    [Test]
    public async Task EarliestCronFiltersBeforeBatchLimit()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var p = new SableTickerProvider(store, "small", 1, "a", TimeSpan.FromMinutes(1), 1, clock);
        await Activate(p);
        CronTickerEntity Definition() => new() { Id = Guid.NewGuid(), Function = "cron", Expression = "* * * * *" };
        var first = Definition();
        var second = Definition();
        await p.InsertCronTickers([first, second]);
        Occurrence Item(CronTickerEntity cron, int minutes) => new()
        {
            Id = Guid.NewGuid(), CronTickerId = cron.Id, DefinitionRevision = cron.DefinitionRevision,
            ExecutionTime = clock.UtcNow.AddMinutes(minutes)
        };
        await p.InsertCronTickerOccurrences([Item(first, 1), Item(second, 2)]);
        (await p.GetEarliestAvailableCronOccurrence([second.Id])).CronTickerId.ShouldBe(second.Id);
    }

    [Test]
    public async Task InvalidBoundaries()
    {
        await using var store = await Embedded();
        Should.Throw<ArgumentException>(() => Node(store, new(), partition: " "));
        Should.Throw<ArgumentOutOfRangeException>(() => Node(store, new(), epoch: 0));
        Should.Throw<InvalidOperationException>(() => new ServiceCollection().UseSableTickerStore(store));
        var p = Node(store, new());
        await Should.ThrowAsync<InvalidOperationException>(() =>
            p.GetReconciliationActivationStateAsync(new ReconciliationActivationScope("other")));
        await Should.ThrowAsync<InvalidOperationException>(() => p.CommitReconciliationActivationEpochAsync(1));
        await Activate(p);
        var bad = Job(new());
        bad.ExecutionTime = DateTime.SpecifyKind(bad.ExecutionTime!.Value, DateTimeKind.Local);
        await Should.ThrowAsync<ArgumentException>(() => p.AddTimeTickers([bad]));
        bad.ExecutionTime = DateTime.UtcNow;
        bad.ChainRootId = Guid.NewGuid();
        await Should.ThrowAsync<NotSupportedException>(() => p.AddTimeTickers([bad]));
        await Should.ThrowAsync<OperationCanceledException>(() => p.AddTimeTickers([Job(new())], new CancellationToken(true)));
        (await p.GetTimeTickers(x => true)).ShouldBeEmpty();
    }

    [Test]
    public async Task StartupRepairsSingletonGraphs()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var p = Node(store, clock);
        await Activate(p);
        var job = Job(clock);
        await p.AddTimeTickers([job]);
        await using (var s = await store.LightweightSessionAsync())
        {
            var row = (await s.Query<TickerRow>().ToListAsync()).Single();
            row.Payload.ShouldBe(job.Request);
            var metadata = JsonNode.Parse(row.Metadata)!.AsObject();
            metadata.ContainsKey("Request").ShouldBeFalse();
            metadata.Remove("ChainRootId").ShouldBeTrue();
            row.Metadata = System.Text.Encoding.UTF8.GetBytes(metadata.ToJsonString());
            s.UpdateExpectedVersion(row, row.Version);
            await s.SaveChangesAsync();
        }
        (await p.RepairTimeTickerChainsAsync()).RepairedRows.ShouldBe(1);
        (await p.GetTimeTickerById(job.Id)).ChainRootId.ShouldBe(job.Id);
        (await p.RepairTimeTickerChainsAsync()).UnchangedRows.ShouldBe(1);
    }

    [Test]
    public async Task CronEditIsFencedAndRetiresObsoleteSlots()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var p = Node(store, clock);
        await Activate(p);
        var cron = new CronTickerEntity { Id = Guid.NewGuid(), Function = "cron", Expression = "* * * * *" };
        await p.InsertCronTickers([cron]);
        var ctx = new InternalManagerContext(cron.Id) { DefinitionRevision = cron.DefinitionRevision };
        var item = (await p.QueueCronTickerOccurrences((clock.UtcNow, [ctx])).ToListAsync()).Single();
        await Should.ThrowAsync<InvalidOperationException>(() => p.UpdateCronTickers([cron]));
        await p.ReleaseAcquiredCronTickerOccurrences([item.Id]);
        (await p.UpdateCronTickers([cron])).ShouldBe(1);
        (await p.GetAllCronTickerOccurrences(x => true)).ShouldBeEmpty();
        (await p.QueueCronTickerOccurrences((clock.UtcNow, [ctx])).ToListAsync()).ShouldBeEmpty();
        ctx.DefinitionRevision = (await p.GetCronTickerById(cron.Id)).DefinitionRevision;
        (await p.QueueCronTickerOccurrences((clock.UtcNow, [ctx])).ToListAsync()).Count.ShouldBe(1);
    }

    [Test]
    public async Task CronStalePolicyAndRenewal()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var p = Node(store, clock);
        await Activate(p);
        var cron = new CronTickerEntity { Id = Guid.NewGuid(), Function = "cron", Expression = "* * * * *", OnStale = StaleAction.Cancel };
        await p.InsertCronTickers([cron]);
        var item = new Occurrence { Id = Guid.NewGuid(), CronTickerId = cron.Id, DefinitionRevision = cron.DefinitionRevision,
            ExecutionTime = clock.UtcNow, RequestOverride = [55] };
        await p.InsertCronTickerOccurrences([item]);
        var owned = (await p.AcquireImmediateCronOccurrencesAsync([item.Id])).Single();
        (await p.GetCronTickerOccurrenceRequest(owned.Id)).ShouldBe(new byte[] { 55 });
        var lease = new AcquisitionLease(owned.Id, owned.AcquisitionToken);
        (await p.TransitionQueuedCronOccurrencesToInProgressAsync([lease])).Single().ShouldBe(item.Id);
        (await p.RenewCronTickerOccurrenceLeases([lease], clock.UtcNow.AddMinutes(1))).ShouldBe(1);
        clock.UtcNow = clock.UtcNow.AddMinutes(2);
        (await p.RecoverStaleTickers(2)).CancelledCronOccurrences.ShouldBe(1);
        (await p.GetAllCronTickerOccurrences(x => true)).Single().Status.ShouldBe(TickerStatus.Cancelled);
    }

    [Test]
    public async Task CandidateMustMatchLatestRevision()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var p = Node(store, clock);
        await Activate(p);
        var job = Job(clock);
        await p.AddTimeTickers([job]);
        var old = (await p.GetEarliestTimeTickers()).Single();
        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        job.Request = [42];
        await p.UpdateTimeTickers([job]);
        (await p.QueueTimeTickers([old]).ToListAsync()).ShouldBeEmpty();
        (await p.QueueTimedOutTimeTickers().ToListAsync()).Single().Request.ShouldBe(job.Request);
    }
}
