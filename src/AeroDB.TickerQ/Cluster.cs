using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using FluentValidation;
using static AeroDB.TickerQ.TickerMapping;

namespace AeroDB.TickerQ;

[JsonSerializable(typeof(TickerQNodeRecord))]
[JsonSerializable(typeof(TickerQControlCommand))]
[JsonSerializable(typeof(SchedulePolicy))]
internal partial class ControlJson : JsonSerializerContext;

public sealed partial class SableTickerProvider
{
    public bool SupportsClusterControl => true;
    private TickerRow Record(string category, string key) => new()
    {
        Category = category, PartitionKey = _partition, JobKey = key, SlotKey = key
    };

    private static void Persist<T>(IDocumentSession session, TickerRow row, T value, JsonTypeInfo<T> type, bool insert)
    {
        row.Metadata = JsonSerializer.SerializeToUtf8Bytes(value, type);
        Rules.ValidateAndThrow(row);
        if (insert) session.Insert(row);
        else session.UpdateExpectedVersion(row, row.Version);
    }

    private static T ReadControl<T>(TickerRow row, JsonTypeInfo<T> type) =>
        JsonSerializer.Deserialize(row.Metadata, type) ?? throw new InvalidDataException("Missing operational record.");

    public Task UpsertNodeAsync(TickerQNodeRecord node, CancellationToken ct = default) => OnConflict(async () =>
    {
        if (node.ExecutionOwnerId != _owner || node.NodeKey != TickerQClusterIdentity.NodeKey(_owner))
            throw new InvalidOperationException("A worker can only publish its own heartbeat.");
        Utc(node.LastSeenAtUtc);
        // TickerQ sends the first heartbeat before activation. A heartbeat
        // confers no right to claim work and never changes a job lease.
        await using var s = await _store.LightweightSessionAsync(ct);
        if (await Epoch(s, ct) is { } epoch)
            s.FenceExpectedVersion<TickerEpoch>(epoch.Id, epoch.Version);
        var key = "node_" + node.NodeKey;
        var prior = await Find(s, key, ct);
        if (prior != null && prior.DueTicks > node.LastSeenAtUtc.Ticks) return true;
        var row = prior ?? Record("node", key);
        row.DueTicks = node.LastSeenAtUtc.Ticks;
        Persist(s, row, node, ControlJson.Default.TickerQNodeRecord, prior == null);
        await s.SaveChangesAsync(ct);
        return true;
    }, ct);

