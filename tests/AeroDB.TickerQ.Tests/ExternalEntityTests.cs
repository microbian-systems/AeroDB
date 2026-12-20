using System.Text.Json;
using System.Text.Json.Serialization;
using Shouldly;
using TickerQ.Utilities.Entities;
using TickerQ.Utilities.Enums;
using TickerQ.Utilities.Infrastructure;
using TUnit.Core;
using Occurrence = TickerQ.Utilities.Entities.CronTickerOccurrenceEntity<TickerQ.Utilities.Entities.CronTickerEntity>;

namespace AeroDB.TickerQ.Tests;

// Keep this in a separate, ordinary consumer assembly. A friend assembly
// or a reflection fallback would invalidate the compatibility experiment.
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(TimeTickerEntity))]
[JsonSerializable(typeof(CronTickerEntity))]
[JsonSerializable(typeof(Occurrence), TypeInfoPropertyName = "Occurrence")]
[JsonSerializable(typeof(TimeState))]
internal partial class ProbeJson : JsonSerializerContext;

// Simulate a typed projection from storage. The host supplies the partition
// and the binary request separately. No caller-provided JSON is accepted.
internal sealed record TimeState(Guid Id, TickerStatus Status, DateTime ExecutedAt,
    int RetryCount, long ElapsedTime, string? ExceptionMessage);

public class ExternalEntityTests
{
    private static readonly DateTime Started = new(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Token = new("7212fc97-4a63-4d89-b054-348ba49196e1");

    [Test]
    public void ReflectionFallbackIsDisabled()
    {
        JsonSerializer.IsReflectionEnabledByDefault.ShouldBeFalse();
    }

    [Test]
    public void ExternalAssemblyCanReadInternalJobAndBaseSetters()
    {
        const string json = """
            {
              "Id":"fa964ca7-c2f1-49e2-8f44-bf7a1d95fb94",
              "Function":"synthetic-job",
              "Status":1,
              "LockHolder":"worker-a",
              "CreatedAt":"2026-12-20T09:00:00Z",
              "UpdatedAt":"2026-12-20T10:00:00Z",
              "LockedAt":"2026-12-20T10:00:00Z",
              "LeaseUntil":"2026-12-20T10:00:30Z",
              "AcquisitionToken":"7212fc97-4a63-4d89-b054-348ba49196e1",
              "RetryCount":2,
              "Retries":3
            }
            """;
        var type = ProbeJson.Default.TimeTickerEntity;
        var first = JsonSerializer.Deserialize(json, type).ShouldNotBeNull();
        var restored = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(first, type), type).ShouldNotBeNull();
        restored.Id.ShouldBe(new Guid("fa964ca7-c2f1-49e2-8f44-bf7a1d95fb94"));
        restored.CreatedAt.ShouldBe(Started.AddHours(-1));
        restored.UpdatedAt.ShouldBe(Started);
        restored.UpdatedAt.Kind.ShouldBe(DateTimeKind.Utc);
        restored.LockedAt.ShouldBe(Started);
        restored.LeaseUntil.ShouldBe(Started.AddSeconds(30));
        restored.AcquisitionToken.ShouldBe(Token);
        restored.Status.ShouldBe(TickerStatus.Queued);
        restored.LockHolder.ShouldBe("worker-a");
        restored.RetryCount.ShouldBe(2);

        var projected = MappingExtensions.ForQueueTimeTickers<TimeTickerEntity>()
            .Compile(preferInterpretation: true)(restored);
        projected.Status.ShouldBe(restored.Status);
        projected.AcquisitionToken.ShouldBe(Token);
        projected.RetryCount.ShouldBe(2);
    }

    [Test]
    [Arguments(TickerStatus.Done)]
    [Arguments(TickerStatus.Failed)]
    [Arguments(TickerStatus.Cancelled)]
    public void TypedTerminalStateCanBeMappedWithoutSerializingRequestBytes(TickerStatus status)
    {
        var state = new TimeState(new Guid("94be1c42-5c88-4eaf-bfc6-9f01720f5d25"),
            status, Started.AddSeconds(5), 1, 5000, status == TickerStatus.Failed ? "synthetic" : null);
        var json = JsonSerializer.SerializeToUtf8Bytes(state, ProbeJson.Default.TimeState);
        var job = JsonSerializer.Deserialize(json, ProbeJson.Default.TimeTickerEntity).ShouldNotBeNull();
        job.Id.ShouldBe(state.Id);
        job.Status.ShouldBe(status);
        job.ExecutedAt.ShouldBe(state.ExecutedAt);
        job.RetryCount.ShouldBe(state.RetryCount);
        job.ElapsedTime.ShouldBe(state.ElapsedTime);
        job.ExceptionMessage.ShouldBe(state.ExceptionMessage);
        job.Request.ShouldBeNull();
        byte[] request = [0, 255, 128, 0, 31];
        job.Request = request;
        job.Request.ShouldBeSameAs(request);
    }

