using AeroDB.Sable;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using TickerQ.DependencyInjection;
using TickerQ.Utilities;
using TickerQ.Utilities.Base;
using TickerQ.Utilities.Cluster;
using TickerQ.Utilities.Entities;
using TickerQ.Utilities.Enums;
using TickerQ.Utilities.Interfaces;
using TickerQ.Utilities.Models;
using TUnit.Core;

namespace AeroDB.TickerQ.Tests;

public partial class ProviderTests
{
    [Test]
    public async Task Pilot()
    {
        var suffix = Environment.GetEnvironmentVariable("AERODB_TICKERQ_PROBE");
        if (suffix == null) { Skip.Test("Explicit pilot opt-in required via verify-pilot.ps1."); return; }
        var jobId = Guid.ParseExact(suffix, "N");
        suffix.ShouldBe(jobId.ToString("N"));
        var phase = Environment.GetEnvironmentVariable("AERODB_TICKERQ_PHASE");
        var user = Console.ReadLine() ?? throw new InvalidOperationException();
        var password = Console.ReadLine() ?? throw new InvalidOperationException();
        async Task<IDocumentStore> Open(bool initialize, IDocumentSessionListener? listener = null)
        {
            var store = Documents.For(o =>
            {
                o.Namespace = "local_pilot_probe";
                o.Database = "persistence";
                o.Endpoint = "ws://127.0.0.1:18002";
                o.Username = user;
                o.Password = password;
                o.Schema.AutoCreate = initialize;
                if (listener != null) o.Listeners.Add(listener);
                o.ProjectionBuild.EnsureStateTable = false;
                TickerSchema.Configure(o, "tq_" + suffix);
            });
            await store.InitializeAsync();
            return store;
        }
        await using var first = await Open(phase == "seed");
        var clock = new Clock();
        var provider = Node(first, clock, "worker1", "crash");
        if (phase == "seed")
        {
            await using var second = await Open(false);
            await Isolated(first);
            await SlotRollback(first);
            await Commands(first, second);
            await Retention(first);
            await ExerciseRecovery(first, second);
            await Race(first, second);
            await RaceCronSlot(first, second);
            // An embedded store serializes its write transactions. Exercise
            // these interleavings with independent server connections.
            foreach (var scenario in new Func<IDocumentStore, IDocumentStore, PauseFirstTickerRowDeletion, Task>[]
            {
                StaleNodePruneDoesNotDeleteHeartbeatRefreshedAfterCandidateScan,
                StaleLogPruneDoesNotDeleteArchiveRefreshedAfterCandidateScan,
                RetentionKeepsTheEntireChainWhenAChildGetsALeaseAfterCandidateScan
            })
            {
                var gate = new PauseFirstTickerRowDeletion();
                await using var paused = await Open(false, gate);
                await scenario(paused, second, gate);
            }
            foreach (var replace in new[] { false, true })
            {
                var gate = new PolicyReferenceSaveGate();
                await using var paused = await Open(false, gate);
                await PolicyDeletionCannotRaceTickerPolicyReference(paused, second, gate, replace);
            }
            if (Environment.GetEnvironmentVariable("AERODB_TICKERQ_LOAD") == "on") await Drain(first, second, 100);
            await Activate(provider);
            var orphan = Job(clock);
            orphan.Id = jobId;
            await provider.AddTimeTickers([orphan]);
            var active = (await provider.AcquireImmediateTimeTickersAsync([jobId])).Single();
            (await provider.TransitionQueuedTimeTickersToInProgressAsync([new(jobId, active.AcquisitionToken)])).Single().ShouldBe(jobId);
            await SeedTimers(first, jobId);
            // The wrapper terminates this process here, without releasing the lease.
            await Console.OpenStandardOutput().WriteAsync("TQ ready\n"u8.ToArray());
            await Task.Delay(TimeSpan.FromSeconds(45));
            throw new TimeoutException();
        }
        if (phase == "execute")
        {
            var replacement = Node(first, clock, "worker2", "crash");
            clock.UtcNow = clock.UtcNow.AddSeconds(31);
            (await replacement.RecoverStaleTickers(1)).RestartedTimeTickers.ShouldBe(1);
            var acquired = (await replacement.AcquireImmediateTimeTickersAsync([jobId])).Single();
            var lease = new AcquisitionLease(jobId, acquired.AcquisitionToken);
            (await replacement.TransitionQueuedTimeTickersToInProgressAsync([lease])).Single().ShouldBe(jobId);
            (await replacement.CommitTerminalTickerAsync(Finish(lease))).ShouldBeTrue();
        }
        else if (phase == "verify")
            (await provider.GetTimeTickerById(jobId)).Status.ShouldBe(TickerStatus.Done);
        else throw new InvalidOperationException();
        await using var control = await Open(false);
        await RunScheduler(first, control, jobId, phase == "execute");
        Console.WriteLine("TQ " + phase + " passed");
    }

