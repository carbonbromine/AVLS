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
        var x = catalog.Register(a, new SymbolName("value"), 1);
        var y = catalog.Register(b, new SymbolName("value"), 2);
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
        var x = catalog.Register(a, new SymbolName("value"), 1);
        var y = catalog.Register(b, new SymbolName("value"), 2);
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
        var x = catalog.Register(a, new SymbolName("value"), 1);
        var y = catalog.Register(b, new SymbolName("value"), 2);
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
        var key = catalog.Register(owner, new SymbolName("nested"), initial);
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
}
