using AeroDB.Sable;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using TickerQ.DependencyInjection;
using TickerQ.Utilities;
using TickerQ.Utilities.Base;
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
        async Task<IDocumentStore> Open(bool initialize)
        {
            var store = Documents.For(o =>
            {
                o.Namespace = "local_pilot_probe";
                o.Database = "persistence";
                o.Endpoint = "ws://127.0.0.1:18002";
                o.Username = user;
                o.Password = password;
                o.Schema.AutoCreate = initialize;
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
            await ExerciseRecovery(first, second);
            await Race(first, second);
            await Activate(provider);
            var orphan = Job(clock);
            orphan.Id = jobId;
            await provider.AddTimeTickers([orphan]);
            var active = (await provider.AcquireImmediateTimeTickersAsync([jobId])).Single();
            (await provider.TransitionQueuedTimeTickersToInProgressAsync([new(jobId, active.AcquisitionToken)])).Single().ShouldBe(jobId);
            var timer = Node(first, clock, partition: "runtime");
            await Activate(timer);
            await timer.AddTimeTickers([new() { Id = jobId, Function = "verify", ExecutionTime = DateTime.UtcNow.AddSeconds(2) }]);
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
        await RunScheduler(first, jobId, phase == "execute");
        Console.WriteLine("TQ " + phase + " passed");
    }

    [Test]
    public async Task SchedulerDispatch()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AERODB_TICKERQ_LICENSE")))
        {
            Skip.Test("Set AERODB_TICKERQ_LICENSE to the offline certificate path.");
            return;
        }
        await using var store = await Embedded();
        var timer = Node(store, new Clock(), partition: "runtime");
        await Activate(timer);
        var id = Guid.NewGuid();
        await timer.AddTimeTickers([new() { Id = id, Function = "verify", ExecutionTime = DateTime.UtcNow.AddSeconds(-1) }]);
        await RunScheduler(store, id, true);
    }

    private static async Task RunScheduler(IDocumentStore store, Guid id, bool execute)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        var calls = 0;
        builder.Services.AddTickerQ(options =>
        {
            options.UseApplicationNamespace("runtime").UseReconciliationEpoch(2)
                .UseLicense(Environment.GetEnvironmentVariable("AERODB_TICKERQ_LICENSE")!)
                .IgnoreSeedDefinedCronTickers();
        });
        builder.Services.MapTicker("verify", (TickerFunctionContext context, IServiceProvider services, CancellationToken ct) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        });
        builder.Services.UseSableTickerStore(store);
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
                if (job.Status is TickerStatus.Done or TickerStatus.DueDone) break;
                job.Status.ShouldBeOneOf(TickerStatus.Idle, TickerStatus.InProgress, TickerStatus.Queued);
                await Task.Delay(100, timeout.Token);
            }
            calls.ShouldBe(execute ? 1 : 0);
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
