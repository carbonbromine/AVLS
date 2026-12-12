// ============================================================================
// 模块分层：Test - K0 Foundation.Transactions 索引测试（Avls.Kernel.Tests.Foundation.Transactions）
// 文件职责：验证 PendingWorkIndex 的 (DueAt, OrderSequence) 严格 FIFO 全序、无墓碑物理删除、
//           持久不可变分叉隔离、双索引一致性自检 VerifyConsistency 及防 ABA WorkId 不复用语义。
// ============================================================================

using System.Collections;
using System.Reflection;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;

using static Avls.Kernel.Tests.Foundation.Primitives.BinaryFixture;

namespace Avls.Kernel.Tests.Foundation.Transactions;

/// <summary>
/// 针对 <see cref="PendingWorkIndex"/> 的数据结构与不变式单元测试套件。
/// </summary>
public sealed class PendingWorkIndexTests
{
    private static (RuntimeScopeToken Scope, OwnerId Owner, TransactionHandle Tx) CreateTestContext()
    {
        var scope = new RuntimeScopeToken(new RuntimeId("pending.idx"));
        var owner = new OwnerId(scope, 1, new NamespaceId("ns.work"), new SymbolName("worker"));
        var tx = new TransactionHandle(
            scope,
            0,
            owner,
            new NamespaceId("ns.work"),
            new SymbolName("run"),
            TransactionPermissions.All,
            RejectionPolicy.MustSucceed);
        return (scope, owner, tx);
    }

    /// <summary>
    /// 验证乱序插入后的索引严格按 <c>(DueAt, OrderSequence)</c> 升序排列，并正确筛选到期队首。
    /// </summary>
    [Fact]
    public void PendingWorkIndex_OutOfOrderInsertions_ShouldMaintainStrictFifoOrderByDueAtAndSequence()
    {
        var (scope, owner, tx) = CreateTestContext();
        PendingWorkIndex index0 = PendingWorkIndex.Empty(scope);
        Assert.Equal(0, index0.Count);
        Assert.False(index0.TryPeekEarliest(out _));
        Assert.True(index0.VerifyConsistency(out string emptyErr), emptyErr);

        var t100 = new LogicalInstant(100);
        var t200 = new LogicalInstant(200);
        var t300 = new LogicalInstant(300);

        var ownerPrincipal = CallerPrincipal.FromOwner(owner);
        var e1 = new PendingWorkEntry(new WorkId(scope, 1), tx, EncodeInt(1), new WorkOrderKey(t200, 10), new WorkIssuer(WorkIssuerKind.External, default), RejectionPolicy.MustSucceed, null);
        var e2 = new PendingWorkEntry(new WorkId(scope, 2), tx, EncodeInt(2), new WorkOrderKey(t100, 12), new WorkIssuer(WorkIssuerKind.Owner, ownerPrincipal), RejectionPolicy.MustSucceed, null);
        var e3 = new PendingWorkEntry(new WorkId(scope, 3), tx, EncodeInt(3), new WorkOrderKey(t100, 11), new WorkIssuer(WorkIssuerKind.Owner, ownerPrincipal), RejectionPolicy.Consumable, e1.Id);
        var e4 = new PendingWorkEntry(new WorkId(scope, 4), tx, EncodeInt(4), new WorkOrderKey(t300, 13), new WorkIssuer(WorkIssuerKind.External, default), RejectionPolicy.MustSucceed, null);

        PendingWorkIndex index = index0.Add(e1).Add(e2).Add(e3).Add(e4);

        // 1. 原空索引未受持久更新影响。
        Assert.Equal(0, index0.Count);
        Assert.Equal(4, index.Count);
        Assert.True(index.VerifyConsistency(out string consistencyError), consistencyError);

        // 2. 快照序列严格为: e3(t100, seq11) -> e2(t100, seq12) -> e1(t200, seq10) -> e4(t300, seq13)。
        var descriptors = index.SnapshotDescriptors();
        Assert.Equal([e3.Id, e2.Id, e1.Id, e4.Id], descriptors.Select(d => d.Id).ToArray());

        Assert.True(index.TryPeekEarliest(out PendingWorkEntry? earliest));
        Assert.Equal(e3.Id, earliest!.Id);

        Assert.False(index.TryPeekEarliestDue(new LogicalInstant(99), out _));
        Assert.True(index.TryPeekEarliestDue(t100, out PendingWorkEntry? dueAt100));
        Assert.Equal(e3.Id, dueAt100!.Id);
        Assert.True(index.TryPeekEarliestDue(t300, out PendingWorkEntry? dueAt300));
        Assert.Equal(e3.Id, dueAt300!.Id);
    }

