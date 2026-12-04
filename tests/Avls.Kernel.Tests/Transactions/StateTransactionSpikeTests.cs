using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;
using Avls.Kernel.Runtime;

namespace Avls.Kernel.Tests.Transactions;

/// <summary>Counterexamples for the first state/transaction vertical slice.</summary>
public sealed class StateTransactionSpikeTests
{
    /// <summary>SP01: independently owned state changes together, with stable Before.</summary>
    [Fact]
    public void JointCommitAndScopedIdentity()
    {
        var catalog = new RuntimeConfiguration();
        var a = catalog.RegisterOwner(new NamespaceId("module"));
        var b = catalog.RegisterOwner(new NamespaceId("module"));
        var x = catalog.RegisterJson(a, new SymbolName("value"), 1);
        var y = catalog.RegisterJson(b, new SymbolName("value"), 2);
        catalog.Allow(a, b);
        var runtime = new RuntimeCore(catalog, LogicalInstant.Zero);
        var before = runtime.Snapshot;
        var result = runtime.Transact(a, ctx =>
        {
            ctx.Write(x, 10);
            ctx.Invoke(b, inner => { inner.Write(y, 20); return true; });
            Assert.Equal(20, ctx.ReadCurrent(y));
            Assert.Equal(2, ctx.ReadBefore(y));
            ctx.Write(x, 11);
            return true;
        });
        Assert.Equal(TransactionOutcome.Committed, result.Outcome);
        Assert.Equal(11, runtime.Snapshot.Read(x));
        Assert.Equal(20, runtime.Snapshot.Read(y));
        Assert.Equal(new Revision(1), runtime.Snapshot.LastWrite(x));
        Assert.Equal(new Revision(1), runtime.Snapshot.LastWrite(y));
        Assert.Equal(1, before.Read(x));
        Assert.Equal(2, before.Read(y));
    }

    /// <summary>F01/F05: catching a permission failure cannot make the draft publishable.</summary>
    [Fact]
    public void CaughtPermissionViolationPoisonsDraft()
    {
        var catalog = new RuntimeConfiguration();
        var a = catalog.RegisterOwner(new NamespaceId("module"));
        var b = catalog.RegisterOwner(new NamespaceId("module"));
        var x = catalog.RegisterJson(a, new SymbolName("value"), 1);
        var y = catalog.RegisterJson(b, new SymbolName("value"), 2);
        var runtime = new RuntimeCore(catalog, LogicalInstant.Zero);
        var result = runtime.Transact(a, ctx =>
        {
            ctx.Write(x, 100);
            Assert.Throws<InvalidOperationException>(() => ctx.Write(y, 200));
            return true;
        });
        Assert.Equal(TransactionOutcome.Faulted, result.Outcome);
        Assert.Equal(1, runtime.Snapshot.Read(x));
        Assert.Equal(2, runtime.Snapshot.Read(y));
        Assert.Equal(Revision.Zero, runtime.Snapshot.Revision);
    }

    /// <summary>SP02/SP04: the failed candidate cannot contaminate the alternative.</summary>
    [Fact]
    public void CandidateRollbackAndConstraint()
    {
        var catalog = new RuntimeConfiguration();
        var a = catalog.RegisterOwner(new NamespaceId("a"));
        var b = catalog.RegisterOwner(new NamespaceId("b"));
        var x = catalog.RegisterJson(a, new SymbolName("value"), 1);
        var y = catalog.RegisterJson(b, new SymbolName("value"), 2);
        catalog.Allow(a, b);
        catalog.Constrain(view => view.ReadCurrent(x) + view.ReadCurrent(y) <= 10);
        var runtime = new RuntimeCore(catalog, LogicalInstant.Zero);
        var result = runtime.Transact(a, ctx =>
        {
            Assert.False(ctx.TryCandidate(candidate =>
            {
                candidate.Write(x, 9);
                candidate.Invoke(b, inner => { inner.Write(y, 9); return true; });
                return true;
            }));
            Assert.Equal(1, ctx.ReadCurrent(x));
            Assert.Equal(2, ctx.ReadCurrent(y));
            Assert.True(ctx.TryCandidate(candidate =>
            {
                candidate.Write(x, 5);
                candidate.Invoke(b, inner => { inner.Write(y, 4); return true; });
                return true;
            }));
            return true;
        });
        Assert.Equal(TransactionOutcome.Committed, result.Outcome);
        Assert.Equal(5, runtime.Snapshot.Read(x));
        Assert.Equal(4, runtime.Snapshot.Read(y));
        var revision = runtime.Snapshot.Revision;
        Assert.Equal(TransactionOutcome.Rejected, runtime.Transact(a, ctx => { ctx.Write(x, 9); return true; }).Outcome);
        Assert.Equal(revision, runtime.Snapshot.Revision);
        Assert.Equal(5, runtime.Snapshot.Read(x));
    }

