using System.Diagnostics;
using System.Text;
using AeroDB.Sable;
using Shouldly;
using TickerQ.Utilities.Enums;
using TickerQ.Utilities.Models;
using TUnit.Core;

namespace AeroDB.TickerQ.Tests;

public partial class ProviderTests
{
    [Test]
    public async Task CompetingWorkersDrainBacklog()
    {
        await using var store = await Embedded();
        await Drain(store, store, 12);
    }

    private static async Task Drain(IDocumentStore first, IDocumentStore second, int count)
    {
        var clock = new Clock();
        var left = Node(first, clock, "left", "backlog");
        var right = Node(second, clock, "right", "backlog");
        await Activate(left);
        var jobs = Enumerable.Range(0, count).Select(_ => Job(clock)).ToArray();
        (await left.AddTimeTickers(jobs)).ShouldBe(count);
        var timings = new List<double>();
        var watch = Stopwatch.StartNew();
        foreach (var job in jobs)
        {
            var start = Stopwatch.GetTimestamp();
            var claims = await Task.WhenAll(left.AcquireImmediateTimeTickersAsync([job.Id]),
                right.AcquireImmediateTimeTickersAsync([job.Id]));
            var winner = claims.SelectMany(x => x).Single();
            timings.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            var provider = claims[0].Length == 1 ? left : right;
            var lease = new AcquisitionLease(winner.Id, winner.AcquisitionToken);
            (await provider.TransitionQueuedTimeTickersToInProgressAsync([lease])).Single().ShouldBe(job.Id);
            (await provider.CommitTerminalTickerAsync(Finish(lease))).ShouldBeTrue();
        }
        watch.Stop();
        (await left.GetEarliestTimeTickers()).ShouldBeEmpty();
        (await right.GetTimeTickers(x => x.Status == TickerStatus.Done)).Length.ShouldBe(count);
        timings.Sort();
        var stats = FormattableString.Invariant($"TQ load jobs={count} seconds={watch.Elapsed.TotalSeconds:F2} p95_ms={timings[(int)Math.Ceiling(.95 * count)-1]:F2} jobs_per_second={count/watch.Elapsed.TotalSeconds:F2}\n");
        await Console.OpenStandardOutput().WriteAsync(Encoding.UTF8.GetBytes(stats));
    }
}
