using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static AeroDB.TickerQ.TickerMapping;

namespace AeroDB.TickerQ;

/// <summary>Use after AddTickerQ with a namespace, explicit epoch and IgnoreSeedDefinedCronTickers.</summary>
public static class TickerRegistration
{
    public static IServiceCollection UseSableTickerStore(this IServiceCollection services, IDocumentStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (!services.Any(d => d.ServiceType == typeof(SchedulerOptionsBuilder)))
            throw new InvalidOperationException("Register TickerQ before selecting the Sable provider.");
        services.RemoveAll<ITickerPersistenceProvider<TimeTickerEntity, CronTickerEntity>>();
        services.TryAddSingleton<ITickerExecutionLogPersistence>(sp =>
        {
            var logs = sp.GetRequiredService<ExecutionLogOptions>();
            if (logs.PersistToDatabase && logs.Redact == null)
                throw new InvalidOperationException("Set an execution log redactor before enabling log persistence.");
            return (SableTickerProvider)sp.GetRequiredService<ITickerPersistenceProvider<TimeTickerEntity, CronTickerEntity>>();
        });
        return services.AddSingleton<ITickerPersistenceProvider<TimeTickerEntity, CronTickerEntity>>(sp =>
        {
            var options = sp.GetRequiredService<SchedulerOptionsBuilder>();
            return new SableTickerProvider(store, options.ApplicationNamespace, options.ReconciliationEpoch,
                options.ExecutionOwnerId, options.LeaseDuration, options.AcquisitionBatchSize,
                sp.GetRequiredService<ITickerClock>());
        });
    }
}

/// <summary>Fixed-partition provider for time jobs, dependent steps and runtime cron definitions.</summary>
public sealed partial class SableTickerProvider : ITickerPersistenceProvider<TimeTickerEntity, CronTickerEntity>
{
    private readonly IDocumentStore _store;
    private readonly string _partition, _owner;
    private readonly ReconciliationActivationScope _scope;
    private readonly long _epoch;
    private readonly ITickerClock _clock;
    private readonly TimeSpan _lease;
    private readonly int _batch;
    private DateTime Now => _clock.UtcNow;

    // Sable reports a failed version check directly. A conflict at SurrealDB
    // commit instead carries a server rejection under SaveChanges' wrapper.
    // Never replay a transport timeout or an unacknowledged commit.
    // The epoch fence is a write. Queue local contenders before starting
    // their snapshots, while separate providers still compete in SurrealDB.
    private readonly SemaphoreSlim _writer = new(1, 1);
    private async Task<T> OnConflict<T>(Func<Task<T>> attempt, CancellationToken ct)
    {
        for (var retry = 0; ; retry++)
        {
            try
            {
                await _writer.WaitAsync(ct);
                try { return await attempt(); }
                finally { _writer.Release(); }
            }
            catch (InvalidOperationException error) when (retry < 5 && ConcurrencyException.IsWriteConflict(error))
            {
                await Task.Delay(Random.Shared.Next(10, 30) << retry, ct);
            }
        }
    }