    /// <summary>F02: mutable nested objects cannot alias stored state or older snapshots.</summary>
    [Fact]
    public void MutableAggregateIsIsolated()
    {
        var catalog = new RuntimeConfiguration();
        var owner = catalog.RegisterOwner(new NamespaceId("a"));
        var initial = new List<List<int>> { new() { 1 } };
        var key = catalog.RegisterJson(owner, new SymbolName("nested"), initial);
        initial[0][0] = 9;
        var runtime = new RuntimeCore(catalog, LogicalInstant.Zero);
        var old = runtime.Snapshot;
        Assert.Equal(1, old.Read(key)[0][0]);
        var replacement = new List<List<int>> { new() { 2 } };
        Assert.Equal(TransactionOutcome.Committed, runtime.Transact(owner, ctx =>
        {
            ctx.Write(key, replacement);
            replacement[0][0] = 9;
            ctx.ReadCurrent(key)[0][0] = 8;
            Assert.False(ctx.TryCandidate(candidate =>
            {
                var v = candidate.ReadCurrent(key);
                v[0][0] = 7;
                candidate.Write(key, v);
                return false;
            }));
            Assert.Equal(2, ctx.ReadCurrent(key)[0][0]);
            return true;
        }).Outcome);
        runtime.Snapshot.Read(key)[0][0] = 9;
        Assert.Equal(2, runtime.Snapshot.Read(key)[0][0]);
        Assert.Equal(1, old.Read(key)[0][0]);
    }

    /// <summary>F01: matching names do not authorize foreign or null handles.</summary>
    [Fact]
    public void ForeignAndDuplicateHandlesAreRejected()
    {
        var left = new RuntimeConfiguration();
        var right = new RuntimeConfiguration();
        var a = left.RegisterOwner(new NamespaceId("same"));
        var b = right.RegisterOwner(new NamespaceId("same"));
        var x = left.RegisterJson(a, new SymbolName("value"), 1);
        var y = right.RegisterJson(b, new SymbolName("value"), 2);
        Assert.Throws<InvalidOperationException>(() => left.RegisterJson(a, new SymbolName("value"), "wrong type"));
        Assert.Throws<ArgumentException>(() => left.RegisterOwner(default));
        Assert.Throws<ArgumentException>(() => left.RegisterJson(a, default, 0));
        Assert.Throws<InvalidOperationException>(() => left.RegisterJson(b, new SymbolName("value"), 0));
        var one = new RuntimeCore(left, LogicalInstant.Zero);
        var two = new RuntimeCore(right, LogicalInstant.Zero);
        Assert.NotSame(one.Snapshot.Identity, two.Snapshot.Identity);
        Assert.Throws<InvalidOperationException>(() => one.Snapshot.Read(y));
        Assert.Throws<InvalidOperationException>(() => one.Snapshot.Read<int>(null!));
        Assert.Throws<InvalidOperationException>(() => left.RegisterJson(a, new SymbolName("later"), 0));
        Assert.Equal(TransactionOutcome.Faulted, one.Transact(b, _ => true).Outcome);
        Assert.Equal(TransactionOutcome.Faulted, one.Transact(a, ctx =>
        {
            Assert.Throws<InvalidOperationException>(() => ctx.Write(y, 100));
            return true;
        }).Outcome);
        Assert.Equal(1, one.Snapshot.Read(x));
        Assert.Equal(2, two.Snapshot.Read(y));
    }

