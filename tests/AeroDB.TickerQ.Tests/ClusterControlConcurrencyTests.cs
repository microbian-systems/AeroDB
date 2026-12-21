using System.Text;
using System.Text.Json.Nodes;
using AeroDB.Sable;
using Shouldly;
using TickerQ.Utilities;
using TickerQ.Utilities.Cluster;
using TickerQ.Utilities.Entities;
using TickerQ.Utilities.Enums;
using TickerQ.Utilities.Models;
using TUnit.Core;

namespace AeroDB.TickerQ.Tests;

public partial class ProviderTests
{
    private sealed class PauseFirstTickerRowDeletion : DocumentSessionListenerBase
    {
        private readonly TaskCompletionSource _snapshotObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public Task WaitForSnapshotAsync() => _snapshotObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public void Continue() => _continue.TrySetResult();

        public override async Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken ct)
        {
            if (Volatile.Read(ref _armed) == 0 ||
                !session.PendingChanges.DeletionsFor<TickerRow>().Any() ||
                Interlocked.Exchange(ref _armed, 0) == 0)
                return;

            _snapshotObserved.TrySetResult();
            await _continue.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    [Test]
    public async Task ChainChildOwnershipUsesCurrentRootGenerationForCancellation()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var owner = Node(store, clock, "executor", "cluster-chain");
        var observer = Node(store, clock, "observer", "cluster-chain");
        await Activate(owner);

        var root = Chain(Guid.NewGuid());
        root.ExecutionTime = clock.UtcNow;
        var child = root.Children.Single();
        await owner.AddTimeTickers([root]);
        var acquired = (await owner.AcquireImmediateTimeTickersAsync([root.Id])).Single();
        var lease = new AcquisitionLease(root.Id, acquired.AcquisitionToken);
        (await owner.TransitionQueuedTimeTickersToInProgressAsync([lease])).Single().ShouldBe(root.Id);
        var rootDone = Finish(lease);
        rootDone.RetainsChainLease = true;
        rootDone.SetProperty(x => x.ExecutedAt, clock.UtcNow);
        (await owner.CommitTerminalTickerAsync(rootDone)).ShouldBeTrue();

        var childRunning = new InternalFunctionContext
        {
            Type = TickerType.TimeTicker,
            TickerId = child.Id,
            ParentId = root.Id,
            ChainRootId = root.Id,
            ChainGeneration = acquired.ChainGeneration,
            AcquisitionToken = acquired.AcquisitionToken
        };
        childRunning.SetProperty(x => x.Status, TickerStatus.InProgress);
        (await owner.UpdateTimeTicker(childRunning)).ShouldBe(1);

        var current = await observer.GetExecutionOwnershipAsync(TickerType.TimeTicker, child.Id);
        current.ShouldNotBeNull();
        current.TickerId.ShouldBe(child.Id);
        current.Status.ShouldBe(TickerStatus.InProgress);
        current.ExecutionOwnerId.ShouldBe("executor");
        current.AcquisitionToken.ShouldBe(acquired.AcquisitionToken);

        var command = new TickerQControlCommand
        {
            Id = TickerQClusterIdentity.CancellationCommandId(current.Type, current.TickerId, current.AcquisitionToken),
            TargetNodeKey = TickerQClusterIdentity.NodeKey(current.ExecutionOwnerId),
            TargetExecutionOwnerId = current.ExecutionOwnerId,
            TickerId = current.TickerId,
            TickerType = current.Type,
            AcquisitionToken = current.AcquisitionToken,
            RequestedAtUtc = clock.UtcNow,
            ExpiresAtUtc = clock.UtcNow.AddMinutes(5)
        };
        (await observer.RequestCancellationAsync(command)).ShouldBeTrue();
        (await owner.GetPendingCommandsAsync("executor", 1)).Single().Id.ShouldBe(command.Id);
    }

    [Test]
    public async Task ConcurrentHeartbeatAndPruneKeepsTheRefreshedNode()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var owner = Node(store, clock, "heartbeat", "cluster-prune");
        var pruner = Node(store, clock, "pruner", "cluster-prune");
        await Activate(owner);
        var nodeKey = TickerQClusterIdentity.NodeKey("heartbeat");

