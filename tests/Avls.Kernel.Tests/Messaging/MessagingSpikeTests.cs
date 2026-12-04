using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Tests.Messaging;

/// <summary>L1.2 integrated messaging and commit-root counterexamples.</summary>
public sealed class MessagingSpikeTests
{
    /// <summary>F05/F06: registered participant invocation, atomic deferred work, isolated payload.</summary>
    [Fact]
    public void JointCommandCommitsStateFactsAndDeferredWorkTogether()
    {
        var config = new RuntimeConfiguration();
        var a = config.RegisterParticipant(new NamespaceId("a"));
        var b = config.RegisterParticipant(new NamespaceId("b"));
        var a1 = config.RegisterOwner(a, new NamespaceId("a"));
        var a2 = config.RegisterOwner(a, new NamespaceId("a"));
        var b1 = config.RegisterOwner(b, new NamespaceId("b"));
        var x = config.RegisterJson(a1, new SymbolName("value"), 0);
        var z = config.RegisterJson(a2, new SymbolName("value"), 0);
        var y = config.RegisterJson(b1, new SymbolName("value"), 0);
        config.Allow(a, b);
        var follow = config.RegisterJsonOperation<List<int>>(b, new SymbolName("follow"), OperationUse.Deferred,
            (ctx, value) => { ctx.Write(y, value[0]); return true; });
        var participate = config.RegisterJsonOperation<int>(b, new SymbolName("participate"), OperationUse.Participant,
            (ctx, value) => { ctx.Write(y, value); return true; });
        var start = config.RegisterJsonOperation<List<int>>(a, new SymbolName("start"), OperationUse.External,
            (ctx, value) =>
            {
                ctx.Write(x, value[0]);
                ctx.Write(z, value[0] + 1);
                ctx.Invoke(participate, value[0] + 2);
                Assert.Equal(0, ctx.ReadBefore(y));
                Assert.Equal(value[0] + 2, ctx.ReadCurrent(y));
                var next = new List<int> { value[0] + 3 };
                ctx.Defer(follow, next);
                ctx.RecordJsonFact(new SymbolName("changed"), next);
                next[0] = 999;
                return true;
            });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        var input = new List<int> { 10 };
        var admission = runtime.Admit(start, input);
        Assert.Equal(AdmissionOutcome.Accepted, admission.Outcome);
        input[0] = 999;
        var before = runtime.View;
        Assert.Equal(0, before.State.Read(x));
        Assert.Single(before.Pending);
        var processed = runtime.ProcessOne();
        Assert.NotNull(processed);
        Assert.Equal(TransactionOutcome.Committed, processed.Result.Outcome);
        var after = runtime.View;
        Assert.Equal(10, after.State.Read(x));
        Assert.Equal(11, after.State.Read(z));
        Assert.Equal(12, after.State.Read(y));
        Assert.Single(after.Pending);
        Assert.Equal(admission.Work, after.Pending[0].Cause);
        Assert.Equal(13, Assert.Single(after.Facts).Read<List<int>>()[0]);
        after.Facts[0].Read<List<int>>()[0] = 999;
        Assert.Equal(13, after.Facts[0].Read<List<int>>()[0]);
        Assert.Equal(0, before.State.Read(x));
        Assert.Equal(TransactionOutcome.Committed, runtime.ProcessOne()!.Result.Outcome);
        Assert.Equal(13, runtime.View.State.Read(y));
        Assert.Empty(runtime.View.Pending);
        Assert.Null(runtime.ProcessOne());
    }

