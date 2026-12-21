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
        await using var s = await _store.QuerySessionAsync(ct);
        return Policy((await FindPolicyRowByName(s, name, ct))!);
    }

    private async Task<TickerRow?> FindPolicyRowByName(IQuerySession session, string name, CancellationToken ct)
    {
        var slot = "policy_name_" + SchedulePolicyNames.CreateKey(name);
        var rows = await session.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.SlotKey == slot)
            .Take(1).ToListAsync(ct);
        return rows.SingleOrDefault();
    }

    // A job that names a policy must write the policy row in the same Sable
    // transaction. This makes deleting the policy and adding a reference
    // mutually exclusive across provider instances.
    private async Task<TickerRow> RequirePolicyReference(IDocumentSession session, string name,
        ISet<long> referencedRows, CancellationToken ct, long? excludeRowId = null)
    {
        var row = await FindPolicyRowByName(session, name, ct)
            ?? throw new InvalidOperationException("Missing schedule policy.");
        if (row.Id != excludeRowId && referencedRows.Add(row.Id))
            session.UpdateExpectedVersion(row, row.Version);
        return row;
    }

    private static IEnumerable<string> ReferencedPolicyNames(SchedulePolicy policy) =>
        policy.RequiredPolicyNames.Concat(policy.ExcludedWhenPolicyAllowsNames)
            .Where(name => !string.IsNullOrWhiteSpace(name));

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
            var referencedRows = new HashSet<long>();
            foreach (var name in ReferencedPolicyNames(next))
                await RequirePolicyReference(s, name, referencedRows, ct, old?.Id);
            var row = old ?? Record("policy", key);
            row.SlotKey = "policy_name_" + next.NameKey;
            Persist(s, row, next, ControlJson.Default.SchedulePolicy, old == null);
            await s.SaveChangesAsync(ct);
            return next;
        }, ct);

    public async Task<bool> IsSchedulePolicyInUseAsync(string name, CancellationToken ct = default)
    {
        await using var s = await _store.QuerySessionAsync(ct);
        return await IsSchedulePolicyInUse(s, name, null, ct);
    }

    private async Task<bool> IsSchedulePolicyInUse(IQuerySession session, string name, long? excludingId,
        CancellationToken ct)
    {
        var key = SchedulePolicyNames.CreateKey(name);
        var jobs = await session.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.PolicyKey == key)
            .Take(1).ToListAsync(ct);
        if (jobs.Count != 0) return true;
        var policies = await session.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.Category == "policy")
            .ToListAsync(ct);
        return policies.Where(row => row.Id != excludingId).Select(Policy)
            .Any(policy => ReferencedPolicyNames(policy).Any(reference => SchedulePolicyNames.CreateKey(reference) == key));
    }

    public Task<bool> DeleteSchedulePolicyAsync(Guid id, long expectedVersion, CancellationToken ct = default) =>
        OnConflict(async () =>
        {
            await using var s = await _store.LightweightSessionAsync(ct);
            await Fence(s, ct);
            var row = await Find(s, Key("policy", id), ct);
            if (row == null) return false;
            var policy = Policy(row);
            if (policy.Version != expectedVersion || await IsSchedulePolicyInUse(s, policy.Name, row.Id, ct)) return false;
            s.UpdateExpectedVersion(row, row.Version);
            s.Delete(row);
            await s.SaveChangesAsync(ct);
            return true;
        }, ct);
}