        await owner.UpsertNodeAsync(new()
        {
            ExecutionOwnerId = "heartbeat",
            NodeKey = nodeKey,
            LastSeenAtUtc = clock.UtcNow.AddMinutes(-1)
        });

        for (var attempt = 0; attempt < 8; attempt++)
        {
            clock.UtcNow = clock.UtcNow.AddMinutes(2);
            var refreshedAt = clock.UtcNow;
            await Task.WhenAll(
                owner.UpsertNodeAsync(new()
                {
                    ExecutionOwnerId = "heartbeat",
                    NodeKey = nodeKey,
                    LastSeenAtUtc = refreshedAt
                }),
                pruner.PruneClusterControlAsync(refreshedAt.AddSeconds(-1), refreshedAt.AddDays(-1)));

            var current = (await owner.GetNodesAsync()).Single();
            current.NodeKey.ShouldBe(nodeKey);
            current.LastSeenAtUtc.ShouldBe(refreshedAt);
        }
    }

    private static async Task StaleNodePruneDoesNotDeleteHeartbeatRefreshedAfterCandidateScan(IDocumentStore store, IDocumentStore other, PauseFirstTickerRowDeletion listener)
    {
        var clock = new Clock();
        var owner = Node(store, clock, "heartbeat", "node-stale-snapshot");
        var refresher = Node(other, clock, "heartbeat", "node-stale-snapshot");
        var pruner = Node(store, clock, "pruner", "node-stale-snapshot");
        await Activate(owner);
        var key = TickerQClusterIdentity.NodeKey("heartbeat");
        await owner.UpsertNodeAsync(new()
        {
            ExecutionOwnerId = "heartbeat",
            NodeKey = key,
            LastSeenAtUtc = clock.UtcNow.AddMinutes(-1)
        });

        listener.Arm();
        var pruning = pruner.PruneClusterControlAsync(clock.UtcNow, clock.UtcNow.AddDays(-1));
        await listener.WaitForSnapshotAsync();
        var refreshedAt = clock.UtcNow.AddSeconds(1);
        await refresher.UpsertNodeAsync(new()
        {
            ExecutionOwnerId = "heartbeat",
            NodeKey = key,
            LastSeenAtUtc = refreshedAt
        });
        listener.Continue();
        await pruning;

        var current = (await owner.GetNodesAsync()).Single();
        current.NodeKey.ShouldBe(key);
        current.LastSeenAtUtc.ShouldBe(refreshedAt);
    }

    private static async Task StaleLogPruneDoesNotDeleteArchiveRefreshedAfterCandidateScan(IDocumentStore store, IDocumentStore other, PauseFirstTickerRowDeletion listener)
    {
        var clock = new Clock();
        const string scope = "log-stale-snapshot";
        var partition = new ReconciliationActivationScope(scope).RuntimePartition.StorageKey;
        var writer = Node(store, clock, "writer", scope);
        var refresher = Node(other, clock, "refresher", scope);
        var pruner = Node(store, clock, "pruner", scope);
        await Activate(writer);
        var tickerId = Guid.NewGuid();
        var old = Archive(partition, tickerId, clock.UtcNow.AddSeconds(-2), clock.UtcNow.AddSeconds(-1), [1]);
        await writer.WriteAsync([old]);

        listener.Arm();
        var pruning = pruner.PruneAsync(partition, clock.UtcNow.Ticks, 5, 5);
        await listener.WaitForSnapshotAsync();
        var refreshed = Archive(partition, tickerId, clock.UtcNow.AddSeconds(1), clock.UtcNow.AddMinutes(1), [2]);
        await refresher.WriteAsync([refreshed]);
        listener.Continue();
        await pruning;

        var current = await writer.ReadAsync(partition, tickerId, clock.UtcNow.Ticks);
        current.ShouldNotBeNull();
        current.UpdatedAtUtcTicks.ShouldBe(refreshed.UpdatedAtUtcTicks);
        current.Payload.ShouldBe(new byte[] { 2 });
    }

    private static async Task RetentionKeepsTheEntireChainWhenAChildGetsALeaseAfterCandidateScan(IDocumentStore store, IDocumentStore other, PauseFirstTickerRowDeletion listener)
    {
        var clock = new Clock();
        const string partition = "retention-stale-snapshot";
        var owner = Node(store, clock, "owner", partition);
        await Activate(owner);
        var root = Chain(Guid.NewGuid());
        root.ExecutionTime = clock.UtcNow;
        var child = root.Children.Single();
        await owner.AddTimeTickers([root]);
        var acquired = (await owner.AcquireImmediateTimeTickersAsync([root.Id])).Single();
        var lease = new AcquisitionLease(root.Id, acquired.AcquisitionToken);
        (await owner.TransitionQueuedTimeTickersToInProgressAsync([lease])).Single().ShouldBe(root.Id);
        var rootDone = Finish(lease);
        rootDone.RetainsChainLease = true;
        rootDone.SetProperty(x => x.ExecutedAt, clock.UtcNow);
        (await owner.CommitTerminalTickerAsync(rootDone)).ShouldBeTrue();
        var childContext = new InternalFunctionContext
        {
            Type = TickerType.TimeTicker,
            TickerId = child.Id,
            ParentId = root.Id,
            ChainRootId = root.Id,
            ChainGeneration = acquired.ChainGeneration,
            AcquisitionToken = acquired.AcquisitionToken
        };
        childContext.SetProperty(x => x.Status, TickerStatus.InProgress);
        (await owner.UpdateTimeTicker(childContext)).ShouldBe(1);
        childContext.SetProperty(x => x.Status, TickerStatus.Done);
        childContext.SetProperty(x => x.ExecutedAt, clock.UtcNow);
        (await owner.CommitTerminalTickerAsync(childContext)).ShouldBeTrue();
        (await owner.ReleaseChainLeaseAsync(lease)).ShouldBe(1);

        listener.Arm();
        var retention = owner.DeleteEligibleTimeTickerChainsAsync(
            new RetentionCutoffs(clock.UtcNow.AddTicks(1), null, null, null), 4, default);
        await listener.WaitForSnapshotAsync();
        await GrantSyntheticChildLeaseAsync(other, new ReconciliationActivationScope(partition).RuntimePartition.StorageKey, child.Id, clock.UtcNow.AddMinutes(1));
        listener.Continue();
        var result = await retention;

        result.Deleted.ShouldBe(0);
        (await owner.GetTimeTickerById(root.Id)).ShouldNotBeNull();
        (await owner.GetTimeTickerById(child.Id)).ShouldNotBeNull();
    }

    private static ExecutionLogArchive Archive(string partition, Guid tickerId, DateTime updated, DateTime expires, byte[] payload) => new()
    {
        Id = ExecutionLogArchive.StorageId(partition, tickerId),
        PartitionKey = partition,
        TickerId = tickerId,
        UpdatedAtUtcTicks = updated.Ticks,
        ExpiresAtUtcTicks = expires.Ticks,
        Payload = payload
    };

    private static async Task GrantSyntheticChildLeaseAsync(IDocumentStore store, string partition, Guid childId, DateTime until)
    {
        await using var session = await store.LightweightSessionAsync();
        var childKey = "time_" + childId.ToString("N");
        var child = (await session.Query<TickerRow>().Where(row =>
            row.PartitionKey == partition && row.JobKey == childKey).ToListAsync()).Single();
        var state = JsonNode.Parse(child.Metadata)!.AsObject();
        state["AcquisitionToken"] = JsonValue.Create(Guid.NewGuid());
        state["LockHolder"] = JsonValue.Create("racing-worker");
        state["LeaseUntil"] = JsonValue.Create(until);
        child.LeaseTicks = until.Ticks;
        child.Metadata = Encoding.UTF8.GetBytes(state.ToJsonString());
        session.UpdateExpectedVersion(child, child.Version);
        await session.SaveChangesAsync();
    }
}
