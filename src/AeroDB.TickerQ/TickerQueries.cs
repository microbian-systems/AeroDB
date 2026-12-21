using System.Linq.Expressions;
using TickerQ.Utilities.Infrastructure;
using static AeroDB.TickerQ.TickerMapping;

namespace AeroDB.TickerQ;

public sealed partial class SableTickerProvider
{
    private void CheckPartition(string value)
    {
        if (value != _partition && value != TickerQRuntimePartition.LegacyGlobal.StorageKey)
            throw new ArgumentException("Foreign scheduler partition.");
    }

    private Task<int> Put<T>(T[] jobs, bool replace, CancellationToken ct) where T : class =>
        OnConflict(() => TryPut(jobs, replace, ct), ct);

    private async Task<int> TryPut<T>(T[] jobs, bool replace, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        if (jobs.Length == 0) return 0;
        await using var s = await _store.LightweightSessionAsync(ct);
        await Fence(s, ct);
        var count = 0;
        var keys = new HashSet<string>();
        var slots = new HashSet<string>();
        var referencedPolicies = new HashSet<long>();
        foreach (var job in jobs)
        {
            switch (job)
            {
                case TimeTickerEntity time: CheckPartition(time.ApplicationNamespaceKey); break;
                case CronTickerEntity cron: CheckPartition(cron.ApplicationNamespaceKey); break;
                case Occurrence occ: CheckPartition(occ.ApplicationNamespaceKey); break;
            }
            var row = Create(_partition, job, Now);
            if (!keys.Add(row.JobKey) || !slots.Add(row.SlotKey))
                throw new ArgumentException("Repeated ticker ID or schedule slot.");
            var old = await Find(s, row.JobKey, ct);
            if (replace != (old != null)) continue;
            if (row.PolicyKey.Length != 0)
                await RequirePolicyReference(s, State(row)["SchedulePolicyName"]!.GetValue<string>(), referencedPolicies, ct);
            if (job is TimeTickerEntity tree && row.HasChildren && !replace)
                await InsertChildren(s, tree, keys, ct);
            if (job is Occurrence occurrence)
            {
                if (await Current(s, occurrence, ct) == null)
                    throw new InvalidOperationException("Missing or stale cron definition.");
            }

            if (old == null) s.Insert(row);
            else
            {
                if (old.RootKey.Length != 0 || old.HasChildren || row.HasChildren)
                    throw new NotSupportedException("Replacing a dependency graph requires a separate operation.");
                if (row.Category == Time && old.JobStatus != (int)TickerStatus.Idle)
                    throw new InvalidOperationException("Only idle time jobs can be edited.");
                var state = State(row);
                state["CreatedAt"] = State(old)["CreatedAt"]?.DeepClone();
                if (row.Category == Cron)
                {
                    await ClearOccurrences(s, old.JobKey, false, ct);
                    var prior = Read<CronTickerEntity>(old, _partition);
                    state["DefinitionRevision"] = checked(prior.DefinitionRevision + 1);
                }
                row.Id = old.Id;
                row.Version = old.Version;
                Save(row, state, Now);
                s.UpdateExpectedVersion(row, old.Version);
            }
            count++;
        }
        if (count != 0) await s.SaveChangesAsync(ct);
        return count;
    }

    // Sable checks expected versions at the beginning of the save transaction.
    // A refresh between the eligibility read and that check must abort the
    // entire batch, including all related rows scheduled for deletion.
    private static void DeleteObserved(IDocumentSession session, TickerRow row)
    {
        session.UpdateExpectedVersion(row, row.Version);
        session.Delete(row);
    }

    private async Task ClearOccurrences(IDocumentSession s, string key, bool includeHistory, CancellationToken ct)
    {
        var occurrences = await s.Query<TickerRow>()
            .Where(x => x.PartitionKey == _partition && x.DefinitionKey == key).ToListAsync(ct);
        if (occurrences.Any(x => x.JobStatus is (int)TickerStatus.Queued or (int)TickerStatus.InProgress))
            throw new InvalidOperationException("Cannot change a definition with leased occurrences.");
        foreach (var occurrence in occurrences)
            if (includeHistory || occurrence.JobStatus == (int)TickerStatus.Idle)
                DeleteObserved(s, occurrence);
    }

