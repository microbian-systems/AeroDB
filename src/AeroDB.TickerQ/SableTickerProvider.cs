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
        return services.AddSingleton<ITickerPersistenceProvider<TimeTickerEntity, CronTickerEntity>>(sp =>
        {
            var options = sp.GetRequiredService<SchedulerOptionsBuilder>();
            return new SableTickerProvider(store, options.ApplicationNamespace, options.ReconciliationEpoch,
                options.ExecutionOwnerId, options.LeaseDuration, options.AcquisitionBatchSize,
                sp.GetRequiredService<ITickerClock>());
        });
    }
}

/// <summary>Fixed-partition provider for independent time jobs and runtime cron definitions.</summary>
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
    private static async Task<T> OnConflict<T>(Func<Task<T>> attempt, CancellationToken ct)
    {
        for (var retry = 0; ; retry++)
        {
            try { return await attempt(); }
            catch (InvalidOperationException error) when (retry < 3 &&
                (error is ConcurrencyException ||
                 error.GetType() == typeof(InvalidOperationException) &&
                 error.InnerException is SurrealDb.Net.Exceptions.Rpc.SurrealDbQueryException rejection &&
                 rejection.Message.EndsWith("Transaction conflict: Transaction write conflict. This transaction can be retried",
                     StringComparison.Ordinal)))
            {
                await Task.Delay(Random.Shared.Next(2, 12) << retry, ct);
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

    // Only independent jobs can enter this store. TickerQ models each as a
    // singleton graph whose root is itself. Reject unsupported graphs before
    // saving any repairs, including when upgrading an earlier store.
    public async Task<TimeTickerChainRepairResult> RepairTimeTickerChainsAsync(CancellationToken ct = default)
    {
        await using var s = await _store.LightweightSessionAsync(ct);
        var epoch = await Epoch(s, ct);
        if (epoch == null || epoch.Generation != _epoch)
            throw new InvalidOperationException("Missing or stale reconciliation epoch.");
        s.FenceExpectedVersion<TickerEpoch>(epoch.Id, epoch.Version);
        var jobs = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.Category == Time).ToListAsync(ct);
        int repaired = 0;
        foreach (var row in jobs)
        {
            ct.ThrowIfCancellationRequested();
            var job = Read<TimeTickerEntity>(row, _partition);
            if (job.ParentId.HasValue || job.Children is { Count: > 0 } || job.ChainGeneration.HasValue ||
                job.ChainRetryFromId.HasValue || job.OriginCronTickerId.HasValue)
                throw new NotSupportedException("Found a non-independent time job during reconciliation.");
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
        await using var s = await _store.LightweightSessionAsync(ct);
        var row = await Epoch(s, ct);
        var insert = row == null;
        if (row == null && op == Operation.Read) return ActivationEpochState.PreEpoch;
        row ??= new TickerEpoch { PartitionKey = _partition };
        bool write = false;
        if (op == Operation.Begin && row.Generation < target)
        {
            row.Generation = target;
            row.Active = false;
            row.Checkpoint = "";
            write = true;
        }
        else if (op is Operation.Advance or Operation.Commit)
        {
            if (row.Generation != target) throw new InvalidOperationException("Stale activation.");
            if (!row.Active)
            {
                row.Active = op == Operation.Commit;
                if (op == Operation.Advance) row.Checkpoint = checkpoint ?? throw new ArgumentNullException(nameof(checkpoint));
                write = true;
            }
        }
        if (write)
        {
            EpochValidator.ValidateAndThrow(row);
            if (insert) s.Insert(row);
            else s.UpdateExpectedVersion(row, row.Version);
            await s.SaveChangesAsync(ct);
        }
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
