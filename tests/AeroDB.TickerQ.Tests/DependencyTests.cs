using AeroDB.Sable;
using Shouldly;
using TickerQ.Utilities.Entities;
using TickerQ.Utilities.Enums;
using TickerQ.Utilities.Models;
using TUnit.Core;

namespace AeroDB.TickerQ.Tests;

public partial class ProviderTests
{
    [Test]
    public async Task InvalidGraphsAreRejectedBeforeCommit()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var p = Node(store, clock);
        await Activate(p);
        var graph = Chain(Guid.NewGuid());
        graph.Children.Single().Children = [graph];
        await Should.ThrowAsync<ArgumentException>(() => p.AddTimeTickers([graph]));
        graph.Children.Single().Children = [];
        graph.Children.Single().RunCondition = RunCondition.InProgress;
        await Should.ThrowAsync<NotSupportedException>(() => p.AddTimeTickers([graph]));
        (await p.GetTimeTickers(x => true)).ShouldBeEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ChainIsOneUnitForOwnershipAndRetention(bool expire)
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var p = Node(store, clock);
        await Activate(p);
        var graph = Chain(Guid.NewGuid());
        graph.ExecutionTime = clock.UtcNow;
        var child = graph.Children.Single();
        child.Request = [4, 0, 255];
        await p.AddTimeTickers([graph]);
        (await p.AcquireImmediateTimeTickersAsync([child.Id])).ShouldBeEmpty();
        await Should.ThrowAsync<InvalidOperationException>(() => p.RemoveTimeTickers([child.Id]));
        var acquired = (await p.AcquireImmediateTimeTickersAsync([graph.Id])).Single();
        acquired.Children.Single().Request.ShouldBe(child.Request);
        var lease = new AcquisitionLease(graph.Id, acquired.AcquisitionToken);
        (await p.TransitionQueuedTimeTickersToInProgressAsync([lease])).Single().ShouldBe(graph.Id);
        var command = new InternalFunctionContext
        {
            Type = TickerType.TimeTicker, TickerId = child.Id, ParentId = graph.Id, ChainRootId = graph.Id,
            ChainGeneration = acquired.ChainGeneration, AcquisitionToken = acquired.AcquisitionToken
        };
        command.SetProperty(x => x.Status, TickerStatus.InProgress);
        (await p.UpdateTimeTicker(command)).ShouldBe(0);
        var finish = Finish(lease);
        finish.RetainsChainLease = true;
        finish.SetProperty(x => x.ExecutedAt, clock.UtcNow);
        (await p.CommitTerminalTickerAsync(finish)).ShouldBeTrue();
        (await p.ReleaseChainLeaseAsync(new(graph.Id, Guid.NewGuid()))).ShouldBe(0);
        (await p.UpdateTimeTicker(command)).ShouldBe(1);
        var future = clock.UtcNow.AddMinutes(2);
        var cutoffs = new RetentionCutoffs(future, null, null, null);
        (await p.DeleteEligibleTimeTickerChainsAsync(cutoffs, 2, default)).Deleted.ShouldBe(0);
        command.SetProperty(x => x.Status, TickerStatus.Done);
        if (expire)
        {
            clock.UtcNow = clock.UtcNow.AddSeconds(31);
            (await p.RecoverStaleTickers(1)).CancelledTimeTickers.ShouldBe(1);
            (await p.GetTimeTickerById(child.Id)).Status.ShouldBe(TickerStatus.Cancelled);
            (await p.DeleteEligibleTimeTickerChainsAsync(cutoffs, 2, default)).Deleted.ShouldBe(0);
            cutoffs = new(future, null, future, null);
        }
        else
        {
            (await p.CommitTerminalTickerAsync(command)).ShouldBeTrue();
            (await p.ReleaseChainLeaseAsync(lease)).ShouldBe(1);
        }
        (await p.CommitTerminalTickerAsync(command)).ShouldBeFalse();
        (await p.DeleteEligibleTimeTickerChainsAsync(cutoffs, 2, default)).Deleted.ShouldBe(2);
        (await p.GetTimeTickers(x => true)).ShouldBeEmpty();
    }

    [Test]
    public async Task RetentionCannotCrossPartitionsOrDeleteDefinitions()
    {
        await using var store = await Embedded();
        var clock = new Clock();
        var first = Node(store, clock);
        var second = Node(store, clock, partition: "another");
        var definition = new CronTickerEntity { Id = Guid.NewGuid(), Function = "test", Expression = "* * * * *" };
        foreach (var node in new[] { first, second })
        {
            await Activate(node);
            await node.InsertCronTickers([definition]);
            var ctx = new InternalManagerContext(definition.Id) { DefinitionRevision = definition.DefinitionRevision };
            var item = (await node.QueueCronTickerOccurrences((clock.UtcNow, [ctx])).ToListAsync()).Single();
            var lease = new AcquisitionLease(item.Id, item.AcquisitionToken);
            (await node.TransitionQueuedCronOccurrencesToInProgressAsync([lease])).Single().ShouldBe(item.Id);
            var done = Finish(lease, TickerType.CronTickerOccurrence);
            done.SetProperty(x => x.ExecutedAt, clock.UtcNow);
            (await node.CommitTerminalTickerAsync(done)).ShouldBeTrue();
        }
        var cutoffs = new RetentionCutoffs(clock.UtcNow.AddSeconds(1), null, null, null);
        (await first.DeleteEligibleCronTickerOccurrencesAsync(cutoffs, 1)).Deleted.ShouldBe(1);
        (await first.GetCronTickerById(definition.Id)).ShouldNotBeNull();
        (await second.GetAllCronTickerOccurrences(x => true)).Single().Status.ShouldBe(TickerStatus.Done);
    }
}