    private Task<int> Remove(string kind, Guid[] ids, CancellationToken ct) =>
        OnConflict(() => TryRemove(kind, ids, ct), ct);

    private async Task<int> TryRemove(string kind, Guid[] ids, CancellationToken ct)
    {
        await using var s = await _store.LightweightSessionAsync(ct);
        await Fence(s, ct);
        int count = 0;
        foreach (var id in ids.Distinct())
        {
            var row = await Find(s, Key(kind, id), ct);
            if (row == null) continue;
            if (row.RootKey.Length != 0 || row.LeaseTicks != 0 || row.JobStatus is (int)TickerStatus.Queued or (int)TickerStatus.InProgress)
                throw new InvalidOperationException("Cannot remove a leased job.");
            if (kind == Time && row.HasChildren)
            {
                if (Read<TimeTickerEntity>(row, _partition).DeleteBehavior == ChainDeleteBehavior.Restrict)
                    throw new InvalidOperationException("Dependency removal is restricted.");
                foreach (var child in await Children(s, row.JobKey, ct)) DeleteObserved(s, child);
            }
            if (kind == Cron) await ClearOccurrences(s, row.JobKey, true, ct);
            DeleteObserved(s, row);
            count++;
        }
        if (count != 0) await s.SaveChangesAsync(ct);
        return count;
    }

    private async Task<T> ById<T>(string kind, Guid id, CancellationToken ct) where T : class
    {
        await using var s = await _store.QuerySessionAsync(ct);
        var row = await Find(s, Key(kind, id), ct);
        if (kind == Time && row != null) return (T)(object)await Hydrate(row, ct);
        return row == null ? null! : Read<T>(row, _partition);
    }