    [Test]
    public void CronDefinitionAndOccurrenceRetainVersionAndAcquisitionIdentity()
    {
        var type = ProbeJson.Default;
        const string json = """
            {
              "Id":"11e42c75-7f2a-41bb-97a5-e89171d3bf4a",
              "Function":"synthetic-cron",
              "Expression":"0 */5 * * * *",
              "CreatedAt":"2026-12-20T10:00:00Z",
              "SchedulePolicyVersion":4,
              "DefinitionRevision":7,
              "TimeZoneId":"UTC"
            }
            """;
        var cron = JsonSerializer.Deserialize(json, type.CronTickerEntity).ShouldNotBeNull();
        var occurrence = new Occurrence
        {
            Id = new Guid("bb8a84f3-b04d-4854-a68d-b8d21236ad4f"),
            CronTickerId = cron.Id, CronTicker = cron, DefinitionRevision = cron.DefinitionRevision,
            ExecutionTime = Started.AddMinutes(5), Status = TickerStatus.InProgress,
            LockHolder = "worker-a", AcquisitionToken = Token, LeaseUntil = Started.AddMinutes(6),
            RetryCount = 1, RequestOverride = [0, 255, 128]
        };
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(occurrence, type.Occurrence);
        var restored = JsonSerializer.Deserialize(jsonBytes, type.Occurrence).ShouldNotBeNull();
        restored.Id.ShouldBe(occurrence.Id);
        restored.CronTickerId.ShouldBe(new Guid("11e42c75-7f2a-41bb-97a5-e89171d3bf4a"));
        restored.DefinitionRevision.ShouldBe(7L);
        restored.CronTicker.CreatedAt.ShouldBe(Started);
        restored.CronTicker.SchedulePolicyVersion.ShouldBe(4L);
        restored.Status.ShouldBe(TickerStatus.InProgress);
        restored.AcquisitionToken.ShouldBe(Token);
        restored.LeaseUntil.ShouldBe(occurrence.LeaseUntil);
        restored.ExecutionTime.Kind.ShouldBe(DateTimeKind.Utc);
        restored.LockHolder.ShouldBe("worker-a");
        restored.RetryCount.ShouldBe(1);
        restored.RequestOverride.ShouldBe(occurrence.RequestOverride);
        var queue = MappingExtensions.ForQueueCronTickerOccurrence<Occurrence, CronTickerEntity>()
            .Compile(preferInterpretation: true)(restored);
        queue.AcquisitionToken.ShouldBe(Token);
        queue.CronTicker.DefinitionRevision.ShouldBe(7L);
        var latest = MappingExtensions.ForLatestQueuedCronTickerOccurrence<Occurrence, CronTickerEntity>()
            .Compile(preferInterpretation: true)(restored);
        latest.ExecutionTime.ShouldBe(occurrence.ExecutionTime);
        latest.CronTicker.Expression.ShouldBe(cron.Expression);
        var definition = MappingExtensions.ForCronTickerExpressions<CronTickerEntity>()
            .Compile(preferInterpretation: true)(restored.CronTicker);
        definition.TimeZoneId.ShouldBe("UTC");
        definition.SchedulePolicyVersion.ShouldBe(4L);
    }

    [Test]
    public void TimeAndCronDefinitionsRequireSeparateTrustedPartitionBinding()
    {
        // [JsonIgnore] drops ApplicationNamespaceKey. Never use deserialized
        // state by itself to choose a host store or determine tenant access.
        const string partition = "synthetic-partition";
        var type = ProbeJson.Default;
        var time = new TimeTickerEntity { ApplicationNamespaceKey = partition };
        var cron = new CronTickerEntity { ApplicationNamespaceKey = partition };
        var timeBytes = JsonSerializer.SerializeToUtf8Bytes(time, type.TimeTickerEntity);
        var cronBytes = JsonSerializer.SerializeToUtf8Bytes(cron, type.CronTickerEntity);
        JsonSerializer.Deserialize(timeBytes, type.TimeTickerEntity).ShouldNotBeNull()
            .ApplicationNamespaceKey.ShouldNotBe(partition);
        JsonSerializer.Deserialize(cronBytes, type.CronTickerEntity).ShouldNotBeNull()
            .ApplicationNamespaceKey.ShouldNotBe(partition);
    }

    [Test]
    public void InvalidAcquisitionTokenCannotBeSilentlyAccepted()
    {
        Should.Throw<JsonException>(() =>
            JsonSerializer.Deserialize("""{"AcquisitionToken":"bad"}""", ProbeJson.Default.TimeTickerEntity));
    }
}
