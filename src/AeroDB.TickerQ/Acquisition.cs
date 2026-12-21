using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using static AeroDB.TickerQ.TickerMapping;

namespace AeroDB.TickerQ;

public sealed partial class SableTickerProvider
{
    private async Task<List<TickerRow>> Idle(string kind, long until, CancellationToken ct, List<string>? definitions = null)
    {
        await using var s = await _store.QuerySessionAsync(ct);
        if (!await IsActive(s, ct)) return [];
        var query = s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.Category == kind
            && x.JobStatus == (int)TickerStatus.Idle && x.DueTicks > 0 && x.DueTicks <= until);
        if (definitions is { Count: > 0 })
            query = query.Where(x => definitions.Contains(x.DefinitionKey));
        return (await query.OrderBy(x => x.DueTicks).Take(_batch).ToListAsync(ct)).ToList();
    }

    public async Task<TimeTickerEntity[]> GetEarliestTimeTickers(CancellationToken ct = default)
    {
        var due = await Idle(Time, DateTime.MaxValue.Ticks, ct);
        return due.TakeWhile(x => x.DueTicks / TimeSpan.TicksPerSecond == due[0].DueTicks / TimeSpan.TicksPerSecond)
            .Select(x => Read<TimeTickerEntity>(x, _partition)).ToArray();
    }

    private async Task<CronTickerEntity?> Current(IQuerySession s, Occurrence item, CancellationToken ct)
    {
        var parent = await Find(s, Key(Cron, item.CronTickerId), ct);
        if (parent == null) return null;
        var definition = Read<CronTickerEntity>(parent, _partition);
        return definition.IsEnabled && !definition.IsSystemPaused && definition.RetiredAt == null && definition.DefinitionRevision == item.DefinitionRevision
            ? definition : null;
    }

    public async Task<Occurrence> GetEarliestAvailableCronOccurrence(Guid[] ids, CancellationToken ct = default)
    {
        var allowed = ids?.Distinct().Select(id => Key(Cron, id)).ToList();
        await using var s = await _store.QuerySessionAsync(ct);
        foreach (var row in await Idle(Occ, DateTime.MaxValue.Ticks, ct, allowed))
        {
            var item = Read<Occurrence>(row, _partition);
            var parent = await Current(s, item, ct);
            if (parent == null) continue;
            item.CronTicker = parent;
            return item;
        }
        return null!;
    }

    // Discovery is advisory. Only a committed optimistic update (or unique
    // occurrence insert) allows publication to the scheduler.
    private Task<TickerRow?> Acquire(string kind, Guid id, long? due, Occurrence? requested,
        bool immediate, CancellationToken ct, DateTime? updated = null) =>
        OnConflict(() => TryAcquire(kind, id, due, requested, immediate, ct, updated), ct);

    private async Task<TickerRow?> TryAcquire(string kind, Guid id, long? due, Occurrence? requested,
        bool immediate, CancellationToken ct, DateTime? updated)
    {
        await using var s = await _store.LightweightSessionAsync(ct);
        await Fence(s, ct);
        var row = await Find(s, Key(kind, id), ct);
        var inserting = row == null;
        if (requested != null)
        {
            var slot = Slot(requested.CronTickerId, requested.ExecutionTime);
            if (row != null && row.SlotKey != slot) return null;
            if (row == null)
            {
                var existing = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.SlotKey == slot)
                    .Take(1).ToListAsync(ct);
                if (existing.Count != 0) return null;
                row = Create(_partition, requested, Now);
            }
        }
        if (row == null || row.RootKey.Length != 0 || row.JobStatus != (int)TickerStatus.Idle ||
            (due.HasValue && row.DueTicks != due) || (immediate && row.DueTicks > Now.Ticks)) return null;
        var state = State(row);
        if (updated.HasValue && state["UpdatedAt"]?.GetValue<DateTime>() != updated.Value) return null;
        if (kind == Occ)
        {
            var occurrence = Read<Occurrence>(row, _partition);
            if (requested != null && requested.DefinitionRevision != occurrence.DefinitionRevision) return null;
            var definition = await Current(s, occurrence, ct);
            if (definition == null) return null;
            // Occurrence entities lack OnStale. Keep the policy of this exact
            // revision with the acquisition for recovery after a restart.
            state["OnStale"] = (int)definition.OnStale;
        }
        var now = Now;
        state["Status"] = (int)TickerStatus.Queued;
        state["LockHolder"] = _owner;
        state["LockedAt"] = now;
        var token = Guid.NewGuid();
        state["AcquisitionToken"] = token;
        if (row.HasChildren) state["ChainGeneration"] = token;
        state["LeaseUntil"] = new DateTime(Math.Max(now.Ticks, row.DueTicks), DateTimeKind.Utc).Add(_lease);
        Save(row, state, now);
        if (inserting) s.Insert(row);
        else s.UpdateExpectedVersion(row, row.Version);
        await s.SaveChangesAsync(ct);
        return row;
    }

    public async IAsyncEnumerable<TimeTickerEntity> QueueTimeTickers(TimeTickerEntity[] tickers,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var candidate in tickers)
        {
            CheckPartition(candidate.ApplicationNamespaceKey);
            if (candidate.ExecutionTime is not { } due) continue;
            var row = await Acquire(Time, candidate.Id, due.Ticks, null, false, ct, candidate.UpdatedAt);
            if (row != null) yield return await Hydrate(row, ct);
        }
    }

    private async Task<Occurrence?> QueueOccurrence(Guid id, long? due, Occurrence? candidate, bool immediate, CancellationToken ct)
    {
        var row = await Acquire(Occ, id, due, candidate, immediate, ct);
        if (row == null) return null;
        var result = Read<Occurrence>(row, _partition);
        await using var s = await _store.QuerySessionAsync(ct);
        var definition = await Current(s, result, ct);
        if (definition == null) return null;
        result.CronTicker = definition;
        return result;
    }

    public async IAsyncEnumerable<Occurrence> QueueCronTickerOccurrences((DateTime Key, InternalManagerContext[] Items) group,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        Utc(group.Key);
        foreach (var item in group.Items)
        {
            var occurrence = new Occurrence
            {
                Id = item.NextCronOccurrence?.Id ?? Guid.NewGuid(), CronTickerId = item.Id,
                DefinitionRevision = item.DefinitionRevision, ExecutionTime = group.Key
            };
            var queued = await QueueOccurrence(occurrence.Id, group.Key.Ticks, occurrence, false, ct);
            if (queued != null) yield return queued;
        }
    }

    public async Task<TimeTickerEntity[]> AcquireImmediateTimeTickersAsync(Guid[] ids, CancellationToken ct = default)
    {
        var acquired = new List<TimeTickerEntity>();
        foreach (var id in ids.Distinct())
        {
            if (acquired.Count >= _batch) break;
            var row = await Acquire(Time, id, null, null, true, ct);
            if (row != null) acquired.Add(await Hydrate(row, ct));
        }
        return acquired.ToArray();
    }

    public async Task<Occurrence[]> AcquireImmediateCronOccurrencesAsync(Guid[] ids, CancellationToken ct = default)
    {
        var acquired = new List<Occurrence>();
        foreach (var id in ids.Distinct())
        {
            if (acquired.Count >= _batch) break;
            var result = await QueueOccurrence(id, null, null, true, ct);
            if (result != null) acquired.Add(result);
        }
        return acquired.ToArray();
    }

    public async IAsyncEnumerable<TimeTickerEntity> QueueTimedOutTimeTickers([EnumeratorCancellation] CancellationToken ct = default)
    {
        var due = await Idle(Time, Now.Ticks, ct);
        await foreach (var item in QueueTimeTickers(due.Select(row => Read<TimeTickerEntity>(row, _partition)).ToArray(), ct))
            yield return item;
    }

    public async IAsyncEnumerable<Occurrence> QueueTimedOutCronTickerOccurrences([EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var row in await Idle(Occ, Now.Ticks, ct))
        {
            var candidate = Read<Occurrence>(row, _partition);
            var result = await QueueOccurrence(candidate.Id, row.DueTicks, null, true, ct);
            if (result != null) yield return result;
        }
    }
}