    public async Task<IReadOnlyList<TickerQNodeRecord>> GetNodesAsync(CancellationToken ct = default)
    {
        await using var s = await _store.QuerySessionAsync(ct);
        var rows = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.Category == "node")
            .OrderByDescending(x => x.DueTicks).ToListAsync(ct);
        return rows.Select(x => ReadControl(x, ControlJson.Default.TickerQNodeRecord)).ToArray();
    }

    public async Task<TickerQExecutionOwnership?> GetExecutionOwnershipAsync(TickerType type, Guid id, CancellationToken ct = default)
    {
        await using var s = await _store.QuerySessionAsync(ct);
        if (!await IsActive(s, ct) || !Enum.IsDefined(type)) return null;
        var row = await Find(s, Key(type == TickerType.TimeTicker ? Time : Occ, id), ct);
        if (row == null) return null;
        var state = State(row);
        var owner = row;
        var ownerState = state;
        Guid? token;
        if (row.RootKey.Length != 0)
        {
            var root = await Find(s, row.RootKey, ct);
            if (root == null || !root.HasChildren || root.RootKey.Length != 0)
                return null;
            owner = root;
            ownerState = State(root);
            var generation = ownerState["ChainGeneration"]?.GetValue<Guid>();
            if (generation is not Guid current || current == Guid.Empty ||
                state["ChainGeneration"]?.GetValue<Guid>() != current ||
                ownerState["AcquisitionToken"]?.GetValue<Guid>() != current ||
                owner.LeaseTicks <= Now.Ticks || string.IsNullOrWhiteSpace(ownerState["LockHolder"]?.GetValue<string>()))
                return null;
            token = current;
        }
        else
        {
            if (row.LeaseTicks <= Now.Ticks) return null;
            token = state["AcquisitionToken"]?.GetValue<Guid>();
        }
        return new()
        {
            Type = type, TickerId = id, Status = (TickerStatus)row.JobStatus,
            ExecutionOwnerId = ownerState["LockHolder"]?.GetValue<string>() ?? "",
            AcquisitionToken = token,
            ChainActive = Terminal((TickerStatus)row.JobStatus)
        };
    }

    public Task<bool> RequestCancellationAsync(TickerQControlCommand command, CancellationToken ct = default) =>
        OnConflict(async () =>
        {
            if (command.Status != TickerQControlCommandStatus.Pending || command.ExpiresAtUtc <= Now ||
                !command.AcquisitionToken.HasValue || string.IsNullOrWhiteSpace(command.TargetExecutionOwnerId) ||
                command.TargetNodeKey != TickerQClusterIdentity.NodeKey(command.TargetExecutionOwnerId) ||
                command.Id != TickerQClusterIdentity.CancellationCommandId(command.TickerType, command.TickerId, command.AcquisitionToken))
                return false;
            await using var s = await _store.LightweightSessionAsync(ct);
            await Fence(s, ct);
            var owner = await GetExecutionOwnershipAsync(command.TickerType, command.TickerId, ct);
            if (owner == null || !owner.IsCancellable || owner.AcquisitionToken != command.AcquisitionToken ||
                owner.ExecutionOwnerId != command.TargetExecutionOwnerId) return false;
            string key = Key("command", command.Id);
            if (await Find(s, key, ct) != null) return true;
            var row = Record("command", key);
            row.DefinitionKey = command.TargetNodeKey;
            row.DueTicks = command.RequestedAtUtc.Ticks;
            row.LeaseTicks = command.ExpiresAtUtc.Ticks;
            Persist(s, row, command, ControlJson.Default.TickerQControlCommand, true);
            await s.SaveChangesAsync(ct);
            return true;
        }, ct);

    public async Task<IReadOnlyList<TickerQControlCommand>> GetPendingCommandsAsync(string owner, int take, CancellationToken ct = default)
    {
        if (owner != _owner || take <= 0) return [];
        await using var s = await _store.QuerySessionAsync(ct);
        if (!await IsActive(s, ct)) return [];
        var target = TickerQClusterIdentity.NodeKey(owner);
        var rows = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.Category == "command" &&
            x.DefinitionKey == target && x.JobStatus == 0).OrderBy(x => x.DueTicks).Take(take).ToListAsync(ct);
        return rows.Select(x => ReadControl(x, ControlJson.Default.TickerQControlCommand)).ToArray();
    }

    public Task<bool> CompleteCommandAsync(Guid id, TickerQControlCommandStatus status, string outcome,
        DateTime completedAtUtc, CancellationToken ct = default) => OnConflict(async () =>
    {
        if (status is not (TickerQControlCommandStatus.Completed or TickerQControlCommandStatus.Expired)) return false;
        await using var s = await _store.LightweightSessionAsync(ct);
        await Fence(s, ct);
        var row = await Find(s, Key("command", id), ct);
        if (row == null || row.JobStatus != 0) return false;
        var cmd = ReadControl(row, ControlJson.Default.TickerQControlCommand);
        if (cmd.TargetExecutionOwnerId != _owner) return false;
        cmd.Status = status;
        cmd.CompletedAtUtc = completedAtUtc;
        cmd.Outcome = outcome;
        row.JobStatus = (int)status;
        Persist(s, row, cmd, ControlJson.Default.TickerQControlCommand, false);
        await s.SaveChangesAsync(ct);
        return true;
    }, ct);

    public Task PruneClusterControlAsync(DateTime nodesBeforeUtc, DateTime commandsBeforeUtc, CancellationToken ct = default) =>
        OnConflict(async () =>
    {
        await using var s = await _store.LightweightSessionAsync(ct);
        await Fence(s, ct);
        var nodes = nodesBeforeUtc.Ticks;
        var commands = commandsBeforeUtc.Ticks;
        var rows = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition &&
            ((x.Category == "node" && x.DueTicks < nodes) || (x.Category == "command" && x.LeaseTicks < commands)))
            .Take(_batch).ToListAsync(ct);
        foreach (var row in rows) DeleteObserved(s, row);
        if (rows.Count > 0) await s.SaveChangesAsync(ct);
        return true;
    }, ct);
}
