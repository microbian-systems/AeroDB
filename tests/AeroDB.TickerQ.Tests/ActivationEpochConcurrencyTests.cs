using System.Text.Json.Nodes;
using AeroDB.Sable;
using Shouldly;
using TickerQ.Utilities;
using TickerQ.Utilities.Enums;
using TickerQ.Utilities.Models;
using TickerQ.Utilities.Interfaces;
using TUnit.Core;

namespace AeroDB.TickerQ.Tests;

public partial class ProviderTests
{
    [Test]
    public async Task NewNodeCanReadThePreviousEpochBeforeBeginningUpgrade()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        await Activate(Node(store, clock));
        var next = Node(store, clock, epoch: 2);
        (await next.GetReconciliationActivationStateAsync()).Epoch.ShouldBe(1);
        (await next.BeginReconciliationActivationEpochAsync(2)).Epoch.ShouldBe(2);
    }

    [Test]
    public async Task ConcurrentBeginsConvergeOnOneActivatingEpoch()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var first = Node(store, clock, "first", "epoch-race");
        var second = Node(store, clock, "second", "epoch-race");

        var states = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(index => (index % 2 == 0 ? first : second).BeginReconciliationActivationEpochAsync(1)));

        states.ShouldAllBe(state => state.Epoch == 1 && state.Phase == ActivationEpochPhase.Activating);
        var current = await first.GetReconciliationActivationStateAsync();
        current.Epoch.ShouldBe(1);
        current.Phase.ShouldBe(ActivationEpochPhase.Activating);
    }

    [Test]
    public async Task ConcurrentCheckpointAndCommitConvergeWithoutReplayingAnActiveEpoch()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var first = Node(store, clock, "first", "epoch-commit-race");
        var second = Node(store, clock, "second", "epoch-commit-race");
        await first.BeginReconciliationActivationEpochAsync(1);

        await Task.WhenAll(
            first.AdvanceReconciliationCheckpointAsync(1, "page-2"),
            second.AdvanceReconciliationCheckpointAsync(1, "page-2"));
        await Task.WhenAll(
            first.CommitReconciliationActivationEpochAsync(1),
            second.CommitReconciliationActivationEpochAsync(1));

        var current = await first.GetReconciliationActivationStateAsync();
        current.Epoch.ShouldBe(1);
        current.Phase.ShouldBe(ActivationEpochPhase.Activated);
        current.Checkpoint.ShouldBe("page-2");
        (await second.AdvanceReconciliationCheckpointAsync(1, "page-3")).Checkpoint.ShouldBe("page-2");
    }

    [Test]
    public async Task OlderEpochOperationsReturnTheCurrentHigherEpochWithoutMutation()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var current = Node(store, clock, "current", "higher-epoch", epoch: 2);
        await current.BeginReconciliationActivationEpochAsync(2);
        await current.AdvanceReconciliationCheckpointAsync(2, "page-9");
        await current.CommitReconciliationActivationEpochAsync(2);
        var older = Node(store, clock, "older", "higher-epoch", epoch: 1);

        var advance = await older.AdvanceReconciliationCheckpointAsync(1, "old-page");
        var commit = await older.CommitReconciliationActivationEpochAsync(1);

        advance.Epoch.ShouldBe(2);
        commit.Epoch.ShouldBe(2);
        commit.Phase.ShouldBe(ActivationEpochPhase.Activated);
        (await current.GetReconciliationActivationStateAsync()).Checkpoint.ShouldBe("page-9");
        await Should.ThrowAsync<InvalidOperationException>(() => older.AddTimeTickers([Job(clock)]));
    }

    [Test]
    public async Task CheckpointsAreOpaqueAndOnlyAdvanceDuringActivation()
    {
        await using var store = await Embedded();
        var node = Node(store, new Clock());
        (await node.AdvanceReconciliationCheckpointAsync(1, "before")).ShouldBe(ActivationEpochState.PreEpoch);
        await node.BeginReconciliationActivationEpochAsync(1);
        await Should.ThrowAsync<ArgumentException>(() => node.AdvanceReconciliationCheckpointAsync(1, " "));
        await node.AdvanceReconciliationCheckpointAsync(1, "phase-z");
        (await node.AdvanceReconciliationCheckpointAsync(1, "phase-a")).Checkpoint.ShouldBe("phase-a");
        (await node.CommitReconciliationActivationEpochAsync(1)).Checkpoint.ShouldBe("phase-a");
    }

    [Test]
    public void AmbiguousOrAcknowledgedWritesNeverQualifyForRetry()
    {
        var version = new ConcurrencyException(typeof(TickerEpoch), 1L, 1, 2);
        ConcurrencyException.IsWriteConflict(version).ShouldBeTrue();
        ConcurrencyException.IsWriteConflict(new CommitOutcomeUnknownException(version)).ShouldBeFalse();
        ConcurrencyException.IsWriteConflict(new PostCommitCallbackException(version)).ShouldBeFalse();
        ConcurrencyException.IsWriteConflict(new InvalidOperationException("already contains", new TimeoutException())).ShouldBeFalse();
    }

    [Test]
    public async Task ConcurrentChainRepairsConvergeOnOneRepairedRoot()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var first = Node(store, clock, "first", "repair-race");
        var second = Node(store, clock, "second", "repair-race");
        await Activate(first);
        var job = Job(clock);
        await first.AddTimeTickers([job]);
        await using (var session = await store.LightweightSessionAsync())
        {
            var row = (await session.Query<TickerRow>().ToListAsync()).Single();
            var metadata = JsonNode.Parse(row.Metadata)!.AsObject();
            metadata.Remove("ChainRootId").ShouldBeTrue();
            row.Metadata = System.Text.Encoding.UTF8.GetBytes(metadata.ToJsonString());
            session.UpdateExpectedVersion(row, row.Version);
            await session.SaveChangesAsync();
        }

        var repairs = await Task.WhenAll(first.RepairTimeTickerChainsAsync(), second.RepairTimeTickerChainsAsync());

        repairs.Sum(result => result.RepairedRows).ShouldBe(1);
        (await first.GetTimeTickerById(job.Id)).ChainRootId.ShouldBe(job.Id);
    }
}
