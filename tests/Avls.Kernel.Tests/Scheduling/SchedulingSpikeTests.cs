using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Tests.Scheduling;

/// <summary>SP03 and time-causality counterexamples through the real runtime.</summary>
public sealed class SchedulingSpikeTests
{
    /// <summary>F08/F09: evolution and mandatory boundary coordination precede ordinary work.</summary>
    [Fact]
    public void PredictionAndBoundaryCoordinationPrecedeOrdinaryWork()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("process"));
        var owner = config.RegisterOwner(p, new NamespaceId("process"));
        var temperature = config.RegisterJson(owner, new SymbolName("temperature"), 20);
        var active = config.RegisterJson(owner, new SymbolName("active"), true);
        var log = config.RegisterJson(owner, new SymbolName("log"), new List<string>());
        void Log(TransactionContext ctx, string value)
        {
            var values = ctx.ReadCurrent(log);
            values.Add(value);
            ctx.Write(log, values);
        }
        var derived = config.RegisterJsonOperation<string>(p, new SymbolName("derived"), OperationUse.Deferred,
            (ctx, value) => { Log(ctx, value); return true; });
        var timer = config.RegisterJsonOperation<int>(p, new SymbolName("timer"), OperationUse.Deferred, (ctx, _) =>
        {
            Assert.False(ctx.ReadCurrent(active));
            Log(ctx, "timer");
            ctx.Defer(derived, "timer-child");
            return true;
        });
        var input = config.RegisterJsonOperation<int>(p, new SymbolName("input"), OperationUse.External, (ctx, _) =>
        {
            Assert.False(ctx.ReadCurrent(active));
            Log(ctx, "external");
            return true;
        });
        var seed = config.RegisterJsonOperation<int>(p, new SymbolName("seed"), OperationUse.External, (ctx, _) =>
        {
            ctx.Defer(timer, 0, new LogicalInstant(10));
            return true;
        });
        config.RegisterPrediction((view, horizon) =>
        {
            if (!view.Read(active)) return null;
            var threshold = view.Now + TimeSpan.FromTicks((40 - view.Read(temperature)) / 2);
            return threshold <= horizon ? threshold : null;
        });
        config.RegisterEvolution(p, (ctx, interval) =>
        {
            var duration = checked((int)interval.Duration.Ticks);
            ctx.Write(temperature, ctx.ReadBefore(temperature) + (ctx.ReadBefore(active) ? 2 : -2) * duration);
            return true;
        });
        config.RegisterBoundary(p, (ctx, interval) =>
        {
            if ((interval.Reason & BoundaryReason.Prediction) == 0) return true;
            Assert.Equal(20, ctx.ReadBefore(temperature));
            Assert.Equal(40, ctx.ReadCurrent(temperature));
            ctx.Write(active, false);
            Log(ctx, "boundary");
            ctx.Defer(derived, "boundary-child");
            return true;
        });
        config.Constrain(view => view.ReadCurrent(temperature) <= 40
            && (!view.ReadCurrent(active) || view.ReadCurrent(temperature) < 40));
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(seed, 0).Outcome);
        Assert.Equal(AdvanceOutcome.Reached, runtime.AdvanceTo(LogicalInstant.Zero).Outcome);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(input, 0, new LogicalInstant(10)).Outcome);
        var result = runtime.AdvanceTo(new LogicalInstant(12));
        Assert.Equal(AdvanceOutcome.Reached, result.Outcome);
        Assert.Equal(new LogicalInstant(12), result.Now);
        Assert.Equal(36, runtime.Snapshot.Read(temperature));
        Assert.Equal(new[] { "boundary", "timer", "external", "boundary-child", "timer-child" }, runtime.Snapshot.Read(log));
        Assert.Empty(runtime.View.Pending);
        Assert.Equal(new LogicalInstant(10), result.Boundaries[0].Interval.End);
        Assert.True(result.Boundaries[0].Interval.Reason.HasFlag(BoundaryReason.Prediction));
        Assert.True(result.Boundaries[0].Interval.Reason.HasFlag(BoundaryReason.ScheduledWork));
    }

    /// <summary>F11: target cutoffs do not re-anchor a fixed sampling grid or create decisions.</summary>
    [Fact]
    public void SegmentedAdvancePreservesIntegerModelAndGridDecisions()
    {
        static (int, long[], Revision) Run(long[] targets)
        {
            var config = new RuntimeConfiguration();
            var p = config.RegisterParticipant(new NamespaceId("model"));
            var owner = config.RegisterOwner(p, new NamespaceId("model"));
            var sum = config.RegisterJson(owner, new SymbolName("sum"), 0);
            var decisions = config.RegisterJson(owner, new SymbolName("decisions"), new List<long>());
            config.RegisterGrid(LogicalInstant.Zero, TimeSpan.FromTicks(5));
            config.RegisterEvolution(p, (ctx, interval) =>
            {
                ctx.Write(sum, checked(ctx.ReadBefore(sum) + (int)interval.Duration.Ticks));
                return true;
            });
            config.RegisterBoundary(p, (ctx, interval) =>
            {
                if (!interval.Reason.HasFlag(BoundaryReason.Grid)) return true;
                var list = ctx.ReadCurrent(decisions);
                list.Add(interval.End.Ticks);
                ctx.Write(decisions, list);
                return true;
            });
            var runtime = new RuntimeCore(config, LogicalInstant.Zero);
            foreach (var target in targets)
                Assert.Equal(AdvanceOutcome.Reached, runtime.AdvanceTo(new LogicalInstant(target)).Outcome);
            return (runtime.Snapshot.Read(sum), runtime.Snapshot.Read(decisions).ToArray(), runtime.Snapshot.Revision);
        }
        var one = Run([13]);
        var split = Run([2, 7, 13]);
        Assert.Equal(13, one.Item1);
        Assert.Equal(one.Item1, split.Item1);
        Assert.Equal(new long[] { 5, 10 }, one.Item2);
        Assert.Equal(one.Item2, split.Item2);
        Assert.True(split.Item3 > one.Item3);
    }

    /// <summary>Invalid predictions fault without changing authoritative state.</summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(11)]
    public void InvalidPredictionDoesNotAdvance(long invalid)
    {
        var config = new RuntimeConfiguration();
        config.RegisterPrediction((_, _) => new LogicalInstant(invalid));
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        Assert.Equal(AdvanceOutcome.Faulted, runtime.AdvanceTo(new LogicalInstant(10)).Outcome);
        Assert.Equal(LogicalInstant.Zero, runtime.Snapshot.Now);
        Assert.Equal(Revision.Zero, runtime.Snapshot.Revision);
    }

    /// <summary>F09: an evolution exception rolls back time, state, facts and newly scheduled work.</summary>
    [Fact]
    public void EvolutionFaultRollsBackWholeBoundary()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("model"));
        var owner = config.RegisterOwner(p, new NamespaceId("model"));
        var state = config.RegisterJson(owner, new SymbolName("value"), 0);
        var work = config.RegisterJsonOperation<int>(p, new SymbolName("work"),
            OperationUse.External | OperationUse.Deferred, (_, _) => true);
        config.RegisterEvolution(p, (ctx, interval) =>
        {
            ctx.Write(state, 1);
            ctx.Defer(work, 0, interval.End);
            ctx.RecordJsonFact(new SymbolName("invalid"), 1);
            throw new InvalidOperationException("evolution failed");
        });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        var admission = runtime.Admit(work, 1, new LogicalInstant(15));
        var before = runtime.View;
        Assert.Equal(AdvanceOutcome.Faulted, runtime.AdvanceTo(new LogicalInstant(10)).Outcome);
        Assert.Equal(before.State.Revision, runtime.Snapshot.Revision);
        Assert.Equal(LogicalInstant.Zero, runtime.Snapshot.Now);
        Assert.Equal(0, runtime.Snapshot.Read(state));
        Assert.Equal(admission.Work, Assert.Single(runtime.View.Pending).Id);
        Assert.Empty(runtime.View.Facts);
    }

    /// <summary>Extreme time spans must be checked before advancement or partial effects.</summary>
    [Fact]
    public void InvalidTimeSpanIsRejectedBeforeAnyCommit()
    {
        var runtime = new RuntimeCore(new RuntimeConfiguration(), new LogicalInstant(long.MinValue));
        Assert.Equal(AdvanceOutcome.Rejected, runtime.AdvanceTo(new LogicalInstant(long.MaxValue)).Outcome);
        Assert.Equal(AdvanceOutcome.Reached, runtime.AdvanceTo(new LogicalInstant(long.MinValue)).Outcome);
        Assert.Equal(Revision.Zero, runtime.Snapshot.Revision);
        Assert.Equal(AdvanceOutcome.Reached, runtime.AdvanceTo(new LogicalInstant(long.MinValue + 1)).Outcome);
        Assert.Equal(AdvanceOutcome.Rejected, runtime.AdvanceTo(new LogicalInstant(long.MinValue)).Outcome);
        Assert.Equal(new LogicalInstant(long.MinValue + 1), runtime.Snapshot.Now);
    }
}
