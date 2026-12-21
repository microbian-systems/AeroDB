using static AeroDB.TickerQ.TickerMapping;

namespace AeroDB.TickerQ;

public sealed partial class SableTickerProvider
{
    public bool SupportsRetention => true;

    private static bool Eligible(TickerRow row, RetentionCutoffs cutoffs, DateTime now) =>
        row.ExecutedTicks > 0 && row.ExecutedTicks < cutoffs.ForStatus((TickerStatus)row.JobStatus)?.Ticks &&
        row.LeaseTicks <= now.Ticks && State(row)["AcquisitionToken"] == null;

    private async Task<RetentionChainBatchResult> Sweep(string category, RetentionCutoffs cutoffs, int size,
        RetentionCursor cursor, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        if (!cutoffs.HasAny) return RetentionChainBatchResult.Empty;
        await using var s = await _store.LightweightSessionAsync(ct);
        await Fence(s, ct);
        var now = Now;
        var candidates = new List<TickerRow>();
        var (high, low) = Order(cursor.Id);
        var after = cursor.ExecutedAt.Ticks;
        var take = checked(size + 1);
        foreach (var status in Enum.GetValues<TickerStatus>())
        {
            if (cutoffs.ForStatus(status) is not { } before) continue;
            var end = before.Ticks;
            var code = (int)status;
            // Keep the cursor disjunction inside the same scoped predicate.
            var rows = await s.Query<TickerRow>().Where(r => r.PartitionKey == _partition && r.Category == category &&
                r.JobStatus == code && r.RootKey == "" && r.ExecutedTicks > 0 && r.ExecutedTicks < end && r.LeaseTicks == 0 &&
                (r.ExecutedTicks > after || (r.ExecutedTicks == after &&
                    (r.OrderHigh > high || (r.OrderHigh == high && r.OrderLow > low)))))
                .OrderBy(r => r.ExecutedTicks).ThenBy(r => r.OrderHigh)
                .ThenBy(r => r.OrderLow).Take(take).ToListAsync(ct);
            if (rows.Any(r => r.PartitionKey != _partition || r.Category != category || r.JobStatus != code || r.RootKey != ""))
                throw new InvalidDataException("Unexpected retention candidate.");
            candidates.AddRange(rows);
        }
        var deleted = 0;
        var last = RetentionCursor.Start;
        foreach (var row in candidates.OrderBy(r => r.ExecutedTicks).ThenBy(r => r.OrderHigh).ThenBy(r => r.OrderLow).Take(size))
        {
            last = RetentionCursor.After(new DateTime(row.ExecutedTicks, DateTimeKind.Utc), State(row)["Id"]!.GetValue<Guid>());
            if (!Eligible(row, cutoffs, now)) continue;
            if (row.HasChildren)
            {
                var key = row.JobKey;
                var max = cutoffs.MaxNodesPerChain;
                if (max < 2) continue;
                var children = await s.Query<TickerRow>().Where(x => x.PartitionKey == _partition && x.RootKey == key)
                    .Take(max).ToListAsync(ct);
                if (children.Count == 0 || children.Count >= max || children.Any(x => !Eligible(x, cutoffs, now))) continue;
                foreach (var child in children) DeleteObserved(s, child);
                deleted += children.Count;
            }
            DeleteObserved(s, row);
            deleted++;
        }
        if (deleted != 0) await s.SaveChangesAsync(ct);
        var more = candidates.Count > size;
        return new(deleted, more, more ? last : RetentionCursor.Start);
    }

    public Task<RetentionChainBatchResult> DeleteEligibleTimeTickerChainsAsync(RetentionCutoffs cutoffs, int batchSize,
        RetentionCursor cursor, CancellationToken ct = default) =>
        OnConflict(() => Sweep(Time, cutoffs, batchSize, cursor, ct), ct);

    public async Task<RetentionBatchResult> DeleteEligibleCronTickerOccurrencesAsync(RetentionCutoffs cutoffs,
        int batchSize, CancellationToken ct = default)
    {
        var result = await OnConflict(() => Sweep(Occ, cutoffs, batchSize, RetentionCursor.Start, ct), ct);
        return new(result.Deleted, result.HasMore);
    }
}
