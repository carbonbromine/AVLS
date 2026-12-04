using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Tests.Runtime;

/// <summary>Runtime coordination lifecycle and failure counterexamples.</summary>
public sealed class RuntimeLifecycleTests
{
    /// <summary>F07/F16: same-instant feedback is bounded and unfinished work survives.</summary>
    [Fact]
    public void SameInstantBudgetRequiresExplicitContinuation()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("loop"));
        var owner = config.RegisterOwner(p, new NamespaceId("loop"));
        var count = config.RegisterJson(owner, new SymbolName("count"), 0);
        OperationKey<int>? loop = null;
        loop = config.RegisterJsonOperation<int>(p, new SymbolName("loop"),
            OperationUse.External | OperationUse.Deferred, (ctx, n) =>
            {
                ctx.Write(count, ctx.ReadCurrent(count) + 1);
                if (n > 1) ctx.Defer(loop!, n - 1);
                return true;
            });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero, maxWorkPerInstant: 2, maxMicrosteps: 2);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(loop, 5).Outcome);
        var target = new LogicalInstant(10);
        Assert.Equal(AdvanceOutcome.BudgetExhausted, runtime.AdvanceTo(target).Outcome);
        Assert.Equal(2, runtime.Snapshot.Read(count));
        Assert.Equal(LogicalInstant.Zero, runtime.Snapshot.Now);
        Assert.Single(runtime.View.Pending);
        Assert.Equal(AdvanceOutcome.BudgetExhausted, runtime.AdvanceTo(target).Outcome);
        Assert.Equal(4, runtime.Snapshot.Read(count));
        Assert.Equal(AdvanceOutcome.Reached, runtime.AdvanceTo(target).Outcome);
        Assert.Equal(5, runtime.Snapshot.Read(count));
        Assert.Empty(runtime.View.Pending);
        Assert.Equal(target, runtime.Snapshot.Now);
    }

    /// <summary>F16: a terminal rejection settles only the work, not the failed business draft.</summary>
    [Fact]
    public void TerminalRejectionAndExplicitFaultSettlement()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("a"));
        var owner = config.RegisterOwner(p, new NamespaceId("a"));
        var key = config.RegisterJson(owner, new SymbolName("value"), 0);
        var terminal = config.RegisterJsonOperation<int>(p, new SymbolName("terminal"), OperationUse.External,
            (ctx, value) => { ctx.Write(key, value); ctx.RecordJsonFact(new SymbolName("failed"), value); return false; },
            rejectIsTerminal: true);
        var fault = config.RegisterJsonOperation<int>(p, new SymbolName("fault"), OperationUse.External,
            (ctx, value) => { ctx.Write(key, value); throw new InvalidOperationException("failure"); });
        var good = config.RegisterJsonOperation<int>(p, new SymbolName("good"), OperationUse.External,
            (ctx, value) => { ctx.Write(key, value); return true; });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        var rejected = runtime.Admit(terminal, 9);
        var result = runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceOutcome.Reached, result.Outcome);
        Assert.Equal(TransactionOutcome.Rejected, Assert.Single(result.Work).Result.Outcome);
        Assert.True(result.Work[0].Settled);
        Assert.Equal(0, runtime.Snapshot.Read(key));
        Assert.Empty(runtime.View.Facts);
        Assert.Equal(rejected.Work, runtime.View.LastSettlement!.Work);
        var admitted = runtime.Admit(fault, 10);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(good, 11).Outcome);
        Assert.Equal(AdvanceOutcome.Faulted, runtime.AdvanceTo(new LogicalInstant(5)).Outcome);
        Assert.Equal(AdvanceOutcome.Blocked, runtime.AdvanceTo(new LogicalInstant(5)).Outcome);
        Assert.Equal(admitted.Work, runtime.Block!.Work);
        Assert.Equal(2, runtime.View.Pending.Length);
        Assert.True(runtime.SettleBlocked(admitted.Work!.Value, "operator-approved terminal disposition"));
        Assert.Equal(admitted.Work, runtime.View.LastSettlement!.Work);
        Assert.Equal(0, runtime.Snapshot.Read(key));
        Assert.Equal(AdvanceOutcome.Reached, runtime.AdvanceTo(new LogicalInstant(5)).Outcome);
        Assert.Equal(11, runtime.Snapshot.Read(key));
    }

    /// <summary>F16: explicit retry processes the retained input exactly once after a controlled fault is repaired.</summary>
    [Fact]
    public void RetryRetainsWorkIdentityAndConsumesExactlyOnce()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("a"));
        var owner = config.RegisterOwner(p, new NamespaceId("a"));
        var key = config.RegisterJson(owner, new SymbolName("count"), 0);
        // Fault-injection switch belongs to the test fixture, not a simulated domain state.
        var injectFault = true;
        var command = config.RegisterJsonOperation<int>(p, new SymbolName("retry"), OperationUse.External,
            (ctx, n) =>
            {
                ctx.Write(key, ctx.ReadCurrent(key) + n);
                if (injectFault) throw new InvalidOperationException("injected failure");
                return true;
            });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        var accepted = runtime.Admit(command, 1);
        Assert.Equal(AdvanceOutcome.Faulted, runtime.AdvanceTo(LogicalInstant.Zero).Outcome);
        Assert.Equal(0, runtime.Snapshot.Read(key));
        Assert.Equal(accepted.Work, Assert.Single(runtime.View.Pending).Id);
        injectFault = false;
        Assert.True(runtime.RetryBlocked());
        Assert.Equal(accepted.Work, runtime.LastRecovery!.Work);
        Assert.Equal(AdvanceOutcome.Reached, runtime.AdvanceTo(LogicalInstant.Zero).Outcome);
        Assert.Equal(1, runtime.Snapshot.Read(key));
        Assert.Empty(runtime.View.Pending);
        Assert.Equal(AdvanceOutcome.Reached, runtime.AdvanceTo(LogicalInstant.Zero).Outcome);
        Assert.Equal(1, runtime.Snapshot.Read(key));
    }

    /// <summary>F13/SP05: local state versions, rather than unrelated global revision, determine input validity.</summary>
    [Fact]
    public void LocalPreconditionsAcceptUnrelatedChangesAndRejectStaleResults()
    {
        var config = new RuntimeConfiguration();
        var a = config.RegisterParticipant(new NamespaceId("a"));
        var b = config.RegisterParticipant(new NamespaceId("b"));
        var ownA = config.RegisterOwner(a, new NamespaceId("a"));
        var ownB = config.RegisterOwner(b, new NamespaceId("b"));
        var relevant = config.RegisterJson(ownA, new SymbolName("result"), 0);
        var unrelated = config.RegisterJson(ownB, new SymbolName("counter"), 0);
        var resultCommand = config.RegisterJsonOperation<int>(a, new SymbolName("result"), OperationUse.External,
            (ctx, value) => { ctx.Write(relevant, value); return true; });
        var change = config.RegisterJsonOperation<int>(b, new SymbolName("change"), OperationUse.External,
            (ctx, value) => { ctx.Write(unrelated, value); return true; });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        var token = runtime.Snapshot.VersionOf(relevant);
        var first = runtime.Admit(resultCommand, 10, new LogicalInstant(5), preconditions: [token]);
        Assert.Equal(AdmissionOutcome.Accepted, first.Outcome);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(change, 3, new LogicalInstant(2)).Outcome);
        var duplicate = runtime.Admit(resultCommand, 99, new LogicalInstant(6), preconditions: [token]);
        Assert.Equal(AdmissionOutcome.Accepted, duplicate.Outcome);
        var result = runtime.AdvanceTo(new LogicalInstant(6));
        Assert.Equal(AdvanceOutcome.Reached, result.Outcome);
        Assert.Equal(10, runtime.Snapshot.Read(relevant));
        Assert.Equal(3, runtime.Snapshot.Read(unrelated));
        Assert.Equal(TransactionOutcome.Committed, result.Work.Single(w => w.Id == first.Work).Result.Outcome);
        Assert.Equal(TransactionOutcome.Conflict, result.Work.Single(w => w.Id == duplicate.Work).Result.Outcome);
        Assert.Empty(runtime.View.Pending);
    }

    /// <summary>F16: cancellation is distinct from cancellation of an already accepted work item.</summary>
    [Fact]
    public void CancellationAndClosePreserveCommittedHistory()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("a"));
        var own = config.RegisterOwner(p, new NamespaceId("a"));
        var key = config.RegisterJson(own, new SymbolName("value"), 0);
        var op = config.RegisterJsonOperation<int>(p, new SymbolName("write"), OperationUse.External,
            (ctx, v) => { ctx.Write(key, v); return true; });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Equal(AdmissionOutcome.Cancelled, runtime.Admit(op, 1, cancellationToken: cancelled.Token).Outcome);
        Assert.Equal(Revision.Zero, runtime.Snapshot.Revision);
        using var waiter = new CancellationTokenSource();
        var accepted = runtime.Admit(op, 2, cancellationToken: waiter.Token);
        waiter.Cancel();
        Assert.Equal(AdmissionOutcome.Accepted, accepted.Outcome);
        Assert.Equal(AdvanceOutcome.Cancelled, runtime.AdvanceTo(LogicalInstant.Zero, cancelled.Token).Outcome);
        Assert.Single(runtime.View.Pending);
        Assert.Equal(AdvanceOutcome.Reached, runtime.AdvanceTo(LogicalInstant.Zero).Outcome);
        Assert.Equal(2, runtime.Snapshot.Read(key));
        Assert.False(runtime.CancelPending(accepted.Work!.Value));
        var future = runtime.Admit(op, 3, new LogicalInstant(10));
        Assert.True(runtime.CancelPending(future.Work!.Value));
        Assert.Equal(TransactionOutcome.Cancelled, runtime.View.LastSettlement!.Outcome);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(op, 4, new LogicalInstant(20)).Outcome);
        var close = runtime.Close();
        Assert.Single(close.Pending);
        Assert.Equal(AdmissionOutcome.Closed, runtime.Admit(op, 5).Outcome);
        Assert.Equal(AdvanceOutcome.Closed, runtime.AdvanceTo(new LogicalInstant(30)).Outcome);
        Assert.Equal(2, runtime.Snapshot.Read(key));
        Assert.Single(runtime.View.Pending);
    }

    /// <summary>F16: ingress capacity limits simultaneous not-yet-accepted requests.</summary>
    [Fact]
    public async Task BoundedIngressReturnsBackpressureBeforeAcceptance()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("a"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var op = config.RegisterOperation<int>(p, new SymbolName("write"), OperationUse.External, (_, _) => true,
            v =>
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                return BitConverter.GetBytes(v);
            }, bytes => BitConverter.ToInt32(bytes));
        var runtime = new RuntimeCore(config, LogicalInstant.Zero, maxIngress: 1);
        var first = Task.Run(() => runtime.Admit(op, 1));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(AdmissionOutcome.Backpressure, runtime.Admit(op, 2).Outcome);
            Assert.Empty(runtime.View.Pending);
        }
        finally { release.Set(); }
        Assert.Equal(AdmissionOutcome.Accepted, (await first.WaitAsync(TimeSpan.FromSeconds(10))).Outcome);
        Assert.Single(runtime.View.Pending);
    }

    /// <summary>F16: pending capacity backpressure and transaction rollback never discard accepted work.</summary>
    [Fact]
    public void PendingCapacityFaultRetainsOriginalWork()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("a"));
        var follow = config.RegisterJsonOperation<int>(p, new SymbolName("follow"), OperationUse.Deferred, (_, _) => true);
        var op = config.RegisterJsonOperation<int>(p, new SymbolName("work"), OperationUse.External, (ctx, v) =>
        {
            ctx.Defer(follow, v);
            ctx.Defer(follow, v);
            return true;
        });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero, maxPending: 1);
        var accepted = runtime.Admit(op, 1);
        Assert.Equal(AdmissionOutcome.Backpressure, runtime.Admit(op, 2).Outcome);
        Assert.Equal(AdvanceOutcome.Faulted, runtime.AdvanceTo(LogicalInstant.Zero).Outcome);
        Assert.Equal(accepted.Work, Assert.Single(runtime.View.Pending).Id);
    }
}
