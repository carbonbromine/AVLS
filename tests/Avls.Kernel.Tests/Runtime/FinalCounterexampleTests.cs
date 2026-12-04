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
}