    /// <summary>F03: an unexpected exception invalidates the parent even when caught.</summary>
    [Fact]
    public void FaultedCandidateCannotBeIgnored()
    {
        var config = new RuntimeConfiguration();
        var owner = config.RegisterOwner(new NamespaceId("a"));
        var key = config.RegisterJson(owner, new SymbolName("value"), 0);
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        Assert.Equal(TransactionOutcome.Faulted, runtime.Transact(owner, ctx =>
        {
            ctx.Write(key, 1);
            Assert.Throws<InvalidOperationException>(() => ctx.TryCandidate(child =>
            {
                child.Write(key, 2);
                throw new InvalidOperationException("candidate defect");
            }));
            return true;
        }).Outcome);
        Assert.Equal(0, runtime.Snapshot.Read(key));
        Assert.Equal(Revision.Zero, runtime.Snapshot.Revision);
    }

    /// <summary>F04: accepted candidate is not final constraint approval.</summary>
    [Fact]
    public void FinalConstraintsRecheckCandidateAndInitialState()
    {
        var config = new RuntimeConfiguration();
        var owner = config.RegisterOwner(new NamespaceId("a"));
        var key = config.RegisterJson(owner, new SymbolName("value"), 1);
        config.Constrain(view => view.ReadCurrent(key) <= 10);
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        Assert.Equal(TransactionOutcome.Rejected, runtime.Transact(owner, ctx =>
        {
            Assert.True(ctx.TryCandidate(child => { child.Write(key, 5); return true; }));
            ctx.Write(key, 11);
            return true;
        }).Outcome);
        Assert.Equal(1, runtime.Snapshot.Read(key));

        var invalid = new RuntimeConfiguration();
        var b = invalid.RegisterOwner(new NamespaceId("b"));
        var bad = invalid.RegisterJson(b, new SymbolName("value"), 100);
        invalid.Constrain(view => view.ReadCurrent(bad) <= 10);
        Assert.Throws<InvalidOperationException>(() => new RuntimeCore(invalid, LogicalInstant.Zero));
    }

    /// <summary>F05: suspended and escaped participant frames cannot mutate a draft.</summary>
    [Fact]
    public void SuspendedAndEscapedFramesAreRejected()
    {
        var config = new RuntimeConfiguration();
        var a = config.RegisterOwner(new NamespaceId("a"));
        var b = config.RegisterOwner(new NamespaceId("b"));
        var x = config.RegisterJson(a, new SymbolName("value"), 0);
        config.Allow(a, b);
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        TransactionContext? escaped = null;
        Assert.Equal(TransactionOutcome.Committed, runtime.Transact(a, ctx =>
        {
            escaped = ctx;
            ctx.Write(x, 1);
            return true;
        }).Outcome);
        Assert.NotNull(escaped);
        Assert.Throws<InvalidOperationException>(() => escaped.Write(x, 2));
        Assert.Equal(TransactionOutcome.Faulted, runtime.Transact(a, ctx =>
        {
            ctx.Invoke(b, _ =>
            {
                Assert.Throws<InvalidOperationException>(() => ctx.Write(x, 3));
                return true;
            });
            return true;
        }).Outcome);
        Assert.Equal(1, runtime.Snapshot.Read(x));
    }

