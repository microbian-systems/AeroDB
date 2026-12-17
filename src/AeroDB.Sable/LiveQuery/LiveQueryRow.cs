using AeroDB.Sable.Internals.Cbor;
using Dahomey.Cbor;
using Dahomey.Cbor.Serialization;
using Dahomey.Cbor.Serialization.Converters;

namespace AeroDB.Sable.LiveQuery;

// The SDK decodes LIVE results directly as T. Use a dedicated read type so
// tagged record IDs follow SELECT decoding without changing dictionary writes.
internal sealed record LiveQueryRow(Dictionary<string, object?> Fields);

internal sealed class LiveQueryRowConverter : CborConverterBase<LiveQueryRow>
{
    public override LiveQueryRow Read(ref CborReader reader)
        => new(CborResultReader.ReadCborMapIntoDictionary(ref reader)
            ?? throw new CborException("Expected a live document map."));

    public override void Write(ref CborWriter writer, LiveQueryRow value)
        => throw new NotSupportedException("Live query rows are read-only.");
}
