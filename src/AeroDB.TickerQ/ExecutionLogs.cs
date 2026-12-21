using FluentValidation;
using static AeroDB.TickerQ.TickerMapping;

namespace AeroDB.TickerQ;

public sealed partial class SableTickerProvider : ITickerExecutionLogPersistence
{
    private void LogPartition(string partition)
    {
        if (!string.Equals(partition, _partition, StringComparison.Ordinal))
            throw new ArgumentException("Foreign log partition.");
    }

    public async Task WriteAsync(IReadOnlyList<ExecutionLogArchive> records, CancellationToken ct = default)
    {
        if (records.Count == 0) return;
        foreach (var log in records)
        {
            LogPartition(log.PartitionKey);
            if (log.TickerId == Guid.Empty || log.Id != ExecutionLogArchive.StorageId(_partition, log.TickerId) ||
                log.UpdatedAtUtcTicks <= 0 || log.ExpiresAtUtcTicks <= log.UpdatedAtUtcTicks ||
                log.Payload is not { Length: > 0 and <= 263168 })
                throw new ArgumentException("Invalid execution archive.");
        }

        await OnConflict(async () =>
        {
            await using var s = await _store.LightweightSessionAsync(ct);
            await Fence(s, ct);
            int changed = 0;
            foreach (var group in records.GroupBy(x => x.TickerId))
            {
                var log = group.MaxBy(x => x.UpdatedAtUtcTicks)!;
                var key = Key("log", log.TickerId);
                var prior = await Find(s, key, ct);
                if (prior != null && prior.DueTicks >= log.UpdatedAtUtcTicks) continue;
                var row = prior ?? Record("log", key);
                row.DueTicks = log.UpdatedAtUtcTicks;
                row.LeaseTicks = log.ExpiresAtUtcTicks;
                row.Metadata = [log.Truncated ? (byte)1 : (byte)0];
                row.Payload = log.Payload.ToArray();
                row.HasPayload = true;
                Rules.ValidateAndThrow(row);
                if (prior == null) s.Insert(row);
                else s.UpdateExpectedVersion(row, prior.Version);
                changed++;
            }
            if (changed != 0) await s.SaveChangesAsync(ct);
            return changed;
        }, ct);
    }

    public async Task<ExecutionLogArchive> ReadAsync(string partitionKey, Guid tickerId, long nowUtcTicks, CancellationToken ct = default)
    {
        LogPartition(partitionKey);
        await using var s = await _store.QuerySessionAsync(ct);
        var row = await Find(s, Key("log", tickerId), ct);
        if (row == null || row.LeaseTicks <= nowUtcTicks) return null!;
        return new()
        {
            Id = ExecutionLogArchive.StorageId(partitionKey, tickerId), PartitionKey = partitionKey, TickerId = tickerId,
            Payload = row.Payload, Truncated = row.Metadata[0] == 1,
            UpdatedAtUtcTicks = row.DueTicks, ExpiresAtUtcTicks = row.LeaseTicks
        };
    }

    public Task PruneAsync(string partitionKey, long nowUtcTicks, int maxExecutions, int batchSize, CancellationToken ct = default)
        => OnConflict(() => PruneBatch(partitionKey, nowUtcTicks, maxExecutions, batchSize, ct), ct);

    private async Task<int> PruneBatch(string partitionKey, long nowUtcTicks, int maxExecutions, int batchSize, CancellationToken ct)
    {
        LogPartition(partitionKey);
        ArgumentOutOfRangeException.ThrowIfNegative(maxExecutions);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        await using var s = await _store.LightweightSessionAsync(ct);
        await Fence(s, ct);
        var expired = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.Category == "log" &&
            x.LeaseTicks <= nowUtcTicks).Take(batchSize).ToListAsync(ct);
        foreach (var row in expired) DeleteObserved(s, row);
        int count = expired.Count;
        if (count < batchSize)
        {
            var excess = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.Category == "log" &&
                x.LeaseTicks > nowUtcTicks).OrderByDescending(x => x.DueTicks).ThenBy(x => x.Id)
                .Skip(maxExecutions).Take(batchSize - count).ToListAsync(ct);
            foreach (var row in excess) DeleteObserved(s, row);
            count += excess.Count;
        }
        if (count != 0) await s.SaveChangesAsync(ct);
        return count;
    }
}
