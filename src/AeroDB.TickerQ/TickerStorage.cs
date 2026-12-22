using System.Text.Json.Serialization;
using FluentValidation;

namespace AeroDB.TickerQ;

/// <summary>Partition-local state. External IDs are TickerQ GUIDs, Sable IDs are Snowflakes.</summary>
public sealed class TickerRow : SableDocument, IVersioned
{
    public long Version { get; set; } = 1;
    public string PartitionKey { get; set; } = "";
    public string JobKey { get; set; } = "";
    public string SlotKey { get; set; } = "";
    public string DefinitionKey { get; set; } = "";
    public string Category { get; set; } = "";
    public int JobStatus { get; set; }
    public long DueTicks { get; set; }
    public long LeaseTicks { get; set; }
    public long ExecutedTicks { get; set; }
    public string PolicyKey { get; set; } = "";
    public string RootKey { get; set; } = "";
    public bool HasChildren { get; set; }
    public long OrderHigh { get; set; }
    public long OrderLow { get; set; }
    public byte[] Metadata { get; set; } = [];
    public byte[] Payload { get; set; } = [];
    public bool HasPayload { get; set; }
}

/// <summary>One durable startup fence per scheduler partition.</summary>
public sealed class TickerEpoch : SableDocument, IVersioned
{
    public long Version { get; set; } = 1;
    public string PartitionKey { get; set; } = "";
    public long Generation { get; set; }
    public bool Active { get; set; }
    public string Checkpoint { get; set; } = "";
}

[JsonSerializable(typeof(TickerRow))]
[JsonSerializable(typeof(TickerEpoch))]
internal partial class StoreJson : JsonSerializerContext;

internal sealed class RowRules : AbstractValidator<TickerRow>
{
    public RowRules()
    {
        RuleFor(x => x.Id).GreaterThan(0);
        RuleFor(x => x.Version).GreaterThan(0);
        RuleFor(x => x.PartitionKey).NotEmpty();
        RuleFor(x => x.JobKey).NotEmpty();
        RuleFor(x => x.SlotKey).NotEmpty();
        RuleFor(x => x.Category).Must(c => c is "time" or "cron" or "occ" or "node" or "command" or "policy" or "log");
        RuleFor(x => x.Metadata).NotEmpty();
        RuleFor(x => x.Payload).NotNull();
        RuleFor(x => x.JobStatus).Must((row, status) => row.Category switch
        {
            "command" => Enum.IsDefined((TickerQControlCommandStatus)status),
            "time" or "occ" or "cron" => Enum.IsDefined((TickerStatus)status),
            _ => status == 0
        });
        RuleFor(x => x.DueTicks).InclusiveBetween(0L, DateTime.MaxValue.Ticks);
        RuleFor(x => x.LeaseTicks).InclusiveBetween(0L, DateTime.MaxValue.Ticks);
    }
}

internal sealed class EpochRules : AbstractValidator<TickerEpoch>
{
    public EpochRules()
    {
        RuleFor(x => x.Id).GreaterThan(0);
        RuleFor(x => x.PartitionKey).NotEmpty();
        RuleFor(x => x.Generation).GreaterThan(0);
        RuleFor(x => x.Version).GreaterThan(0);
    }
}

/// <summary>Register before initializing a host-owned Sable store.</summary>
public static class TickerSchema
{
    public static void Configure(StoreOptions options, string prefix = "tickerq")
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrEmpty(prefix) || prefix.Length > 48 || prefix[0] is < 'a' or > 'z'
            || prefix.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_')))
            throw new ArgumentException("Invalid table prefix.", nameof(prefix));
        var jobs = options.Schema.For<TickerRow>();
        jobs.UseOptimisticConcurrency = true;
        jobs.TableName(prefix + "_job")
            .UniqueIndex(x => new { x.PartitionKey, x.JobKey })
            .UniqueIndex(x => new { x.PartitionKey, x.SlotKey })
            .Index(x => new { x.PartitionKey, x.Category, x.JobStatus, x.DueTicks })
            .Index(x => new { x.PartitionKey, x.Category, x.JobStatus, x.LeaseTicks })
            .Index(x => new { x.PartitionKey, x.DefinitionKey })
            .Index(x => new { x.PartitionKey, x.RootKey })
            .Index(x => new { x.PartitionKey, x.PolicyKey })
            .Index(x => new { x.PartitionKey, x.Category, x.JobStatus, x.ExecutedTicks, x.OrderHigh, x.OrderLow });
        var epochs = options.Schema.For<TickerEpoch>();
        epochs.UseOptimisticConcurrency = true;
        epochs.TableName(prefix + "_epoch").UniqueIndex(x => x.PartitionKey);
    }
}
