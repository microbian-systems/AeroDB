using AeroDB.Sable;
using Shouldly;
using TickerQ.Utilities.Models;
using TUnit.Core;

namespace AeroDB.TickerQ.Tests;

public partial class ProviderTests
{
    [Test]
    public async Task RetentionUsesStrictCutoffAndTies()
    {
        await using var store = await Embedded();
        await Retention(store);
    }

    private static async Task Retention(IDocumentStore store)
    {
        var clock = new Clock();
        var p = Node(store, clock, partition: "retain");
        await Activate(p);
        var jobs = Enumerable.Range(0, 4).Select(_ => Job(clock)).ToArray();
        await p.AddTimeTickers(jobs);
        foreach (var job in jobs.Take(3))
        {
            var claimed = (await p.AcquireImmediateTimeTickersAsync([job.Id])).Single();
            var lease = new AcquisitionLease(job.Id, claimed.AcquisitionToken);
            await p.TransitionQueuedTimeTickersToInProgressAsync([lease]);
            var finish = Finish(lease);
            finish.SetProperty(x => x.ExecutedAt, clock.UtcNow);
            (await p.CommitTerminalTickerAsync(finish)).ShouldBeTrue();
        }
        (await p.DeleteEligibleTimeTickerChainsAsync(new(clock.UtcNow, null, null, null), 1, default)).Deleted.ShouldBe(0);
        var cutoffs = new RetentionCutoffs(clock.UtcNow.AddTicks(1), null, null, null);
        var cursor = RetentionCursor.Start;
        var sorted = jobs.Take(3).Select(j => j.Id).Order().ToArray();
        for (int i = 0; i < 3; i++)
        {
            var page = await p.DeleteEligibleTimeTickerChainsAsync(cutoffs, 1, cursor);
            page.Deleted.ShouldBe(1);
            page.HasMore.ShouldBe(i != 2);
            cursor = page.NextCursor;
            (await p.GetTimeTickerById(sorted[i])).ShouldBeNull();
        }
        cursor.HasValue.ShouldBeFalse();
        (await p.GetTimeTickers(x => true)).Single().Id.ShouldBe(jobs[3].Id);
    }
}
