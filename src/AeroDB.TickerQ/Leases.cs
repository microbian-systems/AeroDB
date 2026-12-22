using System.Text.Json.Nodes;
using static AeroDB.TickerQ.TickerMapping;

namespace AeroDB.TickerQ;

public sealed partial class SableTickerProvider
{
    public bool SupportsLeaseBasedRecovery => true;
    public bool SupportsAcknowledgedTerminalUpdates => true;

    private static void ClearLease(JsonObject state)
    {
        state["LeaseUntil"] = state["AcquisitionToken"] = state["LockHolder"] = state["LockedAt"] = null;
    }

    private bool Held(TickerRow row, JsonObject state, AcquisitionLease lease, DateTime now) =>
        lease.AcquisitionToken is { } token && token != Guid.Empty && row.LeaseTicks > now.Ticks &&
        (row.JobStatus is (int)TickerStatus.Queued or (int)TickerStatus.InProgress ||
            row.HasChildren && Terminal((TickerStatus)row.JobStatus)) &&
        state["AcquisitionToken"]?.GetValue<Guid>() == token && state["LockHolder"]?.GetValue<string>() == _owner;

    private Task<bool> Change(string kind, Guid id, Func<TickerRow, JsonObject, DateTime, bool> change, CancellationToken ct)
        => OnConflict(() => TryChange(kind, id, change, ct), ct);

    private async Task<bool> TryChange(string kind, Guid id, Func<TickerRow, JsonObject, DateTime, bool> change, CancellationToken ct)
    {
        await using var s = await _store.LightweightSessionAsync(ct);
        await Fence(s, ct);
        var row = await Find(s, Key(kind, id), ct);
        if (row == null) return false;
        var now = Now;
        var state = State(row);
        if (!change(row, state, now)) return false;
        Save(row, state, now);
        s.UpdateExpectedVersion(row, row.Version);
        await s.SaveChangesAsync(ct);
        return true;
    }

    private async Task<Guid[]> Start(string kind, IReadOnlyCollection<AcquisitionLease> leases, CancellationToken ct)
    {
        var winners = new List<Guid>();
        foreach (var lease in leases)
        {
            if (await Change(kind, lease.TickerId, (row, state, now) =>
            {
                if (row.JobStatus != (int)TickerStatus.Queued || !Held(row, state, lease, now)) return false;
                state["Status"] = (int)TickerStatus.InProgress;
                state["LeaseUntil"] = now.Add(_lease);
                return true;
            }, ct)) winners.Add(lease.TickerId);
        }
        return winners.ToArray();
    }

    public Task<Guid[]> TransitionQueuedTimeTickersToInProgressAsync(IReadOnlyCollection<AcquisitionLease> leases, CancellationToken ct = default)
        => Start(Time, leases, ct);
    public Task<Guid[]> TransitionQueuedCronOccurrencesToInProgressAsync(IReadOnlyCollection<AcquisitionLease> leases, CancellationToken ct = default)
        => Start(Occ, leases, ct);

    private async Task<int> Renew(string kind, IReadOnlyCollection<AcquisitionLease> leases, DateTime until, CancellationToken ct)
    {
        Utc(until);
        var count = 0;
        foreach (var lease in leases.Distinct())
        {
            if (await Change(kind, lease.TickerId, (row, state, now) =>
            {
                if (until <= now || !Held(row, state, lease, now)) return false;
                if (row.LeaseTicks < until.Ticks) state["LeaseUntil"] = until;
                return true;
            }, ct)) count++;
        }
        return count;
    }

    public Task<int> RenewTimeTickerLeases(IReadOnlyCollection<AcquisitionLease> leases, DateTime until, CancellationToken ct = default)
        => Renew(Time, leases, until, ct);
    public Task<int> RenewCronTickerOccurrenceLeases(IReadOnlyCollection<AcquisitionLease> leases, DateTime until, CancellationToken ct = default)
        => Renew(Occ, leases, until, ct);
    public async Task<Guid[]> GetStillHeldTickerIds(IReadOnlyCollection<AcquisitionLease> timeLeases,
        IReadOnlyCollection<AcquisitionLease> cronLeases, CancellationToken ct = default)
    {
        await using var s = await _store.QuerySessionAsync(ct);
        if (!await IsActive(s, ct)) return [];
        var ids = new HashSet<Guid>();
        foreach (var (kind, leases) in new[] { (Time, timeLeases), (Occ, cronLeases) })
        foreach (var lease in leases)
        {
            var row = await Find(s, Key(kind, lease.TickerId), ct);
            if (row != null && Held(row, State(row), lease, Now)) ids.Add(lease.TickerId);
        }
        return ids.ToArray();
    }

