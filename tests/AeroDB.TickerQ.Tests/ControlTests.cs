using AeroDB.Sable;
using Shouldly;
using TickerQ.Utilities.Cluster;
using TickerQ.Utilities.Entities;
using TickerQ.Utilities.Enums;
using TickerQ.Utilities.Models;
using TUnit.Core;
using Occurrence = TickerQ.Utilities.Entities.CronTickerOccurrenceEntity<TickerQ.Utilities.Entities.CronTickerEntity>;

namespace AeroDB.TickerQ.Tests;

public partial class ProviderTests
{
    [Test]
    public async Task ClusterCancellationIsScoped()
    {
        await using var store = await Embedded();
        await Commands(store, store);
    }

    private static async Task Commands(IDocumentStore first, IDocumentStore second)
    {
        var clock = new Clock();
        var owner = Node(first, clock, "executor", "control");
        var admin = Node(second, clock, "admin", "control");
        var other = Node(second, clock, "executor", "other");
        var key = TickerQClusterIdentity.NodeKey("executor");
        var node = new TickerQNodeRecord { ExecutionOwnerId = "executor", NodeKey = key, LastSeenAtUtc = clock.UtcNow };
        await owner.UpsertNodeAsync(node);
        await Should.ThrowAsync<InvalidOperationException>(() => admin.UpsertNodeAsync(node));
        (await admin.GetNodesAsync()).Single().NodeKey.ShouldBe(key);
        (await other.GetNodesAsync()).ShouldBeEmpty();
        await Activate(owner);
        await Activate(other);
        var job = Job(clock);
        await owner.AddTimeTickers([job]);
        await owner.AcquireImmediateTimeTickersAsync([job.Id]);
        var current = await admin.GetExecutionOwnershipAsync(TickerType.TimeTicker, job.Id);
        current.ShouldNotBeNull();
        var command = new TickerQControlCommand
        {
            Id = TickerQClusterIdentity.CancellationCommandId(current.Type, job.Id, current.AcquisitionToken),
            TargetNodeKey = key, TargetExecutionOwnerId = current.ExecutionOwnerId, TickerId = job.Id,
            TickerType = current.Type, AcquisitionToken = current.AcquisitionToken, RequestedAtUtc = clock.UtcNow,
            ExpiresAtUtc = clock.UtcNow.AddMinutes(5)
        };
        (await other.RequestCancellationAsync(command)).ShouldBeFalse();
        (await admin.RequestCancellationAsync(command)).ShouldBeTrue();
        (await admin.RequestCancellationAsync(command)).ShouldBeTrue();
        (await owner.GetPendingCommandsAsync("executor", 5)).Single().Id.ShouldBe(command.Id);
        (await admin.GetPendingCommandsAsync("executor", 5)).ShouldBeEmpty();
        (await admin.CompleteCommandAsync(command.Id, TickerQControlCommandStatus.Completed, "invalid", clock.UtcNow)).ShouldBeFalse();
        (await owner.CompleteCommandAsync(command.Id, TickerQControlCommandStatus.Completed, "cancelled", clock.UtcNow)).ShouldBeTrue();
        (await owner.GetPendingCommandsAsync("executor", 5)).ShouldBeEmpty();
        await owner.ReleaseAcquiredTimeTickers([job.Id]);
        await owner.AcquireImmediateTimeTickersAsync([job.Id]);
        (await admin.RequestCancellationAsync(command)).ShouldBeFalse();
        await admin.PruneClusterControlAsync(clock.UtcNow.AddDays(1), clock.UtcNow.AddDays(1));
        (await owner.GetNodesAsync()).ShouldBeEmpty();
        (await owner.GetTimeTickerById(job.Id)).Status.ShouldBe(TickerStatus.Queued);
    }

    [Test]
    public async Task PolicyVersionAndLatestSlot()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var p = Node(store, clock);
        await Activate(p);
        var policy = await p.CreateSchedulePolicyAsync(new() { Name = "Week Days", AllowedWeekdays = ScheduleWeekdays.MondayToFriday });
        (await p.GetSchedulePolicyByNameAsync("week   DAYS")).Id.ShouldBe(policy.Id);
        await Should.ThrowAsync<DuplicateSchedulePolicyNameException>(() => p.CreateSchedulePolicyAsync(new() { Name = "Week Days" }));
        policy.ExcludedDates.Add(new(2026, 12, 25));
        (await p.UpdateSchedulePolicyAsync(policy, 1)).Version.ShouldBe(2L);
        (await p.UpdateSchedulePolicyAsync(policy, 1)).ShouldBeNull();
        (await p.GetSchedulePolicyAsync(policy.Id)).ExcludedDates.Count.ShouldBe(1);
        var cron = new CronTickerEntity { Id = Guid.NewGuid(), Function = "cron", Expression = "* * * * *",
            SchedulePolicyName = policy.Name, CatchUpMode = CronCatchUpMode.RunLatest };
        await p.InsertCronTickers([cron]);
        (await p.DeleteSchedulePolicyAsync(policy.Id, 2)).ShouldBeFalse();
        Occurrence At(int minutes) => new() { Id = Guid.NewGuid(), CronTickerId = cron.Id,
            DefinitionRevision = cron.DefinitionRevision, ExecutionTime = clock.UtcNow.AddMinutes(minutes) };
        await p.InsertCronTickerOccurrences([At(-2), At(-4)]);
        (await p.GetLatestCronOccurrenceTimesAsync([cron.Id, Guid.NewGuid()])).Single().Value.ShouldBe(clock.UtcNow.AddMinutes(-2));
        await p.RemoveCronTickers([cron.Id]);
        (await p.DeleteSchedulePolicyAsync(policy.Id, 1)).ShouldBeFalse();
        (await p.DeleteSchedulePolicyAsync(policy.Id, 2)).ShouldBeTrue();
    }

    [Test]
    public async Task ArchiveIsolationExpiryAndSize()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var p = Node(store, clock);
        await Activate(p);
        var partition = new ReconciliationActivationScope("acme").RuntimePartition.StorageKey;
        var now = clock.UtcNow.Ticks;
        ExecutionLogArchive Log(Guid id, int version) => new()
        {
            Id = ExecutionLogArchive.StorageId(partition, id), TickerId = id, PartitionKey = partition,
            UpdatedAtUtcTicks = now + version, ExpiresAtUtcTicks = now + version + 10, Payload = [255, (byte)version]
        };
        var id = Guid.NewGuid();
        var old = Guid.NewGuid();
        await p.WriteAsync([Log(id, 3), Log(old, 1)], default);
        await p.WriteAsync([Log(id, 2)], default);
        (await p.ReadAsync(partition, id, now)).Payload.ShouldBe(new byte[] { 255, 3 });
        (await p.ReadAsync(partition, id, now + 13)).ShouldBeNull();
        await Should.ThrowAsync<ArgumentException>(() => p.ReadAsync("other", id, now));
        await p.PruneAsync(partition, now, 1, 4);
        (await p.ReadAsync(partition, old, now)).ShouldBeNull();
        (await p.ReadAsync(partition, id, now)).ShouldNotBeNull();
        await p.PruneAsync(partition, now + 13, 1, 4);
        (await p.ReadAsync(partition, id, now)).ShouldBeNull();
    }
}
