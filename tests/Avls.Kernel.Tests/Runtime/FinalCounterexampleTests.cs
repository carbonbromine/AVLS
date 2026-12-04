using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Tests.Runtime;

/// <summary>Additional public-runtime and internal overflow counterexamples for the Layer 1 gate.</summary>
public sealed class FinalCounterexampleTests
{
    /// <summary>F15: empty runtimes advance independently and reject foreign or missing routes.</summary>
    [Fact]
    public void EmptyRuntimeIsIndependent()
    {
        var a = new RuntimeCore(new RuntimeConfiguration(), LogicalInstant.Zero);
        var b = new RuntimeCore(new RuntimeConfiguration(), LogicalInstant.Zero);
        Assert.NotSame(a.Snapshot.Identity, b.Snapshot.Identity);
        Assert.Equal(AdmissionOutcome.Rejected, a.Client.Admit<int>(null!, 0).Outcome);
        Assert.Equal(AdvanceOutcome.Reached, a.AdvanceTo(new LogicalInstant(7)).Outcome);
        Assert.Equal(new Revision(1), a.Snapshot.Revision);
        Assert.Equal(Revision.Zero, b.Snapshot.Revision);
        Assert.Equal(LogicalInstant.Zero, b.Snapshot.Now);
        Assert.Empty(a.Close().Pending);
        Assert.Equal(AdvanceOutcome.Closed, a.AdvanceTo(new LogicalInstant(8)).Outcome);
        Assert.Equal(AdvanceOutcome.Reached, b.AdvanceTo(new LogicalInstant(8)).Outcome);
    }

    /// <summary>F16: a bounded boundary batch reports actual progress and resumes without re-anchoring.</summary>
    [Fact]
    public void BoundaryBudgetPreservesActualProgress()
    {
        var config = new RuntimeConfiguration();
        config.RegisterGrid(LogicalInstant.Zero, TimeSpan.FromTicks(2));
        var runtime = new RuntimeCore(config, LogicalInstant.Zero, maxBoundaries: 2);
        var target = new LogicalInstant(9);
        var first = runtime.AdvanceTo(target);
        Assert.Equal(AdvanceOutcome.BudgetExhausted, first.Outcome);
        Assert.Equal(new LogicalInstant(4), first.Now);
        Assert.Equal(2, first.Boundaries.Length);
        var second = runtime.AdvanceTo(target);
        Assert.Equal(AdvanceOutcome.BudgetExhausted, second.Outcome);
        Assert.Equal(new LogicalInstant(8), second.Now);
        Assert.Equal(AdvanceOutcome.Reached, runtime.AdvanceTo(target).Outcome);
        Assert.Equal(target, runtime.Snapshot.Now);
    }

