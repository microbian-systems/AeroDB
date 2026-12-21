using System.Text.Json.Nodes;
using static AeroDB.TickerQ.TickerMapping;

namespace AeroDB.TickerQ;

public sealed partial class SableTickerProvider
{
    private async Task InsertChildren(IDocumentSession s, TimeTickerEntity root, HashSet<string> keys, CancellationToken ct)
    {
        var parents = new Queue<TimeTickerEntity>();
        parents.Enqueue(root);
        while (parents.TryDequeue(out var parent))
        foreach (var child in parent.Children ?? [])
        {
            ct.ThrowIfCancellationRequested();
            CheckPartition(child.ApplicationNamespaceKey);
            if (child.RunCondition is RunCondition.InProgress or >= RunCondition.GroupOnSuccess ||
                child.DeleteBehavior != ChainDeleteBehavior.Cascade || !string.IsNullOrWhiteSpace(child.SchedulePolicyName))
                throw new NotSupportedException("Only dependent steps following terminal parent status are supported.");
            var key = Key(Time, child.Id);
            if (!keys.Add(key) || await Find(s, key, ct) != null)
                throw new ArgumentException("Duplicate or cyclic dependency.");
            s.Insert(Create(_partition, child, Now, parent.Id, root.Id));
            if (child.Children is { Count: > 0 }) parents.Enqueue(child);
        }
    }

    private async Task<IReadOnlyList<TickerRow>> Children(IQuerySession s, string key, CancellationToken ct) =>
        await s.Query<TickerRow>().Where(r => r.PartitionKey == _partition && r.Category == Time && r.RootKey == key)
            .ToListAsync(ct);

    private async Task<TimeTickerEntity> Hydrate(TickerRow row, CancellationToken ct)
    {
        var root = Read<TimeTickerEntity>(row, _partition);
        if (!row.HasChildren || row.RootKey.Length != 0) return root;
        await using var s = await _store.QuerySessionAsync(ct);
        var rows = await Children(s, row.JobKey, ct);
        Attach(root, rows);
        return root;
    }

    private void Attach(TimeTickerEntity root, IReadOnlyList<TickerRow> rows)
    {
        if (rows.Count == 0) throw new InvalidDataException("Missing chain steps.");
        var nodes = rows.Select(r => Read<TimeTickerEntity>(r, _partition)).ToDictionary(x => x.Id);
        nodes.Add(root.Id, root);
        foreach (var node in nodes.Values)
        {
            if (node == root) continue;
            if (node.ParentId is not Guid parent || !nodes.TryGetValue(parent, out var owner) || node.ChainRootId != root.Id)
                throw new InvalidDataException("Invalid chain parent.");
            owner.Children.Add(node);
        }
        var reachable = new HashSet<Guid>();
        var pending = new Queue<TimeTickerEntity>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var current))
        {
            if (!reachable.Add(current.Id)) throw new InvalidDataException("Cyclic chain.");
            foreach (var child in current.Children) pending.Enqueue(child);
        }
        if (reachable.Count != nodes.Count) throw new InvalidDataException("Disconnected chain.");
    }

    private Task<bool> ApplyChild(InternalFunctionContext context, CancellationToken ct) => OnConflict(async () =>
    {
        if (context.ChainRootId is not Guid rootId || context.ChainGeneration is not Guid generation ||
            context.AcquisitionToken != generation || context.Status != TickerStatus.InProgress && !Terminal(context.Status))
            return false;
        await using var s = await _store.LightweightSessionAsync(ct);
        await Fence(s, ct);
        var root = await Find(s, Key(Time, rootId), ct);
        var child = await Find(s, Key(Time, context.TickerId), ct);
        if (root == null || !root.HasChildren || root.RootKey != "" || child?.RootKey != root.JobKey ||
            !Held(root, State(root), new(rootId, generation), Now) || Terminal((TickerStatus)child.JobStatus))
            return false;
        var state = State(child);
        if (state["ParentId"]?.GetValue<Guid>() is not Guid parentId || parentId != context.ParentId) return false;
        var parent = parentId == rootId ? root : await Find(s, Key(Time, parentId), ct);
        if (parent == null || !Terminal((TickerStatus)parent.JobStatus)) return false;
        var status = (TickerStatus)parent.JobStatus;
        var condition = Read<TimeTickerEntity>(child, _partition).RunCondition;
        var run = condition switch
        {
            RunCondition.OnSuccess => status is TickerStatus.Done or TickerStatus.DueDone,
            RunCondition.OnFailure => status == TickerStatus.Failed,
            RunCondition.OnCancelled => status == TickerStatus.Cancelled,
            RunCondition.OnFailureOrCancelled => status is TickerStatus.Failed or TickerStatus.Cancelled,
            RunCondition.OnAnyTerminalStatus => true,
            _ => status != TickerStatus.Skipped
        };
        if (context.Status == TickerStatus.InProgress && !run) return false;
        if (child.JobStatus == (int)TickerStatus.Idle && context.Status is not
            (TickerStatus.InProgress or TickerStatus.Skipped or TickerStatus.Cancelled)) return false;
        state["Status"] = (int)context.Status;
        state["ChainGeneration"] = generation;
        if (Terminal(context.Status)) state["ExecutedAt"] = context.ExecutedAt == default ? Now : context.ExecutedAt;
        state["RetryCount"] = context.RetryCount;
        state["ElapsedTime"] = context.ElapsedTime;
        Save(child, state, Now);
        s.UpdateExpectedVersion(child, child.Version);
        await s.SaveChangesAsync(ct);
        return true;
    }, ct);

    public Task<int> ReleaseChainLeaseAsync(AcquisitionLease lease, CancellationToken ct = default) =>
        FinishChain(lease, false, ct);

    private Task<int> FinishChain(AcquisitionLease lease, bool expired, CancellationToken ct) => OnConflict(async () =>
    {
        await using var s = await _store.LightweightSessionAsync(ct);
        await Fence(s, ct);
        var root = await Find(s, Key(Time, lease.TickerId), ct);
        if (root == null || !root.HasChildren || root.RootKey != "" || !Terminal((TickerStatus)root.JobStatus) ||
            lease.AcquisitionToken == null || root.LeaseTicks == 0) return 0;
        var state = State(root);
        var now = Now;
        if (state["AcquisitionToken"]?.GetValue<Guid>() != lease.AcquisitionToken ||
            (expired ? root.LeaseTicks > now.Ticks : !Held(root, state, lease, now))) return 0;
        // A lost chain must never re-execute its completed parent. Close any
        // incomplete steps explicitly so operators can inspect the interruption.
        foreach (var child in await Children(s, root.JobKey, ct))
        {
            if (Terminal((TickerStatus)child.JobStatus)) continue;
            var item = State(child);
            item["Status"] = (int)TickerStatus.Cancelled;
            item["ExecutedAt"] = now;
            Save(child, item, now);
            s.UpdateExpectedVersion(child, child.Version);
        }
        ClearLease(state);
        Save(root, state, now);
        s.UpdateExpectedVersion(root, root.Version);
        await s.SaveChangesAsync(ct);
        return 1;
    }, ct);
}