    private async Task Release(string kind, Guid[] ids, string owner, CancellationToken ct)
    {
        foreach (var id in ids.Distinct())
            await Change(kind, id, (row, state, _) =>
            {
                if (row.JobStatus != (int)TickerStatus.Queued || state["LockHolder"]?.GetValue<string>() != owner) return false;
                ClearLease(state);
                state["Status"] = (int)TickerStatus.Idle;
                return true;
            }, ct);
    }

    private async Task ReleaseDead(string kind, string owner, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        await using var s = await _store.QuerySessionAsync(ct);
        var queued = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.Category == kind &&
            x.JobStatus == (int)TickerStatus.Queued).ToListAsync(ct);
        await Release(kind, queued.Where(r => State(r)["LockHolder"]?.GetValue<string>() == owner)
            .Select(r => State(r)["Id"]!.GetValue<Guid>()).ToArray(), owner, ct);
    }

    public Task ReleaseAcquiredTimeTickers(Guid[] ids, CancellationToken ct = default) => Release(Time, ids, _owner, ct);
    public Task ReleaseAcquiredCronTickerOccurrences(Guid[] ids, CancellationToken ct = default) => Release(Occ, ids, _owner, ct);
    public Task ReleaseDeadNodeTimeTickerResources(string instanceIdentifier, CancellationToken ct = default) => ReleaseDead(Time, instanceIdentifier, ct);
    public Task ReleaseDeadNodeOccurrenceResources(string instanceIdentifier, CancellationToken ct = default) => ReleaseDead(Occ, instanceIdentifier, ct);

    public async Task<StaleTickerRecoveryResult> RecoverStaleTickers(int maxStaleRestarts, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxStaleRestarts);
        await using var s = await _store.QuerySessionAsync(ct);
        if (!await IsActive(s, ct)) return new();
        var cutoff = Now.Ticks;
        int times = 0, crons = 0, cancelledTimes = 0, cancelledCrons = 0;
        var abandoned = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.Category == Time &&
            x.JobStatus >= (int)TickerStatus.Done && x.HasChildren == true && x.LeaseTicks > 0 && x.LeaseTicks <= cutoff)
            .Take(_batch).ToListAsync(ct);
        foreach (var row in abandoned)
        {
            var root = Read<TimeTickerEntity>(row, _partition);
            cancelledTimes += await FinishChain(new(root.Id, root.AcquisitionToken), true, ct);
        }
        foreach (var kind in new[] { Time, Occ })
        foreach (var status in new[] { (int)TickerStatus.Queued, (int)TickerStatus.InProgress })
        {
            var expired = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.Category == kind &&
                x.JobStatus == status && x.LeaseTicks > 0 && x.LeaseTicks <= cutoff).OrderBy(x => x.LeaseTicks).Take(_batch).ToListAsync(ct);
            foreach (var candidate in expired)
            {
                var observed = State(candidate);
                var id = observed["Id"]!.GetValue<Guid>();
                bool cancel = false;
                if (!await Change(kind, id, (row, state, now) =>
                {
                    if (row.Version != candidate.Version || row.Id != candidate.Id || row.LeaseTicks > now.Ticks ||
                        state["AcquisitionToken"]?.GetValue<Guid>() != observed["AcquisitionToken"]?.GetValue<Guid>()) return false;
                    var attempts = state["StaleRestartCount"]?.GetValue<int>() ?? 0;
                    var running = status == (int)TickerStatus.InProgress;
                    cancel = running && (attempts >= maxStaleRestarts || state["OnStale"]?.GetValue<int>() == (int)StaleAction.Cancel);
                    if (running && !cancel) state["StaleRestartCount"] = attempts + 1;
                    state["Status"] = (int)(cancel ? TickerStatus.Cancelled : TickerStatus.Idle);
                    ClearLease(state);
                    return true;
                }, ct)) continue;
                if (kind == Time) { if (cancel) cancelledTimes++; else times++; }
                else { if (cancel) cancelledCrons++; else crons++; }
            }
        }
        return new StaleTickerRecoveryResult
        {
            RestartedTimeTickers = times, CancelledTimeTickers = cancelledTimes,
            RestartedCronOccurrences = crons, CancelledCronOccurrences = cancelledCrons
        };
    }

    private static bool Terminal(TickerStatus status) => status is TickerStatus.Done or TickerStatus.DueDone
        or TickerStatus.Cancelled or TickerStatus.Failed or TickerStatus.Skipped;

    private Task<bool> Apply(string kind, InternalFunctionContext context, bool final, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(context.RuntimePartitionKey)) CheckPartition(context.RuntimePartitionKey);
        if (context.ResultEnvelope != null) throw new NotSupportedException("Result publication is not supported.");
        // TickerQ also sets ParentId on ordinary cron executions. It is the
        // definition ID there, not a dependency on a time job.
        if (kind == Time && context.ParentId.HasValue) return ApplyChild(context, ct);
        var fields = context.GetPropsToUpdate();
        bool tracksStatus = fields.Contains(nameof(context.Status));
        if (final && (!tracksStatus || !Terminal(context.Status))) return Task.FromResult(false);
        var lease = new AcquisitionLease(context.TickerId, context.AcquisitionToken);
        return Change(kind, context.TickerId, (row, state, now) =>
        {
            if (!Held(row, state, lease, now) || Terminal((TickerStatus)row.JobStatus)) return false;
            if (kind == Occ && context.ParentId is Guid definition && row.DefinitionKey != Key(Cron, definition)) return false;
            if (!final && tracksStatus && context.Status == TickerStatus.Idle && context.ReleaseLock)
            {
                if (row.JobStatus != (int)TickerStatus.Queued) return false;
                state["Status"] = (int)TickerStatus.Idle;
                ClearLease(state);
                return true;
            }
            if (tracksStatus)
            {
                if (!Terminal(context.Status) && context.Status != TickerStatus.InProgress) return false;
                state["Status"] = (int)context.Status;
                if (Terminal(context.Status) && !row.HasChildren) ClearLease(state);
            }
            if (fields.Contains(nameof(context.RetryCount))) state["RetryCount"] = context.RetryCount;
            if (fields.Contains(nameof(context.ElapsedTime))) state["ElapsedTime"] = context.ElapsedTime;
            if (fields.Contains(nameof(context.ExecutedAt))) state["ExecutedAt"] = context.ExecutedAt;
            if (fields.Contains(nameof(context.ExceptionDetails))) state["ExceptionMessage"] = context.ExceptionDetails;
            return true;
        }, ct);
    }

    public Task<bool> CommitTerminalTickerAsync(InternalFunctionContext context, CancellationToken ct = default)
        => Apply(context.Type == TickerType.TimeTicker ? Time : Occ, context, true, ct);
    public async Task<int> UpdateTimeTicker(InternalFunctionContext context, CancellationToken ct = default)
        => await Apply(Time, context, false, ct) ? 1 : 0;
    public async Task UpdateCronTickerOccurrence(InternalFunctionContext context, CancellationToken ct = default)
    {
        if (!await Apply(Occ, context, false, ct) && !(context.ReleaseLock && context.Status == TickerStatus.Idle))
            throw new InvalidOperationException("Lost cron lease.");
    }
    private async Task UpdateBatch(string kind, Guid[] ids, InternalFunctionContext context, CancellationToken ct)
    {
        if (ids.Length == 0) return;
        if (ids.Length != 1 || ids[0] != context.TickerId || !await Apply(kind, context, false, ct))
            throw new InvalidOperationException("Each update requires its own acquisition token.");
    }
    public Task UpdateTimeTickersWithUnifiedContext(Guid[] ids, InternalFunctionContext context, CancellationToken ct = default)
        => UpdateBatch(Time, ids, context, ct);
    public Task UpdateCronTickerOccurrencesWithUnifiedContext(Guid[] ids, InternalFunctionContext context, CancellationToken ct = default)
        => UpdateBatch(Occ, ids, context, ct);
}
