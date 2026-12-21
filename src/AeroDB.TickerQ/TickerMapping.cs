using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using FluentValidation;

namespace AeroDB.TickerQ;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(TimeTickerEntity))]
[JsonSerializable(typeof(CronTickerEntity))]
[JsonSerializable(typeof(Occurrence), TypeInfoPropertyName = "Occurrence")]
internal partial class TickerJson : JsonSerializerContext;

// JSON maps internal TickerQ setters through the .NET 11 source generator.
// Payloads stay native bytes and ownership always comes from the fixed store.
internal static class TickerMapping
{
    internal const string Time = "time", Cron = "cron", Occ = "occ";
    internal static readonly RowRules Rules = new();
    internal static string Key(string kind, Guid id) => $"{kind}_{id:N}";
    internal static (long High, long Low) Order(Guid id)
    {
        // Preserve unsigned Guid.CompareTo order in two signed SurrealDB integers.
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        return (System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(bytes) ^ long.MinValue,
            System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(bytes[8..]) ^ long.MinValue);
    }
    internal static string Slot(Guid id, DateTime due) => $"slot_{id:N}_{due.Ticks}";
    internal static void Utc(DateTime instant)
    {
        if (instant.Kind != DateTimeKind.Utc || instant == default)
            throw new ArgumentException("A UTC timestamp is required.");
    }

    internal static JsonObject State(TickerRow row) =>
        JsonNode.Parse(row.Metadata)?.AsObject() ?? throw new InvalidDataException("Missing job metadata.");

    // Native byte columns and separate child records avoid serializing the
    // same request or subtree into every ancestor.
    private static readonly JsonSerializerOptions MetadataOptions = new()
    {
        TypeInfoResolver = TickerJson.Default.WithAddedModifier(info =>
        {
            foreach (var property in info.Properties)
                if (property.Name is "Children" or "CronTicker" or "Request" or "RequestOverride")
                    property.ShouldSerialize = static (_, _) => false;
        })
    };

    private static JsonObject Metadata<T>(T job)
    {
        MetadataOptions.MakeReadOnly();
        var type = (JsonTypeInfo<T>)MetadataOptions.GetTypeInfo(typeof(T));
        return JsonSerializer.SerializeToNode(job, type)!.AsObject();
    }

    internal static TickerRow Create(string partition, object job, DateTime now, Guid? parent = null, Guid? rootId = null)
    {
        var row = new TickerRow { PartitionKey = partition };
        JsonObject state;
        byte[]? payload;
        Guid id;
        switch (job)
        {
            case TimeTickerEntity x:
                if (x.ParentId != null && x.ParentId != parent || x.ChainGeneration.HasValue ||
                    x.ChainRootId is { } root && root != (rootId ?? x.Id) || x.ChainRetryFromId.HasValue || x.OriginCronTickerId.HasValue)
                    throw new NotSupportedException("Invalid or externally acquired time graph.");
                id = x.Id;
                row.Category = Time;
                payload = x.Request;
                if (x.ExecutionTime is { } at) Utc(at);
                row.DueTicks = parent == null ? x.ExecutionTime?.Ticks ?? 0 : 0;
                row.HasChildren = x.Children is { Count: > 0 };
                row.RootKey = rootId is Guid owner ? Key(Time, owner) : "";
                state = Metadata(x);
                state["ChainRootId"] = rootId ?? id;
                state["ParentId"] = parent;
                if (parent.HasValue) state["ExecutionTime"] = null;
                break;
            case CronTickerEntity x:
                if (x.Chain != null || x.SkipIfAlreadyRunning || x.CatchUpMode is not (CronCatchUpMode.Skip or CronCatchUpMode.RunLatest))
                    throw new NotSupportedException("Cron chains and overlap prevention require additional capabilities.");
                id = x.Id;
                row.Category = Cron;
                payload = x.Request;
                state = Metadata(x);
                break;
            case Occurrence x:
                Utc(x.ExecutionTime);
                if (x.CronTickerId == Guid.Empty || x.ChainRootId.HasValue)
                    throw new ArgumentException("Expected an independent cron occurrence.");
                id = x.Id;
                row.Category = Occ;
                row.DefinitionKey = Key(Cron, x.CronTickerId);
                row.DueTicks = x.ExecutionTime.Ticks;
                payload = x.RequestOverride;
                state = Metadata(x);
                break;
            default: throw new ArgumentException("Unknown ticker type.");
        }
        if (id == Guid.Empty) throw new ArgumentException("Ticker ID is required.");
        row.JobKey = Key(row.Category, id);
        (row.OrderHigh, row.OrderLow) = Order(id);
        row.SlotKey = job is Occurrence occ ? Slot(occ.CronTickerId, occ.ExecutionTime) : row.JobKey;
        row.HasPayload = payload != null;
        row.Payload = payload?.ToArray() ?? [];
        state.Remove("ApplicationNamespaceKey");
        if (row.Category != Cron)
        {
            state["Status"] = (int)TickerStatus.Idle;
            state["LeaseUntil"] = state["LockHolder"] = state["AcquisitionToken"] = state["LockedAt"] = null;
        }
        state["CreatedAt"] = now;
        Save(row, state, now);
        return row;
    }

    internal static void Save(TickerRow row, JsonObject state, DateTime now)
    {
        state["UpdatedAt"] = now;
        row.JobStatus = state["Status"]?.GetValue<int>() ?? 0;
        row.ExecutedTicks = state["ExecutedAt"]?.GetValue<DateTime>().Ticks ?? 0;
        var policy = state["SchedulePolicyName"]?.GetValue<string>();
        row.PolicyKey = string.IsNullOrWhiteSpace(policy) ? "" : SchedulePolicyNames.CreateKey(policy);
        row.LeaseTicks = state["LeaseUntil"]?.GetValue<DateTime>().Ticks ?? 0;
        row.Metadata = JsonSerializer.SerializeToUtf8Bytes(state, TickerJson.Default.JsonObject);
        Rules.ValidateAndThrow(row);
    }

    internal static T Read<T>(TickerRow row, string partition) where T : class
    {
        if (row.PartitionKey != partition) throw new InvalidDataException("Wrong scheduler partition.");
        var payload = row.HasPayload ? row.Payload.ToArray() : null;
        object job;
        Guid id;
        switch (row.Category)
        {
            case Time:
                var time = JsonSerializer.Deserialize(row.Metadata, TickerJson.Default.TimeTickerEntity)!;
                time.ApplicationNamespaceKey = partition;
                time.Request = payload;
                id = time.Id;
                job = time;
                break;
            case Cron:
                var cron = JsonSerializer.Deserialize(row.Metadata, TickerJson.Default.CronTickerEntity)!;
                cron.ApplicationNamespaceKey = partition;
                cron.Request = payload;
                id = cron.Id;
                job = cron;
                break;
            case Occ:
                var occ = JsonSerializer.Deserialize(row.Metadata, TickerJson.Default.Occurrence)!;
                occ.ApplicationNamespaceKey = partition;
                occ.RequestOverride = payload;
                id = occ.Id;
                job = occ;
                break;
            default: throw new InvalidDataException("Invalid ticker type.");
        }
        return job is T typed && Key(row.Category, id) == row.JobKey
            ? typed : throw new InvalidDataException("Invalid ticker identity.");
    }
}
