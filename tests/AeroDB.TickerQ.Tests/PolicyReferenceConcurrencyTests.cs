using AeroDB.Sable;
using Shouldly;
using TickerQ.Utilities.Entities;
using TUnit.Core;

namespace AeroDB.TickerQ.Tests;

public partial class ProviderTests
{
    private sealed class PolicyReferenceSaveGate : DocumentSessionListenerBase
    {
        private int _armed;
        private int _entered;
        private readonly TaskCompletionSource<bool> _enteredSave = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseSave = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm() => Volatile.Write(ref _armed, 1);
        public Task WaitForReferenceSave(CancellationToken ct) => _enteredSave.Task.WaitAsync(ct);
        public void Release() => _releaseSave.TrySetResult(true);

        public override async Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken ct)
        {
            if (Volatile.Read(ref _armed) == 1 && Interlocked.CompareExchange(ref _entered, 1, 0) == 0)
            {
                _enteredSave.TrySetResult(true);
                await _releaseSave.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
        }
    }

    private static async Task PolicyDeletionCannotRaceTickerPolicyReference(IDocumentStore store, IDocumentStore other, PolicyReferenceSaveGate gate, bool replace)
    {
        var clock = new Clock();
        var writer = Node(store, clock, "writer", "policy-reference-race-" + replace);
        var remover = Node(other, clock, "remover", "policy-reference-race-" + replace);
        await Activate(writer);
        var policy = await writer.CreateSchedulePolicyAsync(new() { Name = "All days" });
        var ticker = new CronTickerEntity { Id = Guid.NewGuid(), Function = "policy-race", Expression = "* * * * *" };
        if (replace)
            await writer.InsertCronTickers([ticker]);
        ticker.SchedulePolicyName = policy.Name;

        gate.Arm();
        Task write = replace
            ? writer.UpdateCronTickers([ticker])
            : writer.InsertCronTickers([ticker]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await gate.WaitForReferenceSave(timeout.Token);
        (await remover.DeleteSchedulePolicyAsync(policy.Id, policy.Version)).ShouldBeTrue();
        gate.Release();

        await Should.ThrowAsync<InvalidOperationException>(() => write);
        (await writer.GetSchedulePolicyAsync(policy.Id)).ShouldBeNull();
        var saved = await writer.GetCronTickerById(ticker.Id);
        if (replace)
            string.IsNullOrEmpty(saved.SchedulePolicyName).ShouldBeTrue();
        else
            saved.ShouldBeNull();
    }
}
