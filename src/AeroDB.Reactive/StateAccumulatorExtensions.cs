namespace AeroDB;

using System.Reactive.Linq;
using Sable.LiveQuery;

public static class StateAccumulatorExtensions
{
    /// <summary>
    /// Accumulates CREATE, UPDATE, and DELETE events into a dictionary.
    /// Emits the FINAL accumulated state once the source completes.
    /// </summary>
    public static IObservable<IDictionary<string, T>> AggregateRecords<T>(
        this IObservable<AeroDBLiveChange<T>> source,
        IDictionary<string, T> seed) where T : class
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(seed);

        return source.Aggregate(seed, AccumulateRecord);
    }

    /// <summary>
    /// Accumulates CREATE, UPDATE, and DELETE events into a dictionary.
    /// Emits a shallow snapshot after every event. Later events do not mutate
    /// earlier dictionaries and each subscriber starts with its own accumulator.
    /// </summary>
    public static IObservable<IDictionary<string, T>> ScanRecords<T>(
        this IObservable<AeroDBLiveChange<T>> source,
        IDictionary<string, T> seed) where T : class
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(seed);

        return Observable.Defer(() =>
            source.Scan(Snapshot(seed), AccumulateRecord).Select(Snapshot));
    }

    private static IDictionary<string, T> Snapshot<T>(IDictionary<string, T> records) =>
        records switch
        {
            Dictionary<string, T> dictionary => new Dictionary<string, T>(dictionary, dictionary.Comparer),
            SortedDictionary<string, T> sorted => new SortedDictionary<string, T>(sorted, sorted.Comparer),
            SortedList<string, T> list => new SortedList<string, T>(list, list.Comparer),
            _ => new Dictionary<string, T>(records)
        };

    private static IDictionary<string, T> AccumulateRecord<T>(
        IDictionary<string, T> acc,
        AeroDBLiveChange<T> change) where T : class
    {
        switch (change.Action)
        {
            case AeroDBLiveAction.Created when change.Id is not null && change.Document is not null:
                acc[change.Id] = change.Document;
                break;
            case AeroDBLiveAction.Updated when change.Id is not null && change.Document is not null:
                acc[change.Id] = change.Document;
                break;
            case AeroDBLiveAction.Deleted when change.Id is not null:
                acc.Remove(change.Id);
                break;
        }
        return acc;
    }
}