    [Test]
    public async Task RegisteredSchedulerAcquiresPersistedJobsAndSharesTheLogStore()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AERODB_TICKERQ_LICENSE")))
        {
            Skip.Test("Set AERODB_TICKERQ_LICENSE to the offline certificate path.");
            return;
        }
        await using var store = await Embedded();
        var id = Guid.NewGuid();
        await SeedTimers(store, id);
        // Hosted dispatch and graceful shutdown are exercised by both server
        // phases in Pilot. The native embedded driver cannot safely cancel an
        // in-flight callback while background polling services are stopping.
        var builder = Host.CreateApplicationBuilder();
        ConfigureScheduler(builder, store);
        using var host = builder.Build();
        var provider = host.Services.GetRequiredService<ITickerPersistenceProvider<TimeTickerEntity, CronTickerEntity>>()
            .ShouldBeOfType<SableTickerProvider>();
        host.Services.GetRequiredService<ITickerExecutionLogPersistence>().ShouldBeSameAs(provider);
        (await provider.GetReconciliationActivationStateAsync()).Epoch.ShouldBe(1);
        await provider.BeginReconciliationActivationEpochAsync(2);
        await provider.CommitReconciliationActivationEpochAsync(2);
        var acquired = (await provider.AcquireImmediateTimeTickersAsync([id])).Single();
        acquired.Children.Single().Function.ShouldBe("dependent");
        var lease = new AcquisitionLease(id, acquired.AcquisitionToken);
        (await provider.TransitionQueuedTimeTickersToInProgressAsync([lease])).Single().ShouldBe(id);
        (await provider.GetAllCronTickerExpressions()).Single().Function.ShouldBe("missed");
    }

    private static async Task SeedTimers(IDocumentStore store, Guid id)
    {
        var now = DateTime.UtcNow;
        var timer = Node(store, new Clock { UtcNow = now.AddMinutes(-6) }, partition: "runtime");
        await Activate(timer);
        await timer.AddTimeTickers([Chain(id), Cancellable()]);
        var policy = await timer.CreateSchedulePolicyAsync(new() { Name = "all-days" });
        await timer.InsertCronTickers([new()
        {
            Id = Guid.NewGuid(), Function = "missed", SchedulePolicyName = policy.Name,
            Expression = $"{now.AddMinutes(-4).Minute},{now.AddMinutes(-2).Minute} * * * *",
            CatchUpMode = CronCatchUpMode.RunLatest, MissedExecutionAction = MissedExecutionAction.Skip,
            MaximumLateness = TimeSpan.FromMinutes(10)
        }]);
    }

    private static TimeTickerEntity Chain(Guid id) => new()
    {
        Id = id, Function = "verify", ExecutionTime = DateTime.UtcNow.AddSeconds(-1),
        Children = [new() { Id = Guid.NewGuid(), Function = "dependent", RunCondition = RunCondition.OnSuccess }]
    };

    private static TimeTickerEntity Cancellable() => new()
    {
        Id = Guid.NewGuid(), Function = "interrupt", ExecutionTime = DateTime.UtcNow.AddSeconds(1)
    };

    private static void ConfigureScheduler(HostApplicationBuilder builder, IDocumentStore store)
    {
        builder.Logging.ClearProviders();
        builder.Services.AddTickerQ(options =>
        {
            options.ConfigureExecutionLogs(logs =>
            {
                logs.Enabled = true;
                logs.PersistToDatabase = true;
                logs.FlushInterval = TimeSpan.FromMilliseconds(500);
                logs.Redact = _ => "filtered_test_event";
            });
            options.UseApplicationNamespace("runtime").UseReconciliationEpoch(2)
                .UseLicense(Environment.GetEnvironmentVariable("AERODB_TICKERQ_LICENSE")!)
                .IgnoreSeedDefinedCronTickers();
        });
        builder.Services.UseSableTickerStore(store);
    }

    private static async Task RunScheduler(IDocumentStore store, IDocumentStore control, Guid id, bool execute)
    {
        var builder = Host.CreateApplicationBuilder();
        ConfigureScheduler(builder, store);
        var calls = 0;
        var caughtUp = 0;
        int dependent = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.Services.MapTicker("verify", (TickerFunctionContext context, IServiceProvider services, CancellationToken ct) =>
        {
            Interlocked.Increment(ref calls);
            services.GetRequiredService<ILoggerFactory>().CreateLogger("Synthetic").LogWarning("synthetic_unfiltered_marker");
            return Task.CompletedTask;
        });
        builder.Services.MapTicker("missed", (TickerFunctionContext context, IServiceProvider services, CancellationToken ct) =>
        {
            Interlocked.Increment(ref caughtUp);
            return Task.CompletedTask;
        });
        builder.Services.MapTicker("dependent", (TickerFunctionContext context, IServiceProvider services, CancellationToken ct) =>
        {
            Volatile.Read(ref calls).ShouldBe(1);
            Interlocked.Increment(ref dependent);
            return Task.CompletedTask;
        });
        builder.Services.MapTicker("interrupt", async (TickerFunctionContext context, IServiceProvider services, CancellationToken ct) =>
        {
            started.TrySetResult();
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancelled.TrySetResult();
                throw;
            }
        });
        using var host = builder.Build();
        var provider = host.Services.GetRequiredService<ITickerPersistenceProvider<TimeTickerEntity, CronTickerEntity>>()
            .ShouldBeOfType<SableTickerProvider>();
        host.UseTickerQ();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await host.StartAsync(timeout.Token);
        try
        {
            (await provider.GetReconciliationActivationStateAsync()).Epoch.ShouldBe(2L);
            if (!execute) await Task.Delay(1500, timeout.Token);
            while (true)
            {
                var job = await provider.GetTimeTickerById(id, timeout.Token);
                if (job.Status is TickerStatus.Done or TickerStatus.DueDone)
                {
                    if (job.AcquisitionToken == null)
                    {
                        job.Children.Single().Status.ShouldBeOneOf(TickerStatus.Done, TickerStatus.DueDone);
                        break;
                    }
                    await Task.Delay(100, timeout.Token);
                    continue;
                }
                job.Status.ShouldBeOneOf(TickerStatus.Idle, TickerStatus.InProgress, TickerStatus.Queued);
                await Task.Delay(100, timeout.Token);
            }
            calls.ShouldBe(execute ? 1 : 0);
            dependent.ShouldBe(execute ? 1 : 0);
            var remote = Node(control, new Clock { UtcNow = DateTime.UtcNow }, "observer", "runtime", 2);
            var interrupt = (await remote.GetTimeTickers(x => x.Function == "interrupt")).Single();
            if (execute)
            {
                await started.Task.WaitAsync(timeout.Token);
                var owner = await remote.GetExecutionOwnershipAsync(TickerType.TimeTicker, interrupt.Id);
                owner.ShouldNotBeNull();
                (await remote.GetNodesAsync()).ShouldContain(n => n.ExecutionOwnerId == owner.ExecutionOwnerId);
                (await remote.RequestCancellationAsync(new()
                {
                    Id = TickerQClusterIdentity.CancellationCommandId(owner.Type, interrupt.Id, owner.AcquisitionToken),
                    TickerId = interrupt.Id, TickerType = owner.Type, AcquisitionToken = owner.AcquisitionToken,
                    TargetExecutionOwnerId = owner.ExecutionOwnerId, TargetNodeKey = TickerQClusterIdentity.NodeKey(owner.ExecutionOwnerId),
                    RequestedAtUtc = DateTime.UtcNow, ExpiresAtUtc = DateTime.UtcNow.AddSeconds(20)
                })).ShouldBeTrue();
                await cancelled.Task.WaitAsync(timeout.Token);
                // The cancellation handler runs before the scheduler acknowledges
                // the command. Drain both writes before stopping the host.
                while ((await remote.GetTimeTickerById(interrupt.Id, timeout.Token)).Status != TickerStatus.Cancelled ||
                       (await provider.GetPendingCommandsAsync(owner.ExecutionOwnerId, 1, timeout.Token)).Count != 0)
                    await Task.Delay(100, timeout.Token);
            }
            else
            {
                started.Task.IsCompleted.ShouldBeFalse();
                interrupt.Status.ShouldBe(TickerStatus.Cancelled);
            }
            var cron = (await remote.GetAllCronTickerExpressions()).Single();
            var partition = new ReconciliationActivationScope("runtime").RuntimePartition.StorageKey;
            while (execute && Volatile.Read(ref caughtUp) == 0) await Task.Delay(100, timeout.Token);
            caughtUp.ShouldBe(execute ? 1 : 0);
            // TickerQ can acquire the next future occurrence ahead of time.
            // Exactly one past occurrence must exist and have completed.
            // Entering the handler precedes acknowledgement of its terminal write.
            var slots = await remote.GetAllCronTickerOccurrences(x => x.CronTickerId == cron.Id);
            while (execute && slots.Any(x => x.ExecutionTime <= DateTime.UtcNow &&
                       x.Status is TickerStatus.InProgress or TickerStatus.Queued))
            {
                await Task.Delay(150, timeout.Token);
                slots = await remote.GetAllCronTickerOccurrences(x => x.CronTickerId == cron.Id, timeout.Token);
            }
            foreach (var occurrence in slots)
                Console.WriteLine($"TQ occurrence {occurrence.Status} offsetMinutes={(occurrence.ExecutionTime - DateTime.UtcNow).TotalMinutes:F1}");
            var slot = slots.Single(x => x.ExecutionTime <= DateTime.UtcNow);
            slot.Status.ShouldBeOneOf(TickerStatus.Done, TickerStatus.DueDone);
            slot.ExecutionTime.Minute.ShouldBe(int.Parse(cron.Expression.Split(' ')[0].Split(',')[1]));
            ExecutionLogArchive archive;
            while ((archive = await remote.ReadAsync(partition, id, DateTime.UtcNow.Ticks, timeout.Token)) == null)
                await Task.Delay(100, timeout.Token);
            using var gzip = new System.IO.Compression.GZipStream(new MemoryStream(archive.Payload), System.IO.Compression.CompressionMode.Decompress);
            using var bytes = new MemoryStream();
            await gzip.CopyToAsync(bytes, timeout.Token);
            var decoded = System.Text.Encoding.UTF8.GetString(bytes.ToArray());
            decoded.Contains("synthetic_unfiltered_marker", StringComparison.Ordinal).ShouldBeFalse();
            decoded.Contains("filtered_test_event", StringComparison.Ordinal).ShouldBeTrue();
            await host.Services.GetRequiredService<ITickerQHostScheduler>().StopAsync(timeout.Token);
        }
        finally { await host.StopAsync(CancellationToken.None); }
    }

    [Test]
    public async Task ConcurrentClaim()
    {
        await using var store = await Embedded();
        await Race(store, store);
    }

    private static async Task Race(IDocumentStore first, IDocumentStore second)
    {
        var clock = new Clock();
        var a = Node(first, clock, "a", "race");
        var b = Node(second, clock, "b", "race");
        await Activate(a);
        var durations = new List<double>();
        for (var i = 0; i < 10; i++)
        {
            var job = Job(clock);
            await a.AddTimeTickers([job]);
            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<TimeTickerEntity[]> Claim(SableTickerProvider p)
            {
                await barrier.Task;
                return await p.AcquireImmediateTimeTickersAsync([job.Id]);
            }
            var claims = Task.WhenAll(Claim(a), Claim(b));
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            barrier.SetResult();
            var winner = (await claims).SelectMany(x => x).Single();
            durations.Add(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            winner.AcquisitionToken.ShouldNotBeNull();
            (await a.GetTimeTickerById(job.Id)).AcquisitionToken.ShouldBe(winner.AcquisitionToken);
        }
        durations.Sort();
        var stats = FormattableString.Invariant($"TQ paired claims n=10 p50={durations[4]:F1}ms max={durations[9]:F1}ms\n");
        await Console.OpenStandardOutput().WriteAsync(System.Text.Encoding.UTF8.GetBytes(stats));
    }
}
