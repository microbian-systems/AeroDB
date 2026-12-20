using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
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
    internal static string Slot(Guid id, DateTime due) => $"slot_{id:N}_{due.Ticks}";
    internal static void Utc(DateTime instant)
    {
        if (instant.Kind != DateTimeKind.Utc || instant == default)
            throw new ArgumentException("A UTC timestamp is required.");
    }

    internal static JsonObject State(TickerRow row) =>
        JsonNode.Parse(row.Metadata)?.AsObject() ?? throw new InvalidDataException("Missing job metadata.");

    internal static TickerRow Create(string partition, object job, DateTime now)
    {
        var row = new TickerRow { PartitionKey = partition };
        var json = TickerJson.Default;
        JsonObject state;
        byte[]? payload;
        Guid id;
        switch (job)
        {
            case TimeTickerEntity x:
                if (x.ParentId != null || x.Children is { Count: > 0 } || x.ChainGeneration.HasValue ||
                    x.ChainRootId is { } root && root != x.Id || x.ChainRetryFromId.HasValue || x.OriginCronTickerId.HasValue)
                    throw new NotSupportedException("Time chains are not supported.");
                id = x.Id;
                row.Category = Time;
                payload = x.Request;
                if (x.ExecutionTime is { } at) Utc(at);
                row.DueTicks = x.ExecutionTime?.Ticks ?? 0;
                state = JsonSerializer.SerializeToNode(x, json.TimeTickerEntity)!.AsObject();
                state["ChainRootId"] = id;
                break;
            case CronTickerEntity x:
                if (x.Chain != null || x.SkipIfAlreadyRunning || x.CatchUpMode != CronCatchUpMode.Skip)
                    throw new NotSupportedException("Cron chains, overlap policy and catch-up require additional capabilities.");
                id = x.Id;
                row.Category = Cron;
                payload = x.Request;
                state = JsonSerializer.SerializeToNode(x, json.CronTickerEntity)!.AsObject();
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
                state = JsonSerializer.SerializeToNode(x, json.Occurrence)!.AsObject();
                state.Remove("CronTicker");
                break;
            default: throw new ArgumentException("Unknown ticker type.");
        }
        if (id == Guid.Empty) throw new ArgumentException("Ticker ID is required.");
        row.JobKey = Key(row.Category, id);
        row.SlotKey = job is Occurrence occ ? Slot(occ.CronTickerId, occ.ExecutionTime) : row.JobKey;
        row.HasPayload = payload != null;
        row.Payload = payload?.ToArray() ?? [];
        state.Remove("Request");
        state.Remove("RequestOverride");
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