    /// <summary>F02/F06: mutable fact materializations cannot contaminate committed receipts or historical views.</summary>
    [Fact]
    public void FactsAreDetachedAcrossCommitAndRead()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("test"));
        var op = config.RegisterJsonOperation<int>(p, new SymbolName("record"), OperationUse.External, (ctx, n) =>
        {
            var payload = new List<List<int>> { new() { n } };
            ctx.RecordJsonFact(new SymbolName("record"), payload);
            payload[0][0] = -1;
            return true;
        });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(op, 42).Outcome);
        var receipt = Assert.Single(runtime.AdvanceTo(LogicalInstant.Zero).Work);
        Assert.Equal(TransactionOutcome.Committed, receipt.Result.Outcome);
        var history = runtime.View;
        var fact = Assert.Single(receipt.Result.Facts);
        fact.Read<List<List<int>>>()[0][0] = -2;
        Assert.Equal(42, Assert.Single(history.Facts).Read<List<List<int>>>()[0][0]);
        Assert.Equal(AdvanceOutcome.Reached, runtime.AdvanceTo(new LogicalInstant(1)).Outcome);
        Assert.Empty(runtime.View.Facts);
        Assert.Equal(42, Assert.Single(history.Facts).Read<List<List<int>>>()[0][0]);
    }

    /// <summary>Checked sequence allocation fails without publishing any staged state or work.</summary>
    [Fact]
    public void SequenceOverflowRollsBackDraft()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("test"));
        var owner = config.RegisterOwner(p, new NamespaceId("test"));
        var value = config.RegisterJson(owner, new SymbolName("value"), 0);
        var op = config.RegisterJsonOperation<int>(p, new SymbolName("follow"), OperationUse.Deferred, (_, _) => true);
        var root = CommitRoot.Initial(config.Seal(LogicalInstant.Zero)) with { Sequence = long.MaxValue };
        var session = new TransactionSession(root, config.CanWrite, config.IsAuthorized,
            config.ParticipantOf, config.Messages, [], 4, 10, 10);
        var result = session.Execute(p, ctx =>
        {
            ctx.Write(value, 1);
            ctx.Defer(op, 1);
            return true;
        }, out var next);
        Assert.Equal(TransactionOutcome.Faulted, result.Outcome);
        Assert.IsType<OverflowException>(result.Error);
        Assert.Same(root, next);
    }

    /// <summary>Extreme scheduling offset fails atomically at the maximum logical coordinate.</summary>
    [Fact]
    public void SchedulingOffsetOverflowRetainsAcceptedInput()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("test"));
        var owner = config.RegisterOwner(p, new NamespaceId("test"));
        var value = config.RegisterJson(owner, new SymbolName("value"), 0);
        var op = config.RegisterJsonOperation<int>(p, new SymbolName("follow"), OperationUse.Deferred, (_, _) => true);
        var input = config.RegisterJsonOperation<int>(p, new SymbolName("input"), OperationUse.External, (ctx, n) =>
        {
            ctx.Write(value, n);
            ctx.Defer(op, n, ctx.Now + TimeSpan.FromTicks(1));
            return true;
        });
        var runtime = new RuntimeCore(config, new LogicalInstant(long.MaxValue));
        var accepted = runtime.Admit(input, 1);
        var before = runtime.View;
        var result = runtime.AdvanceTo(runtime.Snapshot.Now);
        Assert.Equal(AdvanceOutcome.Faulted, result.Outcome);
        Assert.IsType<OverflowException>(result.Error);
        Assert.Equal(before.State.Revision, runtime.Snapshot.Revision);
        Assert.Equal(0, runtime.Snapshot.Read(value));
        Assert.Equal(accepted.Work, Assert.Single(runtime.View.Pending).Id);
    }

    /// <summary>F03/F04: a constraint-rejected joint candidate leaves no state, work or fact effects.</summary>
    [Fact]
    public void JointConstraintCandidateAndCancellationAreAtomic()
    {
        var config = new RuntimeConfiguration();
        var a = config.RegisterParticipant(new NamespaceId("same"));
        var b = config.RegisterParticipant(new NamespaceId("same"));
        var x = config.RegisterJson(config.RegisterOwner(a, new NamespaceId("same")), new SymbolName("value"), 0);
        var y = config.RegisterJson(config.RegisterOwner(b, new NamespaceId("same")), new SymbolName("value"), 0);
        config.Allow(a, b);
        config.Constrain(view => view.ReadCurrent(x) + view.ReadCurrent(y) <= 10);
        var setB = config.RegisterJsonOperation<int>(b, new SymbolName("set"), OperationUse.Participant,
            (ctx, n) => { ctx.Write(y, n); return true; });
        var timer = config.RegisterJsonOperation<int>(a, new SymbolName("timer"), OperationUse.Deferred,
            (ctx, n) => { ctx.Write(x, n); return true; });
        var command = config.RegisterJsonOperation<int>(a, new SymbolName("command"), OperationUse.External, (ctx, _) =>
        {
            var original = ctx.Defer(timer, 99, new LogicalInstant(2));
            Assert.False(ctx.TryCandidate(child =>
            {
                child.Write(x, 8);
                child.Invoke(setB, 8);
                Assert.True(child.Cancel(original));
                child.Defer(timer, 99, new LogicalInstant(3));
                child.RecordJsonFact(new SymbolName("rejected"), 1);
                return true;
            }));
            Assert.Equal(0, ctx.ReadCurrent(x));
            Assert.Equal(0, ctx.ReadCurrent(y));
            Assert.True(ctx.TryCandidate(child =>
            {
                child.Write(x, 6);
                child.Invoke(setB, 4);
                Assert.True(child.Cancel(original));
                child.RecordJsonFact(new SymbolName("accepted"), 1);
                return true;
            }));
            return true;
        });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(command, 0).Outcome);
        var result = runtime.AdvanceTo(new LogicalInstant(5));
        Assert.Equal(AdvanceOutcome.Reached, result.Outcome);
        var receipt = Assert.Single(result.Work);
        Assert.Equal(TransactionOutcome.Committed, receipt.Result.Outcome);
        Assert.Equal(new SymbolName("accepted"), Assert.Single(receipt.Result.Facts).Name);
        Assert.Single(receipt.Result.Scheduled);
        Assert.Single(receipt.Result.Cancelled);
        Assert.Equal(6, runtime.Snapshot.Read(x));
        Assert.Equal(4, runtime.Snapshot.Read(y));
        Assert.Empty(runtime.View.Pending);
    }

    /// <summary>F04/F09: normal final-constraint rejection preserves the whole prior time root.</summary>
    [Fact]
    public void FinalConstraintRejectionDoesNotAdvanceTime()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("test"));
        var key = config.RegisterJson(config.RegisterOwner(p, new NamespaceId("test")), new SymbolName("value"), 0);
        var timer = config.RegisterJsonOperation<int>(p, new SymbolName("timer"), OperationUse.Deferred, (_, _) => true);
        config.Constrain(view => view.ReadCurrent(key) <= 1);
        config.RegisterEvolution(p, (ctx, interval) =>
        {
            ctx.Write(key, 2);
            ctx.Defer(timer, 1, interval.End);
            ctx.RecordJsonFact(new SymbolName("rejected"), 1);
            return true;
        });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        var result = runtime.AdvanceTo(new LogicalInstant(5));
        Assert.Equal(AdvanceOutcome.Blocked, result.Outcome);
        Assert.Equal(TransactionOutcome.Rejected, Assert.Single(result.Boundaries).Result.Outcome);
        Assert.Equal(LogicalInstant.Zero, runtime.Snapshot.Now);
        Assert.Equal(Revision.Zero, runtime.Snapshot.Revision);
        Assert.Equal(0, runtime.Snapshot.Read(key));
        Assert.Empty(runtime.View.Pending);
        Assert.Empty(runtime.View.Facts);
    }

    /// <summary>F12: concurrent producers replay according to recorded admission order, not thread launch order.</summary>
    [Fact]
    public async Task ConcurrentAdmissionsReplayRecordedOrder()
    {
        static (RuntimeCore, OperationKey<int>, Avls.Kernel.State.StateKey<List<int>>) Assemble()
        {
            var config = new RuntimeConfiguration();
            var p = config.RegisterParticipant(new NamespaceId("test"));
            var key = config.RegisterJson(config.RegisterOwner(p, new NamespaceId("test")), new SymbolName("log"), new List<int>());
            var op = config.RegisterJsonOperation<int>(p, new SymbolName("append"), OperationUse.External, (ctx, n) =>
            {
                var log = ctx.ReadCurrent(key);
                log.Add(n);
                ctx.Write(key, log);
                return true;
            });
            return (new RuntimeCore(config, LogicalInstant.Zero), op, key);
        }
        var (runtime, op, key) = Assemble();
        using var barrier = new Barrier(2);
        Task<AdmissionResult> Admit(int n) => Task.Run(() =>
        {
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return runtime.Admit(op, n);
        });
        var results = await Task.WhenAll(Admit(1), Admit(2)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.All(results, r => Assert.Equal(AdmissionOutcome.Accepted, r.Outcome));
        var order = runtime.View.Pending.Select(w => w.ReadPayload(op)).ToArray();
        Assert.Equal(new[] { 1, 2 }, order.OrderBy(n => n));
        Assert.Equal(AdvanceOutcome.Reached, runtime.AdvanceTo(LogicalInstant.Zero).Outcome);
        Assert.Equal(order, runtime.Snapshot.Read(key));
        var (replay, replayOp, replayKey) = Assemble();
        foreach (var n in order)
            Assert.Equal(AdmissionOutcome.Accepted, replay.Admit(replayOp, n).Outcome);
        Assert.Equal(AdvanceOutcome.Reached, replay.AdvanceTo(LogicalInstant.Zero).Outcome);
        Assert.Equal(order, replay.Snapshot.Read(replayKey));
        var (reverse, reverseOp, reverseKey) = Assemble();
        foreach (var n in Enumerable.Reverse(order))
            Assert.Equal(AdmissionOutcome.Accepted, reverse.Admit(reverseOp, n).Outcome);
        Assert.Equal(AdvanceOutcome.Reached, reverse.AdvanceTo(LogicalInstant.Zero).Outcome);
        Assert.Equal(Enumerable.Reverse(order), reverse.Snapshot.Read(reverseKey));
    }

    /// <summary>SP05/F13: diagnostic generation can expire independently of the result state; duplicates are harmless.</summary>
    [Fact]
    public void DiagnosticGenerationRejectsLateAndDuplicateResults()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("diagnostic"));
        var q = config.RegisterParticipant(new NamespaceId("unrelated"));
        var owner = config.RegisterOwner(p, new NamespaceId("diagnostic"));
        var generation = config.RegisterJson(owner, new SymbolName("generation"), 0);
        var completed = config.RegisterJson(owner, new SymbolName("completed"), false);
        var value = config.RegisterJson(owner, new SymbolName("result"), 0);
        var unrelated = config.RegisterJson(config.RegisterOwner(q, new NamespaceId("unrelated")), new SymbolName("counter"), 0);
        var request = config.RegisterJsonOperation<int>(p, new SymbolName("request"), OperationUse.External, (ctx, n) =>
        {
            ctx.Write(generation, n);
            ctx.Write(completed, false);
            return true;
        });
        var result = config.RegisterJsonOperation<int[]>(p, new SymbolName("result"), OperationUse.External, (ctx, payload) =>
        {
            if (ctx.ReadCurrent(generation) != payload[0] || ctx.ReadCurrent(completed)) return false;
            ctx.Write(value, payload[1]);
            ctx.Write(completed, true);
            return true;
        }, rejectIsTerminal: true);
        var change = config.RegisterJsonOperation<int>(q, new SymbolName("change"), OperationUse.External,
            (ctx, n) => { ctx.Write(unrelated, n); return true; });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(request, 1).Outcome);
        Assert.Equal(AdvanceOutcome.Reached, runtime.AdvanceTo(LogicalInstant.Zero).Outcome);
        var first = runtime.Snapshot.VersionOf(generation);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(change, 7, new LogicalInstant(1)).Outcome);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(result, [1, 10], new LogicalInstant(2), [first]).Outcome);
        Assert.Equal(AdvanceOutcome.Reached, runtime.AdvanceTo(new LogicalInstant(2)).Outcome);
        Assert.Equal(10, runtime.Snapshot.Read(value));
        Assert.Equal(7, runtime.Snapshot.Read(unrelated));
        var lastWrite = runtime.Snapshot.LastWrite(value);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(result, [1, 99], new LogicalInstant(3), [first]).Outcome);
        var duplicate = Assert.Single(runtime.AdvanceTo(new LogicalInstant(3)).Work);
        Assert.Equal(TransactionOutcome.Rejected, duplicate.Result.Outcome);
        Assert.True(duplicate.Settled);
        Assert.Equal(lastWrite, runtime.Snapshot.LastWrite(value));
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(request, 2, new LogicalInstant(4)).Outcome);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(result, [1, 99], new LogicalInstant(5), [first]).Outcome);
        var late = runtime.AdvanceTo(new LogicalInstant(5));
        Assert.Equal(AdvanceOutcome.Reached, late.Outcome);
        Assert.Equal(TransactionOutcome.Conflict, late.Work[1].Result.Outcome);
        Assert.Equal(10, runtime.Snapshot.Read(value));
        Assert.False(runtime.Snapshot.Read(completed));
        Assert.Empty(runtime.View.Pending);
    }

    /// <summary>F05: a caught writer reentry from a registered command must invalidate the current transaction.</summary>
    [Fact]
    public void CaughtWriterReentryCannotPublish()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("test"));
        var key = config.RegisterJson(config.RegisterOwner(p, new NamespaceId("test")), new SymbolName("value"), 0);
        RuntimeCore? runtime = null;
        var command = config.RegisterJsonOperation<int>(p, new SymbolName("command"), OperationUse.External, (ctx, n) =>
        {
            ctx.Write(key, n);
            Assert.Throws<InvalidOperationException>(() => runtime!.AdvanceTo(ctx.Now));
            return true;
        });
        runtime = new RuntimeCore(config, LogicalInstant.Zero);
        var accepted = runtime.Admit(command, 1);
        var before = runtime.View;
        Assert.Equal(AdvanceOutcome.Faulted, runtime.AdvanceTo(LogicalInstant.Zero).Outcome);
        Assert.Equal(0, runtime.Snapshot.Read(key));
        Assert.Equal(before.State.Revision, runtime.Snapshot.Revision);
        Assert.Equal(accepted.Work, Assert.Single(runtime.View.Pending).Id);
    }

    /// <summary>F16: necessary internal timers block at their due instant, retain identity, and settle or retry explicitly.</summary>
    [Fact]
    public void NecessaryTimerFailureBlocksTimeAndPreservesWork()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("test"));
        var key = config.RegisterJson(config.RegisterOwner(p, new NamespaceId("test")), new SymbolName("value"), 0);
        var injectFault = true;
        var reject = config.RegisterJsonOperation<int>(p, new SymbolName("reject"), OperationUse.Deferred, (ctx, n) =>
        {
            ctx.Write(key, n);
            ctx.RecordJsonFact(new SymbolName("rejected"), n);
            return false;
        });
        var retry = config.RegisterJsonOperation<int>(p, new SymbolName("retry"), OperationUse.Deferred, (ctx, n) =>
        {
            ctx.Write(key, n);
            if (injectFault) throw new InvalidOperationException("injected timer failure");
            return true;
        });
        var seed = config.RegisterJsonOperation<int>(p, new SymbolName("seed"), OperationUse.External, (ctx, _) =>
        {
            ctx.Defer(reject, 10, new LogicalInstant(5));
            ctx.Defer(retry, 20, new LogicalInstant(6));
            return true;
        });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(seed, 0).Outcome);
        Assert.Equal(AdvanceOutcome.Reached, runtime.AdvanceTo(LogicalInstant.Zero).Outcome);
        var firstId = runtime.View.Pending[0].Id;
        var secondId = runtime.View.Pending[1].Id;
        var target = new LogicalInstant(10);
        var rejected = runtime.AdvanceTo(target);
        Assert.Equal(AdvanceOutcome.Blocked, rejected.Outcome);
        Assert.Equal(new LogicalInstant(5), rejected.Now);
        Assert.Equal(firstId, runtime.Block!.Work);
        Assert.Equal(TransactionOutcome.Rejected, Assert.Single(rejected.Work).Result.Outcome);
        Assert.Equal(0, runtime.Snapshot.Read(key));
        Assert.Empty(runtime.View.Facts);
        Assert.Equal(2, runtime.View.Pending.Length);
        Assert.False(runtime.CancelPending(firstId));
        Assert.Equal(AdvanceOutcome.Blocked, runtime.AdvanceTo(target).Outcome);
        Assert.True(runtime.SettleBlocked(firstId, "explicit test disposition"));
        var faulted = runtime.AdvanceTo(target);
        Assert.Equal(AdvanceOutcome.Faulted, faulted.Outcome);
        Assert.Equal(new LogicalInstant(6), faulted.Now);
        Assert.Equal(secondId, runtime.Block!.Work);
        Assert.Equal(secondId, Assert.Single(runtime.View.Pending).Id);
        Assert.Equal(0, runtime.Snapshot.Read(key));
        injectFault = false;
        Assert.True(runtime.RetryBlocked());
        var completed = runtime.AdvanceTo(target);
        Assert.Equal(AdvanceOutcome.Reached, completed.Outcome);
        Assert.Equal(secondId, Assert.Single(completed.Work).Id);
        Assert.Equal(20, runtime.Snapshot.Read(key));
        Assert.Empty(runtime.View.Pending);
    }
}