    /// <summary>F05/F07: explicit authorization and depth limits precede participant execution.</summary>
    [Fact]
    public void UnauthorizedAndRecursiveInvocationsFault()
    {
        var config = new RuntimeConfiguration();
        var a = config.RegisterOwner(new NamespaceId("a"));
        var b = config.RegisterOwner(new NamespaceId("b"));
        var c = config.RegisterOwner(new NamespaceId("c"));
        var key = config.RegisterJson(a, new SymbolName("value"), 0);
        config.Allow(a, b);
        config.Allow(b, a);
        var runtime = new RuntimeCore(config, LogicalInstant.Zero, maxDepth: 2);
        Assert.Equal(TransactionOutcome.Faulted, runtime.Transact(a, ctx =>
        {
            ctx.Invoke(c, _ => throw new Exception("must not execute"));
            return true;
        }).Outcome);
        Assert.Equal(TransactionOutcome.Faulted, runtime.Transact(a, ctx =>
        {
            ctx.Write(key, 1);
            ctx.Invoke(b, inner =>
            {
                inner.Invoke(a, _ => throw new Exception("must not execute"));
                return true;
            });
            return true;
        }).Outcome);
        Assert.Equal(0, runtime.Snapshot.Read(key));
        Assert.Equal(TransactionOutcome.Rejected, runtime.Transact(a, ctx =>
        {
            ctx.Write(key, 1);
            ctx.Invoke(b, _ => false);
            return true;
        }).Outcome);
        Assert.Equal(0, runtime.Snapshot.Read(key));
    }

    /// <summary>F02: a reader sees the whole old or new root, never partial publication.</summary>
    [Fact]
    public async Task ConcurrentReaderSeesOnlyCommittedRoot()
    {
        var config = new RuntimeConfiguration();
        var a = config.RegisterOwner(new NamespaceId("a"));
        var b = config.RegisterOwner(new NamespaceId("b"));
        var x = config.RegisterJson(a, new SymbolName("value"), 1);
        var y = config.RegisterJson(b, new SymbolName("value"), 2);
        config.Allow(a, b);
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var writer = Task.Run(() => runtime.Transact(a, ctx =>
        {
            ctx.Write(x, 10);
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            ctx.Invoke(b, inner => { inner.Write(y, 20); return true; });
            return true;
        }));
        StateSnapshot old;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            old = runtime.Snapshot;
            Assert.Equal(1, old.Read(x));
            Assert.Equal(2, old.Read(y));
        }
        finally { release.Set(); }
        Assert.Equal(TransactionOutcome.Committed, (await writer.WaitAsync(TimeSpan.FromSeconds(10))).Outcome);
        var current = runtime.Snapshot;
        Assert.Equal(10, current.Read(x));
        Assert.Equal(20, current.Read(y));
        Assert.Equal(1, old.Read(x));
        Assert.Equal(2, old.Read(y));
    }

    /// <summary>F10 and extreme case: explicit same-value writes count; no-op and overflow do not.</summary>
    [Fact]
    public void RevisionsAreCheckedAndNoOpDoesNotPublish()
    {
        var config = new RuntimeConfiguration();
        var a = config.RegisterOwner(new NamespaceId("a"));
        var x = config.RegisterJson(a, new SymbolName("value"), 1);
        var runtime = new RuntimeCore(config, LogicalInstant.Zero);
        Assert.Equal(TransactionOutcome.Committed, runtime.Transact(a, _ => true).Outcome);
        Assert.Equal(Revision.Zero, runtime.Snapshot.Revision);
        Assert.Equal(TransactionOutcome.Committed, runtime.Transact(a, ctx => { ctx.Write(x, 1); return true; }).Outcome);
        Assert.Equal(new Revision(1), runtime.Snapshot.Revision);
        Assert.Equal(new Revision(1), runtime.Snapshot.LastWrite(x));

        var limit = new RuntimeConfiguration();
        var owner = limit.RegisterOwner(new NamespaceId("limit"));
        var key = limit.RegisterJson(owner, new SymbolName("value"), 1);
        var root = CommitRoot.Initial(limit.Seal(LogicalInstant.Zero) with { Revision = new Revision(long.MaxValue) });
        var session = new TransactionSession(root, limit.CanWrite, limit.IsAuthorized,
            limit.ParticipantOf, limit.Messages, [], 1, 10, 10);
        var result = session.Execute(limit.ParticipantOf(owner), ctx => { ctx.Write(key, 2); return true; }, out var next);
        Assert.Equal(TransactionOutcome.Faulted, result.Outcome);
        Assert.IsType<OverflowException>(result.Error);
        Assert.Same(root, next);
    }
}