    private async Task<List<T>> ListRows<T>(string kind, CancellationToken ct) where T : class
    {
        await using var s = await _store.QuerySessionAsync(ct);
        var rows = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.Category == kind)
            .OrderBy(x => x.Id).ToListAsync(ct);
        var results = rows.Select(row => Read<T>(row, _partition)).ToList();
        if (kind == Occ && results.Count > 0)
        {
            var parents = (await ListRows<CronTickerEntity>(Cron, ct)).ToDictionary(c => c.Id);
            foreach (var item in results.Cast<Occurrence>())
                item.CronTicker = parents.GetValueOrDefault(item.CronTickerId);
        }
        return results;
    }

    private async Task<T[]> Filter<T>(string kind, Expression<Func<T, bool>>? predicate, CancellationToken ct) where T : class
    {
        var items = await ListRows<T>(kind, ct);
        return predicate == null ? items.ToArray() : items.Where(predicate.Compile(preferInterpretation: true)).ToArray();
    }

    private async Task<PaginationResult<T>> Page<T>(string kind, Expression<Func<T, bool>> predicate,
        int page, int size, CancellationToken ct) where T : class
    {
        if (page <= 0 || size <= 0) throw new ArgumentOutOfRangeException(nameof(page));
        var rows = await Filter(kind, predicate, ct);
        return new(rows.Skip(checked((page-1)*size)).Take(size), rows.Length, page, size);
    }

    public ITickerQueryable<TimeTickerEntity> TimeTickersQuery() =>
        new InMemoryTickerQueryable<TimeTickerEntity>(ct => ListRows<TimeTickerEntity>(Time, ct));
    public ITickerQueryable<CronTickerEntity> CronTickersQuery() =>
        new InMemoryTickerQueryable<CronTickerEntity>(ct => ListRows<CronTickerEntity>(Cron, ct));
    public ITickerQueryable<Occurrence> CronTickerOccurrencesQuery() =>
        new InMemoryTickerQueryable<Occurrence>(ct => ListRows<Occurrence>(Occ, ct));

    public Task<TimeTickerEntity> GetTimeTickerById(Guid id, CancellationToken ct = default) => ById<TimeTickerEntity>(Time, id, ct);
    public Task<CronTickerEntity> GetCronTickerById(Guid id, CancellationToken ct = default) => ById<CronTickerEntity>(Cron, id, ct);
    public Task<TimeTickerEntity[]> GetTimeTickers(Expression<Func<TimeTickerEntity, bool>> predicate, CancellationToken ct = default)
        => Filter(Time, predicate, ct);
    public Task<CronTickerEntity[]> GetCronTickers(Expression<Func<CronTickerEntity, bool>> predicate, CancellationToken ct = default)
        => Filter(Cron, predicate, ct);
    public Task<Occurrence[]> GetAllCronTickerOccurrences(Expression<Func<Occurrence, bool>> predicate, CancellationToken ct = default)
        => Filter(Occ, predicate, ct);
    public Task<PaginationResult<TimeTickerEntity>> GetTimeTickersPaginated(Expression<Func<TimeTickerEntity, bool>> predicate, int pageNumber, int pageSize, CancellationToken ct = default)
        => Page(Time, predicate, pageNumber, pageSize, ct);
    public Task<PaginationResult<CronTickerEntity>> GetCronTickersPaginated(Expression<Func<CronTickerEntity, bool>> predicate, int pageNumber, int pageSize, CancellationToken ct = default)
        => Page(Cron, predicate, pageNumber, pageSize, ct);
    public Task<PaginationResult<Occurrence>> GetAllCronTickerOccurrencesPaginated(Expression<Func<Occurrence, bool>> predicate, int pageNumber, int pageSize, CancellationToken ct = default)
        => Page(Occ, predicate, pageNumber, pageSize, ct);
    public Task<int> AddTimeTickers(TimeTickerEntity[] tickers, CancellationToken ct = default) => Put(tickers, false, ct);
    public Task<int> UpdateTimeTickers(TimeTickerEntity[] tickers, CancellationToken ct = default) => Put(tickers, true, ct);
    public Task<int> RemoveTimeTickers(Guid[] ids, CancellationToken ct = default) => Remove(Time, ids, ct);
    public Task<int> InsertCronTickers(CronTickerEntity[] tickers, CancellationToken ct = default) => Put(tickers, false, ct);
    public Task<int> UpdateCronTickers(CronTickerEntity[] tickers, CancellationToken ct = default) => Put(tickers, true, ct);
    public Task<int> RemoveCronTickers(Guid[] ids, CancellationToken ct = default) => Remove(Cron, ids, ct);
    public Task<int> InsertCronTickerOccurrences(Occurrence[] occurrences, CancellationToken ct = default) => Put(occurrences, false, ct);
    public Task<int> RemoveCronTickerOccurrences(Guid[] ids, CancellationToken ct = default) => Remove(Occ, ids, ct);
    public async Task<byte[]> GetTimeTickerRequest(Guid id, CancellationToken ct = default) =>
        (await GetTimeTickerById(id, ct))?.Request!;
    public async Task<byte[]> GetCronTickerOccurrenceRequest(Guid id, CancellationToken ct = default)
    {
        var occurrence = await ById<Occurrence>(Occ, id, ct);
        if (occurrence == null) return null!;
        var cron = await GetCronTickerById(occurrence.CronTickerId, ct);
        return cron?.DefinitionRevision == occurrence.DefinitionRevision ? occurrence.RequestOverride ?? cron.Request : null!;
    }
    public async Task<CronTickerEntity[]> GetAllCronTickerExpressions(CancellationToken ct = default)
    {
        await using var s = await _store.QuerySessionAsync(ct);
        if (!await IsActive(s, ct)) return [];
        return await GetCronTickers(c => c.IsEnabled && !c.IsSystemPaused && c.RetiredAt == null, ct);
    }
}