    public SableTickerProvider(IDocumentStore store, string applicationNamespace, long epoch,
        string owner, TimeSpan lease, int batch, ITickerClock clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationNamespace);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(epoch);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batch);
        if (lease <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(lease));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _scope = new(applicationNamespace);
        _partition = _scope.RuntimePartition.StorageKey;
        _epoch = epoch;
        _owner = owner;
        _lease = lease;
        _batch = batch;
    }

    private async Task<TickerRow?> Find(IQuerySession s, string key, CancellationToken ct)
    {
        var rows = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.JobKey == key)
            .Take(2).ToListAsync(ct);
        return rows.SingleOrDefault();
    }

    private async Task<TickerEpoch?> Epoch(IQuerySession s, CancellationToken ct)
    {
        var rows = await s.Query<TickerEpoch>().Where(x => x.PartitionKey == _partition).Take(2).ToListAsync(ct);
        return rows.SingleOrDefault();
    }

    private async Task<bool> IsActive(IQuerySession s, CancellationToken ct)
    {
        var current = await Epoch(s, ct);
        return current is { Active: true } && current.Generation == _epoch;
    }

    private async Task Fence(IDocumentSession s, CancellationToken ct)
    {
        var current = await Epoch(s, ct);
        if (current is not { Active: true } || current.Generation != _epoch)
            throw new InvalidOperationException("Scheduler epoch is not active.");
        s.FenceExpectedVersion<TickerEpoch>(current.Id, current.Version);
    }

    public bool SupportsReconciliationActivationEpoch => true;
    public bool SupportsTimeTickerChainRepair => true;

    // Validate the entire graph before saving any repairs.
    public async Task<TimeTickerChainRepairResult> RepairTimeTickerChainsAsync(CancellationToken ct = default)
        => await OnConflict(() => TryRepairTimeTickerChainsAsync(ct), ct).ConfigureAwait(false);

    private async Task<TimeTickerChainRepairResult> TryRepairTimeTickerChainsAsync(CancellationToken ct)
    {
        await using var s = await _store.LightweightSessionAsync(ct);
        var epoch = await Epoch(s, ct);
        if (epoch == null || epoch.Generation != _epoch)
            throw new InvalidOperationException("Missing or stale reconciliation epoch.");
        s.FenceExpectedVersion<TickerEpoch>(epoch.Id, epoch.Version);
        var jobs = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.Category == Time).ToListAsync(ct);
        int repaired = 0;
        var children = jobs.Where(r => r.RootKey.Length != 0).ToLookup(x => x.RootKey);
        var roots = jobs.Where(r => r.RootKey == "" && r.HasChildren).Select(r => r.JobKey).ToHashSet();
        if (children.Any(group => !roots.Contains(group.Key)))
            throw new InvalidDataException("Orphaned dependency graph.");
        foreach (var row in jobs)
        {
            ct.ThrowIfCancellationRequested();
            if (row.RootKey != "") continue;
            var job = Read<TimeTickerEntity>(row, _partition);
            if (job.ParentId.HasValue || job.Children is { Count: > 0 } ||
                job.ChainRetryFromId.HasValue || job.OriginCronTickerId.HasValue)
                throw new NotSupportedException("Unsupported time graph during reconciliation.");
            if (row.HasChildren) Attach(job, children[row.JobKey].ToArray());
            if (job.ChainRootId == job.Id) continue;
            var state = State(row);
            state["ChainRootId"] = job.Id;
            Save(row, state, Now);
            s.UpdateExpectedVersion(row, row.Version);
            repaired++;
        }
        if (repaired > 0) await s.SaveChangesAsync(ct);
        return new(jobs.Count, repaired, jobs.Count - repaired);
    }
    private static readonly EpochRules EpochValidator = new();
    private enum Operation { Read, Begin, Advance, Commit }

    private async Task<ActivationEpochState> ChangeEpoch(ReconciliationActivationScope scope,
        long target, Operation op, string? checkpoint, CancellationToken ct)
    {
        if (scope.ScopeKey != _scope.ScopeKey || target != _epoch)
            throw new InvalidOperationException("Scheduler scope or epoch does not match this provider.");
        // The SDK's checkpoint is opaque. Never reorder it lexically, or
        // replay a losing checkpoint over a different writer's newer state.
        string? observed = null;
        return await OnConflict(() => TryChangeEpoch(target, op, checkpoint,
            current => StringComparer.Ordinal.Equals(observed ??= current, current), ct), ct).ConfigureAwait(false);
    }

    private async Task<ActivationEpochState> TryChangeEpoch(long target, Operation op, string? checkpoint,
        Func<string, bool> stillCurrent, CancellationToken ct)
    {
        await using var s = await _store.LightweightSessionAsync(ct);
        var row = await Epoch(s, ct);
        var insert = row == null;
        if (row == null && op is Operation.Read or Operation.Advance) return ActivationEpochState.PreEpoch;
        row ??= new TickerEpoch { PartitionKey = _partition };
        bool write = false;
        if (op == Operation.Read || row.Generation > target || (op == Operation.Advance && row.Generation != target))
        {
            return ActivationState(row);
        }
        if (row.Generation < target)
        {
            if (op != Operation.Begin) throw new InvalidOperationException("Stale activation.");
            row.Generation = target;
            row.Active = false;
            row.Checkpoint = "";
            write = true;
        }
        else if (op == Operation.Advance && !row.Active)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(checkpoint);
            if (stillCurrent(row.Checkpoint) && !StringComparer.Ordinal.Equals(row.Checkpoint, checkpoint))
            {
                row.Checkpoint = checkpoint;
                write = true;
            }
        }
        else if (op == Operation.Commit && !row.Active)
        {
            row.Active = true;
            write = true;
        }
        if (write)
        {
            EpochValidator.ValidateAndThrow(row);
            if (insert) s.Insert(row);
            else s.UpdateExpectedVersion(row, row.Version);
            await s.SaveChangesAsync(ct);
        }
        return ActivationState(row);
    }

    private static ActivationEpochState ActivationState(TickerEpoch row)
    {
        return new ActivationEpochState
        {
            Epoch = row.Generation, Checkpoint = row.Checkpoint.Length == 0 ? null : row.Checkpoint,
            Phase = row.Active ? ActivationEpochPhase.Activated : ActivationEpochPhase.Activating
        };
    }

    public Task<ActivationEpochState> GetReconciliationActivationStateAsync(ReconciliationActivationScope scope, CancellationToken ct = default)
        => ChangeEpoch(scope, _epoch, Operation.Read, null, ct);
    public Task<ActivationEpochState> BeginReconciliationActivationEpochAsync(ReconciliationActivationScope scope, long target, CancellationToken ct = default)
        => ChangeEpoch(scope, target, Operation.Begin, null, ct);
    public Task<ActivationEpochState> AdvanceReconciliationCheckpointAsync(ReconciliationActivationScope scope, long target, string checkpoint, CancellationToken ct = default)
        => ChangeEpoch(scope, target, Operation.Advance, checkpoint, ct);
    public Task<ActivationEpochState> CommitReconciliationActivationEpochAsync(ReconciliationActivationScope scope, long target, CancellationToken ct = default)
        => ChangeEpoch(scope, target, Operation.Commit, null, ct);
    public Task<ActivationEpochState> GetReconciliationActivationStateAsync(CancellationToken ct = default)
        => GetReconciliationActivationStateAsync(_scope, ct);
    public Task<ActivationEpochState> BeginReconciliationActivationEpochAsync(long target, CancellationToken ct = default)
        => BeginReconciliationActivationEpochAsync(_scope, target, ct);
    public Task<ActivationEpochState> AdvanceReconciliationCheckpointAsync(long target, string checkpoint, CancellationToken ct = default)
        => AdvanceReconciliationCheckpointAsync(_scope, target, checkpoint, ct);
    public Task<ActivationEpochState> CommitReconciliationActivationEpochAsync(long target, CancellationToken ct = default)
        => CommitReconciliationActivationEpochAsync(_scope, target, ct);
}