    /// <summary>
    /// 验证 <see cref="PendingWorkIndex.TryRemove"/> 执行真正的无墓碑物理删除，双索引底层容量同步缩减。
    /// </summary>
    [Fact]
    public void PendingWorkIndex_TryRemove_ShouldPhysicallyDeleteWithoutTombstones()
    {
        var (scope, owner, tx) = CreateTestContext();
        PendingWorkIndex index = PendingWorkIndex.Empty(scope);

        var workIds = new List<WorkId>();
        for (int i = 1; i <= 10; i++)
        {
            var id = new WorkId(scope, i);
            workIds.Add(id);
            index = index.Add(new PendingWorkEntry(
                id,
                tx,
                EncodeInt(i),
                new WorkOrderKey(new LogicalInstant(i * 10), i),
                new WorkIssuer(WorkIssuerKind.Owner, CallerPrincipal.FromOwner(owner)),
                RejectionPolicy.MustSucceed,
                null));
        }

        FieldInfo byIdField = typeof(PendingWorkIndex).GetField("_byId", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo orderedField = typeof(PendingWorkIndex).GetField("_ordered", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // 1. 删除头部、中部与尾部条目后，两张底层持久字典的真实元素数必须同步缩减，无任何墓碑占位。
        Assert.True(index.TryRemove(workIds[0], out PendingWorkEntry? removed0, out index));
        Assert.Equal(workIds[0], removed0!.Id);
        Assert.True(index.TryRemove(workIds[4], out PendingWorkEntry? removed4, out index));
        Assert.Equal(workIds[4], removed4!.Id);
        Assert.True(index.TryRemove(workIds[9], out PendingWorkEntry? removed9, out index));
        Assert.Equal(workIds[9], removed9!.Id);

        Assert.Equal(7, index.Count);
        Assert.Equal(7, ((ICollection)byIdField.GetValue(index)!).Count);
        Assert.Equal(7, ((ICollection)orderedField.GetValue(index)!).Count);
        Assert.True(index.VerifyConsistency(out string err), err);

        // 2. 再次移除已删 WorkId（含 ABA 检查）或默认值返回 false，且不改变索引实例。
        Assert.False(index.TryRemove(workIds[4], out _, out PendingWorkIndex unchanged));
        Assert.Same(index, unchanged);
        Assert.False(index.TryGet(workIds[4], out _));

        // 3. 持续清空至 0 项，底层两张字典均归零且一致。
        foreach (WorkId id in workIds)
        {
            index.TryRemove(id, out _, out index);
        }

        Assert.Equal(0, index.Count);
        Assert.Empty((IEnumerable)byIdField.GetValue(index)!);
        Assert.Empty((IEnumerable)orderedField.GetValue(index)!);
        Assert.Empty(index.SnapshotDescriptors());
        Assert.True(index.VerifyConsistency(out string finalErr), finalErr);
    }

    /// <summary>
    /// 验证索引拒绝重复 <see cref="WorkId"/>、重复 <see cref="WorkOrderKey"/> 与跨运行实例标识，且保持已删身份永不匹配新工作。
    /// </summary>
    [Fact]
    public void PendingWorkIndex_DuplicateAndForeignScopeGuards_ShouldThrowAndPreserveAbaSafety()
    {
        var (scope, owner, tx) = CreateTestContext();
        var foreignScope = new RuntimeScopeToken(new RuntimeId("pending.idx"));
        var foreignOwner = new OwnerId(foreignScope, 1, new NamespaceId("ns.work"), new SymbolName("worker"));
        var foreignTx = new TransactionHandle(
            foreignScope,
            0,
            foreignOwner,
            new NamespaceId("ns.work"),
            new SymbolName("run"),
            TransactionPermissions.All,
            RejectionPolicy.MustSucceed);

        var id1 = new WorkId(scope, 1);
        var id2 = new WorkId(scope, 2);
        var key1 = new WorkOrderKey(new LogicalInstant(50), 1);
        var key2 = new WorkOrderKey(new LogicalInstant(50), 2);

        PendingWorkIndex index = PendingWorkIndex.Empty(scope)
            .Add(new PendingWorkEntry(id1, tx, EncodeInt(1), key1, new WorkIssuer(WorkIssuerKind.External, default), RejectionPolicy.MustSucceed, null));

        // 1. 重复 WorkId 或重复 WorkOrderKey 抛出 InvalidOperationException。
        Assert.Throws<InvalidOperationException>(() => index.Add(
            new PendingWorkEntry(id1, tx, EncodeInt(9), key2, new WorkIssuer(WorkIssuerKind.External, default), RejectionPolicy.MustSucceed, null)));
        Assert.Throws<InvalidOperationException>(() => index.Add(
            new PendingWorkEntry(id2, tx, EncodeInt(9), key1, new WorkIssuer(WorkIssuerKind.External, default), RejectionPolicy.MustSucceed, null)));

        // 2. 跨作用域或未初始化 WorkId 抛出 ArgumentException；TryGet/TryRemove 对跨作用域干净返回 false。
        var foreignId = new WorkId(foreignScope, 1);
        Assert.Throws<ArgumentException>(() => index.Add(
            new PendingWorkEntry(foreignId, foreignTx, EncodeInt(1), key2, new WorkIssuer(WorkIssuerKind.External, default), RejectionPolicy.MustSucceed, null)));
        Assert.False(index.TryGet(foreignId, out _));
        Assert.False(index.TryRemove(foreignId, out _, out _));

        // 3. 删除 id1 后添加新的 id2（占用新顺序号），旧 id1 永不命中 id2。
        Assert.True(index.TryRemove(id1, out _, out PendingWorkIndex afterRemove));
        PendingWorkIndex afterReinsert = afterRemove.Add(
            new PendingWorkEntry(id2, tx, EncodeInt(2), key2, new WorkIssuer(WorkIssuerKind.Owner, CallerPrincipal.FromOwner(owner)), RejectionPolicy.MustSucceed, null));

        Assert.False(afterReinsert.TryGet(id1, out _));
        Assert.True(afterReinsert.TryGet(id2, out PendingWorkEntry? entry2));
        Assert.Equal(id2, entry2!.Id);
        Assert.True(afterReinsert.VerifyConsistency(out string err), err);
    }
}