    /// <summary>F03: rejected trial restores state, cancellation, facts, and sequence allocation.</summary>
    [Fact]
    public void CandidateDiscardsEntireDelta()
    {
        var config = new RuntimeConfiguration();
        var participant = config.RegisterParticipant(new NamespaceId("a"));
        var owner = config.RegisterOwner(participant, new NamespaceId("a"));
        var key = config.RegisterJson(owner, new SymbolName("value"), 0);
        var timer = config.RegisterJsonOperation<int>(participant, new SymbolName("timer"), OperationUse.Deferred,
            (ctx, v) => { ctx.Write(key, v); return true; });
        var timerId = config.Register(owner, new SymbolName("timer-id"), new WorkId(owner.Runtime, 0),
            id => BitConverter.GetBytes(id.Sequence), bytes => new WorkId(owner.Runtime, BitConverter.ToInt64(bytes)));
        var seed = config.RegisterJsonOperation<int>(participant, new SymbolName("seed"), OperationUse.External,
            (ctx, v) => { ctx.Write(timerId, ctx.Defer(timer, v, new LogicalInstant(20))); return true; });
        var probe = config.RegisterJsonOperation<int>(participant, new SymbolName("probe"), OperationUse.External,
            (ctx, v) =>
            {
                Assert.False(ctx.TryCandidate(child =>
                {
                    child.Write(key, 99);
                    Assert.True(child.Cancel(child.ReadCurrent(timerId)));
                    child.Defer(timer, 99, new LogicalInstant(30));
                    child.RecordJsonFact(new SymbolName("rejected"), 99);
                    return false;
                }));
                Assert.True(ctx.TryCandidate(child =>
                {
                    child.Write(key, v);
                    child.Defer(timer, v, new LogicalInstant(40));
                    child.RecordJsonFact(new SymbolName("accepted"), v);
                    return true;
                }));
                return true;
            });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(seed, 1).Outcome);
        Assert.Equal(TransactionOutcome.Committed, runtime.ProcessOne()!.Result.Outcome);
        var admitted = runtime.Admit(probe, 2);
        Assert.Equal(AdmissionOutcome.Accepted, admitted.Outcome);
        Assert.Equal(TransactionOutcome.Committed, runtime.ProcessOne()!.Result.Outcome);
        var view = runtime.View;
        Assert.Equal(2, view.State.Read(key));
        Assert.Equal(2, view.Pending.Length);
        Assert.Equal(view.State.Read(timerId), view.Pending[0].Id);
        Assert.Equal(admitted.Work!.Value.Sequence + 1, view.Pending[1].Id.Sequence);
        Assert.Equal(new LogicalInstant(40), view.Pending[1].At);
        Assert.Equal(new SymbolName("accepted"), Assert.Single(view.Facts).Name);
    }

    /// <summary>F06/F16: fault rolls back business changes and keeps the admitted work.</summary>
    [Fact]
    public void FaultLeavesNecessaryWorkPending()
    {
        var config = new RuntimeConfiguration();
        var a = config.RegisterParticipant(new NamespaceId("a"));
        var owner = config.RegisterOwner(a, new NamespaceId("a"));
        var key = config.RegisterJson(owner, new SymbolName("value"), 0);
        var future = config.RegisterJsonOperation<int>(a, new SymbolName("future"), OperationUse.Deferred,
            (_, _) => true);
        var bad = config.RegisterJsonOperation<int>(a, new SymbolName("bad"), OperationUse.External,
            (ctx, v) =>
            {
                ctx.Write(key, v);
                ctx.Defer(future, v);
                ctx.RecordJsonFact(new SymbolName("bad"), v);
                throw new InvalidOperationException("fault");
            });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        var admission = runtime.Admit(bad, 99);
        Assert.Equal(AdmissionOutcome.Accepted, admission.Outcome);
        var before = runtime.View;
        Assert.Equal(TransactionOutcome.Faulted, runtime.ProcessOne()!.Result.Outcome);
        var after = runtime.View;
        Assert.Equal(before.State.Revision, after.State.Revision);
        Assert.Equal(0, after.State.Read(key));
        Assert.Equal(admission.Work, Assert.Single(after.Pending).Id);
        Assert.Empty(after.Facts);
    }

    /// <summary>F05/F10: queries use fixed read-only views and never publish a new revision.</summary>
    [Fact]
    public void QueriesDistinguishBeforeCurrentAndCommitted()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("a"));
        var owner = config.RegisterOwner(p, new NamespaceId("a"));
        var key = config.RegisterJson(owner, new SymbolName("value"), 1);
        var query = config.RegisterJsonQuery<int, int>(p, new SymbolName("read"), true,
            (view, offset) => view.Read(key) + offset);
        var command = config.RegisterJsonOperation<int>(p, new SymbolName("change"), OperationUse.External,
            (ctx, value) =>
            {
                ctx.Write(key, value);
                Assert.Equal(2, ctx.QueryBefore(query, 1));
                Assert.Equal(value + 1, ctx.QueryCurrent(query, 1));
                return true;
            });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        Assert.Equal(2, runtime.Query(query, 1));
        Assert.Equal(Revision.Zero, runtime.Snapshot.Revision);
        Assert.Equal(AdmissionOutcome.Accepted, runtime.Admit(command, 5).Outcome);
        Assert.Equal(2, runtime.Query(query, 1));
        Assert.Equal(TransactionOutcome.Committed, runtime.ProcessOne()!.Result.Outcome);
        var revision = runtime.Snapshot.Revision;
        Assert.Equal(6, runtime.Query(query, 1));
        Assert.Equal(revision, runtime.Snapshot.Revision);
    }

    /// <summary>F05: a query cannot use a captured runtime to admit mutating work.</summary>
    [Fact]
    public void ExternalQueryCannotReenterWriter()
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("a"));
        var command = config.RegisterJsonOperation<int>(p, new SymbolName("write"), OperationUse.External,
            (_, _) => true);
        RuntimeCore? runtime = null;
        var query = config.RegisterJsonQuery<int, int>(p, new SymbolName("bad-query"), true, (_, v) =>
        {
            Assert.Throws<InvalidOperationException>(() => runtime!.Admit(command, v));
            return v;
        });
        runtime = new RuntimeCore(config, LogicalInstant.Zero);
        Assert.Throws<InvalidOperationException>(() => runtime.Query(query, 1));
        Assert.Empty(runtime.View.Pending);
        Assert.Equal(Revision.Zero, runtime.Snapshot.Revision);
    }
}
