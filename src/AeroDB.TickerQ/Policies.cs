using static AeroDB.TickerQ.TickerMapping;

namespace AeroDB.TickerQ;

public sealed partial class SableTickerProvider : ISchedulePolicyStore
{
    public bool SupportsCronCatchUp => true;

    public async Task<IReadOnlyDictionary<Guid, DateTime>> GetLatestCronOccurrenceTimesAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        await using var s = await _store.QuerySessionAsync(ct);
        var result = new Dictionary<Guid, DateTime>();
        foreach (var id in ids.Distinct())
        {
            var key = Key(Cron, id);
            var rows = await s.Query<TickerRow>().Where(r => r.PartitionKey == _partition &&
                r.Category == Occ && r.DefinitionKey == key).OrderByDescending(x => x.DueTicks).Take(1).ToListAsync(ct);
            if (rows.Count != 0) result[id] = new DateTime(rows.Single().DueTicks, DateTimeKind.Utc);
        }
        return result;
    }

    private static SchedulePolicy Policy(TickerRow row) =>
        row == null ? null! : ReadControl(row, ControlJson.Default.SchedulePolicy);

    public async Task<IReadOnlyList<SchedulePolicy>> ListSchedulePoliciesAsync(CancellationToken ct = default)
    {
        await using var s = await _store.QuerySessionAsync(ct);
        var rows = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.Category == "policy").ToListAsync(ct);
        return rows.Select(Policy).OrderBy(x => x.NameKey, StringComparer.Ordinal).ToArray();
    }

    public async Task<SchedulePolicy> GetSchedulePolicyAsync(Guid id, CancellationToken ct = default)
    {
        await using var s = await _store.QuerySessionAsync(ct);
        return Policy((await Find(s, Key("policy", id), ct))!);
    }

    public async Task<SchedulePolicy> GetSchedulePolicyByNameAsync(string name, CancellationToken ct = default)
    {
        var slot = "policy_name_" + SchedulePolicyNames.CreateKey(name);
        await using var s = await _store.QuerySessionAsync(ct);
        var rows = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.SlotKey == slot).Take(1).ToListAsync(ct);
        return Policy(rows.SingleOrDefault()!);
    }

    public Task<SchedulePolicy> CreateSchedulePolicyAsync(SchedulePolicy policy, CancellationToken ct = default)
        => PutPolicy(policy, null, ct);

    public Task<SchedulePolicy> UpdateSchedulePolicyAsync(SchedulePolicy policy, long expectedVersion, CancellationToken ct = default)
        => PutPolicy(policy, expectedVersion, ct);

    private Task<SchedulePolicy> PutPolicy(SchedulePolicy policy, long? expected, CancellationToken ct)
        => OnConflict<SchedulePolicy>(async () =>
        {
            if (policy.Id == Guid.Empty || string.IsNullOrWhiteSpace(policy.Name) || policy.Name.Length > 200)
                throw new ArgumentException("Invalid policy identity.");
            if (!string.IsNullOrEmpty(policy.ApplicationNamespaceKey)) CheckPartition(policy.ApplicationNamespaceKey);
            await using var s = await _store.LightweightSessionAsync(ct);
            await Fence(s, ct);
            var key = Key("policy", policy.Id);
            var old = await Find(s, key, ct);
            var next = policy.Copy();
            next.ApplicationNamespaceKey = _partition;
            next.NameKey = SchedulePolicyNames.CreateKey(next.Name);
            next.CreatedAtUtc = next.UpdatedAtUtc = Now;
            next.Version = 1;
            if (expected.HasValue)
            {
                if (old == null) return null!;
                var current = Policy(old);
                if (current.Version != expected) return null!;
                if (current.NameKey != next.NameKey) throw new InvalidOperationException("Policy names are immutable.");
                next.Version = checked(current.Version + 1);
                next.CreatedAtUtc = current.CreatedAtUtc;
            }
            else if (old != null || await GetSchedulePolicyByNameAsync(next.Name, ct) != null)
                throw new DuplicateSchedulePolicyNameException(next.Name);
            var row = old ?? Record("policy", key);
            row.SlotKey = "policy_name_" + next.NameKey;
            Persist(s, row, next, ControlJson.Default.SchedulePolicy, old == null);
            await s.SaveChangesAsync(ct);
            return next;
        }, ct);

    public async Task<bool> IsSchedulePolicyInUseAsync(string name, CancellationToken ct = default)
    {
        var key = SchedulePolicyNames.CreateKey(name);
        await using var s = await _store.QuerySessionAsync(ct);
        var jobs = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.PolicyKey == key)
            .Take(1).ToListAsync(ct);
        if (jobs.Count != 0) return true;
        return (await ListSchedulePoliciesAsync(ct)).Any(p =>
            p.RequiredPolicyNames.Concat(p.ExcludedWhenPolicyAllowsNames).Any(n => SchedulePolicyNames.CreateKey(n) == key));
    }

    public Task<bool> DeleteSchedulePolicyAsync(Guid id, long expectedVersion, CancellationToken ct = default) =>
        OnConflict(async () =>
        {
            await using var s = await _store.LightweightSessionAsync(ct);
            await Fence(s, ct);
            var row = await Find(s, Key("policy", id), ct);
            if (row == null) return false;
            var policy = Policy(row);
            if (policy.Version != expectedVersion || await IsSchedulePolicyInUseAsync(policy.Name, ct)) return false;
            s.Delete(row);
            await s.SaveChangesAsync(ct);
            return true;
        }, ct);
}
