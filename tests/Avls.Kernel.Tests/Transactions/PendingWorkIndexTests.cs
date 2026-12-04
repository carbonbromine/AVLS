// ============================================================================
// 模块分层：Test - Layer 1 Transactions 验收测试（Avls.Kernel.Tests.Transactions）
// 文件职责：验证 R08/G08 事务化不可变持久化有序工作索引 PendingWorkIndex 的结构共享不可变性、
//           活跃/阻塞双索引一致性、重复 WorkId/OrderKey 拒绝、到期操作收集
//           以及固定随机种子下 1 / 64 / 256 / 1024 规模的随机操作参考预言机等价性。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Tests.Transactions;

/// <summary>
/// 针对 <c>PendingWorkIndex</c>（R08 / G08）持久化不可变性与确定性全序语义的 L1.1 验收测试。
/// </summary>
public sealed class PendingWorkIndexTests
{
    private static readonly NamespaceId TestNs = new("test.work");

    /// <summary>
    /// R08 / G08：验证空索引的计数、窥视、到期收集、诊断投影与一致性不变式。
    /// </summary>
    [Fact]
    public void EmptyIndex_HasZeroCountsAndPassesConsistency()
    {
        var empty = PendingWorkIndex.Empty;

        Assert.Equal(0, empty.ActiveCount);
        Assert.Equal(0, empty.BlockedCount);
        Assert.Equal(0, empty.TotalCount);
        Assert.False(empty.TryPeekEarliestActive(out _));
        Assert.False(empty.TryPeekEarliestDueActive(new LogicalInstant(100), out _));
        Assert.Empty(empty.CollectDueOperationsAtEarliest(new LogicalInstant(100)));
        Assert.Empty(empty.GetActiveOrderedProjection());
        Assert.Empty(empty.GetBlockedOrderedProjection());
        Assert.True(empty.VerifyConsistency(out var error), error);
    }

    /// <summary>
    /// R08 / G08：验证新增、移除、阻塞迁移、阻塞失败更新与阻塞移除均保持历史索引实例完全不可变。
    /// </summary>
    [Fact]
    public void PersistentMutations_LeavePreviousIndexInstancesUnchanged()
    {
        var (scope, participant, ops) = CreateFixture(opCount: 2);
        var id1 = new WorkId(scope, 1);
        var id2 = new WorkId(scope, 2);
        var entry1 = CreateEntry(id1, ops[0], new WorkOrderKey(new LogicalInstant(20), 0, 1), participant);
        var entry2 = CreateEntry(id2, ops[1], new WorkOrderKey(new LogicalInstant(10), 0, 2), participant);

        var v0 = PendingWorkIndex.Empty;
        var v1 = v0.AddActive(entry1);
        var v2 = v1.AddActive(entry2);

        // v2 最早项应为 entry2（EffectiveAt=10），尽管其 IssuanceSerial 与 OrderSequence 更大。
        Assert.True(v2.TryPeekEarliestActive(out var earliestV2));
        Assert.Equal(id2, earliestV2.Id);

        // 阻塞 entry2 -> 生成 v3，v2 仍保留 2 个活跃项与 0 个阻塞项。
        var fail1 = CreateFailure("fault.first", attemptCount: 1, rev: 1, instant: 10);
        var v3 = v2.MoveActiveToBlocked(id2, fail1);

        // 更新阻塞项诊断 -> 生成 v4，v3 仍保留第 1 次失败诊断。
        var fail2 = CreateFailure("fault.second", attemptCount: 2, rev: 2, instant: 10);
        var v4 = v3.UpdateBlockedFailure(id2, fail2);

        // 从活跃移除 entry1 -> 生成 v5；从阻塞移除 entry2 -> 生成 v6。
        Assert.True(v4.TryRemoveActive(id1, out var removedActive, out var v5));
        Assert.Equal(id1, removedActive.Id);
        Assert.True(v5.TryRemoveBlocked(id2, out var removedBlocked, out var v6));
        Assert.Equal(id2, removedBlocked.Id);
        Assert.Equal(2, removedBlocked.AttemptCount);

        // 对不存在 ID 执行移除应返回 false 且原样返回自身引用。
        Assert.False(v5.TryRemoveActive(id1, out _, out var unchangedActive));
        Assert.Same(v5, unchangedActive);
        Assert.False(v6.TryRemoveBlocked(id2, out _, out var unchangedBlocked));
        Assert.Same(v6, unchangedBlocked);

        // 校验全部历史版本仍完整保留原貌。
        Assert.Equal(0, v0.TotalCount);

        Assert.Equal(1, v1.ActiveCount);
        Assert.True(v1.TryPeekEarliestActive(out var eV1));
        Assert.Equal(id1, eV1.Id);

        Assert.Equal(2, v2.ActiveCount);
        Assert.Equal(0, v2.BlockedCount);
        Assert.True(v2.TryGetActive(id2, out _));

        Assert.Equal(1, v3.ActiveCount);
        Assert.Equal(1, v3.BlockedCount);
        Assert.Equal(2, v3.TotalCount);
        Assert.True(v3.TryGetBlocked(id2, out var bV3));
        Assert.Equal("fault.first", bV3.LastFailure?.Code);
        Assert.Equal(1, bV3.AttemptCount);

        Assert.True(v4.TryGetBlocked(id2, out var bV4));
        Assert.Equal("fault.second", bV4.LastFailure?.Code);
        Assert.Equal(2, bV4.AttemptCount);

        Assert.Equal(0, v5.ActiveCount);
        Assert.Equal(1, v5.BlockedCount);
        Assert.Equal(0, v6.TotalCount);

        foreach (var snapshot in new[] { v0, v1, v2, v3, v4, v5, v6 })
        {
            Assert.True(snapshot.VerifyConsistency(out var err), err);
        }
    }

    /// <summary>
    /// R08 / G08：验证活跃或阻塞集合中重复的 <see cref="WorkId"/>、重复的 <see cref="WorkOrderKey"/>
    /// 以及对缺失工作执行阻塞/更新均被明确拒绝。
    /// </summary>
    [Fact]
    public void DuplicateWorkIdOrOrderKey_AndInvalidStateTransitions_AreRejectedCleanly()
    {
        var (scope, participant, ops) = CreateFixture(opCount: 2);
        var id1 = new WorkId(scope, 1);
        var id2 = new WorkId(scope, 2);
        var key1 = new WorkOrderKey(new LogicalInstant(100), 0, 1);
        var key2 = new WorkOrderKey(new LogicalInstant(100), 0, 2);

        var entry1 = CreateEntry(id1, ops[0], key1, participant);
        var withActive = PendingWorkIndex.Empty.AddActive(entry1);

        // 活跃集合内重复 WorkId。
        var dupActiveId = CreateEntry(id1, ops[1], key2, participant);
        Assert.Throws<InvalidOperationException>(() => withActive.AddActive(dupActiveId));

        // 活跃集合内不同 WorkId 但重复 WorkOrderKey。
        var dupOrderKey = CreateEntry(id2, ops[1], key1, participant);
        Assert.Throws<ArgumentException>(() => withActive.AddActive(dupOrderKey));

        // 阻塞集合内重复 WorkId。
        var failure = CreateFailure("err", 1, 1, 100);
        var withBlocked = withActive.MoveActiveToBlocked(id1, failure);
        Assert.Throws<InvalidOperationException>(() => withBlocked.AddActive(dupActiveId));

        // 对非活跃项执行阻塞、对非阻塞项执行更新均抛出 InvalidOperationException。
        Assert.Throws<InvalidOperationException>(() => withBlocked.MoveActiveToBlocked(id1, failure));
        Assert.Throws<InvalidOperationException>(() => withActive.UpdateBlockedFailure(id1, failure));

        // WorkOrderKey 边界校验。
        Assert.Throws<ArgumentOutOfRangeException>(() => new WorkOrderKey(LogicalInstant.Zero, microstep: -1, orderSequence: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WorkOrderKey(LogicalInstant.Zero, microstep: 0, orderSequence: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WorkOrderKey(LogicalInstant.Zero, microstep: 0, orderSequence: -5));
    }

    /// <summary>
    /// R08 / G08：验证 <c>CollectDueOperationsAtEarliest</c> 仅返回目标时刻的不重复活跃操作令牌，
    /// 严格按 <c>(Microstep, OrderSequence)</c> 首次出现顺序排列，不混入早于、晚于该时刻或已阻塞的工作项。
    /// </summary>
    [Fact]
    public void CollectDueOperationsAtEarliest_ReturnsExactDistinctOrderedOperations()
    {
        var (scope, participant, ops) = CreateFixture(opCount: 5);
        var t10 = new LogicalInstant(10);
        var t20 = new LogicalInstant(20);
        var t30 = new LogicalInstant(30);

        var index = PendingWorkIndex.Empty
            .AddActive(CreateEntry(new WorkId(scope, 1), ops[0], new WorkOrderKey(t10, 0, 1), participant))
            .AddActive(CreateEntry(new WorkId(scope, 2), ops[2], new WorkOrderKey(t20, 1, 5), participant))
            .AddActive(CreateEntry(new WorkId(scope, 3), ops[1], new WorkOrderKey(t20, 0, 4), participant))
            .AddActive(CreateEntry(new WorkId(scope, 4), ops[3], new WorkOrderKey(t20, 0, 2), participant))
            .AddActive(CreateEntry(new WorkId(scope, 5), ops[3], new WorkOrderKey(t20, 1, 3), participant))
            .AddActive(CreateEntry(new WorkId(scope, 6), ops[4], new WorkOrderKey(t20, 0, 1), participant))
            .AddActive(CreateEntry(new WorkId(scope, 7), ops[0], new WorkOrderKey(t30, 0, 6), participant));

        // 将 t20 上最早的 ops[4] 移入阻塞集合，验证它不再出现在活跃到期操作列表中。
        index = index.MoveActiveToBlocked(new WorkId(scope, 6), CreateFailure("blocked", 1, 1, 20));

        // t20 活跃项排序：(m=0,seq=2)->ops[3], (m=0,seq=4)->ops[1], (m=1,seq=3)->ops[3](重复), (m=1,seq=5)->ops[2]
        var dueAt20 = index.CollectDueOperationsAtEarliest(t20);
        Assert.Equal(new[] { ops[3], ops[1], ops[2] }, dueAt20.ToArray());

        // t10 仅包含 ops[0]；t15 无匹配；t30 仅包含 ops[0]。
        Assert.Equal(new[] { ops[0] }, index.CollectDueOperationsAtEarliest(t10).ToArray());
        Assert.Empty(index.CollectDueOperationsAtEarliest(new LogicalInstant(15)));
        Assert.Equal(new[] { ops[0] }, index.CollectDueOperationsAtEarliest(t30).ToArray());

        // TryPeekEarliestDueActive 边界判定。
        Assert.False(index.TryPeekEarliestDueActive(new LogicalInstant(9), out _));
        Assert.True(index.TryPeekEarliestDueActive(t10, out var dueAtNow));
        Assert.Equal(new WorkId(scope, 1), dueAtNow.Id);
    }

    /// <summary>
    /// R08 / G08：使用固定随机种子（<c>new Random(42 + initialCount)</c>）在 1、64、256、1024 规模下
    /// 混合未来时刻、同刻微步骤、乱序安排序号、随机取消、阻塞、失败更新与阻塞移除，
    /// 验证双索引一致性、到期操作集合、诊断投影与逐项排空顺序与排序预言机完全逐项一致。
    /// </summary>
    /// <param name="initialCount">初始填充的并发活跃工作项数量。</param>
    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    [InlineData(256)]
    [InlineData(1024)]
    public void RandomSeedOracle_MatchesSortedListAcrossInterleavedOperations(int initialCount)
    {
        var rng = new Random(42 + initialCount);
        var (scope, participant, ops) = CreateFixture(opCount: 6);

        var index = PendingWorkIndex.Empty;
        var oracleActive = new Dictionary<WorkId, PendingWorkEntry>(initialCount);
        var oracleBlocked = new Dictionary<WorkId, PendingWorkEntry>();
        var activeIds = new List<WorkId>(initialCount);
        var blockedIds = new List<WorkId>();
        var retiredIds = new List<WorkId>();

        long nextSerial = 1;
        long nextOrderSeq = 1;

        // 预生成乱序 OrderSequence 池，确保 IssuanceSerial 与 OrderSequence 独立变化。
        var shuffledSeqs = new long[initialCount];
        for (var i = 0; i < initialCount; i++)
        {
            shuffledSeqs[i] = nextOrderSeq++;
        }

        for (var i = shuffledSeqs.Length - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (shuffledSeqs[i], shuffledSeqs[j]) = (shuffledSeqs[j], shuffledSeqs[i]);
        }

        var instantBuckets = Math.Max(1, Math.Min(16, initialCount / 4 + 1));

        for (var i = 0; i < initialCount; i++)
        {
            var id = new WorkId(scope, nextSerial++);
            var effectiveAt = new LogicalInstant(rng.Next(0, instantBuckets) * 10L);
            var microstep = rng.Next(0, 5);
            var orderKey = new WorkOrderKey(effectiveAt, microstep, shuffledSeqs[i]);
            var op = ops[rng.Next(ops.Length)];
            var entry = CreateEntry(id, op, orderKey, participant);

            index = index.AddActive(entry);
            oracleActive.Add(id, entry);
            activeIds.Add(id);
        }

        Assert.True(index.VerifyConsistency(out var initErr), initErr);
        Assert.Equal(oracleActive.Count, index.ActiveCount);

        // 保存一份中间历史快照，用于验证后续交错变更不会污染旧版本。
        var checkpointIndex = index;
        var checkpointActiveCount = oracleActive.Count;

        // 交错执行随机新增、取消、阻塞、更新阻塞失败与移除阻塞。
        var mutationSteps = Math.Max(12, initialCount);
        var verifyStride = Math.Max(1, mutationSteps / 16);

        for (var step = 0; step < mutationSteps; step++)
        {
            var action = rng.Next(100);
            if (action < 30 || (activeIds.Count == 0 && blockedIds.Count == 0))
            {
                var id = new WorkId(scope, nextSerial++);
                var effectiveAt = new LogicalInstant(rng.Next(0, instantBuckets + 4) * 10L);
                var microstep = rng.Next(0, 5);
                var orderKey = new WorkOrderKey(effectiveAt, microstep, nextOrderSeq++);
                var op = ops[rng.Next(ops.Length)];
                var entry = CreateEntry(id, op, orderKey, participant);

                index = index.AddActive(entry);
                oracleActive.Add(id, entry);
                activeIds.Add(id);
            }
            else if (action < 55 && activeIds.Count > 0)
            {
                // 随机取消一个活跃项。
                var pick = RemoveAtSwap(activeIds, rng.Next(activeIds.Count));
                Assert.True(index.TryRemoveActive(pick, out var removed, out index));
                Assert.Equal(oracleActive[pick].OrderKey, removed.OrderKey);
                oracleActive.Remove(pick);
                retiredIds.Add(pick);
            }
            else if (action < 75 && activeIds.Count > 0)
            {
                // 随机将一个活跃项迁入阻塞集合。
                var pick = RemoveAtSwap(activeIds, rng.Next(activeIds.Count));
                var failure = CreateFailure($"block.{step}", attemptCount: 1, rev: step + 1, instant: oracleActive[pick].OrderKey.EffectiveAt.Ticks);
                index = index.MoveActiveToBlocked(pick, failure);
                var moved = oracleActive[pick].WithFailure(failure);
                oracleActive.Remove(pick);
                oracleBlocked.Add(pick, moved);
                blockedIds.Add(pick);
            }
            else if (action < 90 && blockedIds.Count > 0)
            {
                // 随机更新一个阻塞项的失败诊断。
                var pick = blockedIds[rng.Next(blockedIds.Count)];
                var nextAttempt = oracleBlocked[pick].AttemptCount + 1;
                var failure = CreateFailure($"retry.{step}", nextAttempt, rev: step + 1, instant: oracleBlocked[pick].OrderKey.EffectiveAt.Ticks);
                index = index.UpdateBlockedFailure(pick, failure);
                oracleBlocked[pick] = oracleBlocked[pick].WithFailure(failure);
            }
            else if (blockedIds.Count > 0)
            {
                // 随机移除一个阻塞项（模拟重试成功或授权处置）。
                var pick = RemoveAtSwap(blockedIds, rng.Next(blockedIds.Count));
                Assert.True(index.TryRemoveBlocked(pick, out var removed, out index));
                Assert.Equal(oracleBlocked[pick].AttemptCount, removed.AttemptCount);
                oracleBlocked.Remove(pick);
                retiredIds.Add(pick);
            }

            // 偶尔验证已退役的 WorkId 不会误删任何活跃项。
            if (retiredIds.Count > 0 && step % 17 == 0)
            {
                var stale = retiredIds[rng.Next(retiredIds.Count)];
                Assert.False(index.TryRemoveActive(stale, out _, out var same));
                Assert.Same(index, same);
            }

            if (step % verifyStride == 0)
            {
                Assert.True(index.VerifyConsistency(out var stepErr), $"Step {step}: {stepErr}");
                Assert.Equal(oracleActive.Count, index.ActiveCount);
                Assert.Equal(oracleBlocked.Count, index.BlockedCount);
                Assert.Equal(oracleActive.Count + oracleBlocked.Count, index.TotalCount);
            }
        }

        // 校验历史检查点未被破坏。
        Assert.Equal(checkpointActiveCount, checkpointIndex.ActiveCount);
        Assert.Equal(0, checkpointIndex.BlockedCount);
        Assert.True(checkpointIndex.VerifyConsistency(out var cpErr), cpErr);

        // 校验最终一致性与全量有序诊断投影。
        Assert.True(index.VerifyConsistency(out var finalErr), finalErr);

        var expectedActiveOrder = oracleActive.Values
            .OrderBy(e => e.OrderKey.EffectiveAt)
            .ThenBy(e => e.OrderKey.Microstep)
            .ThenBy(e => e.OrderKey.OrderSequence)
            .ToList();

        var expectedBlockedOrder = oracleBlocked.Values
            .OrderBy(e => e.OrderKey.EffectiveAt)
            .ThenBy(e => e.OrderKey.Microstep)
            .ThenBy(e => e.OrderKey.OrderSequence)
            .ToList();

        var activeProjection = index.GetActiveOrderedProjection();
        Assert.Equal(expectedActiveOrder.Select(e => e.Id), activeProjection.Select(d => d.Id));
        Assert.All(activeProjection, d => Assert.False(d.IsBlocked));

        var blockedProjection = index.GetBlockedOrderedProjection();
        Assert.Equal(expectedBlockedOrder.Select(e => e.Id), blockedProjection.Select(d => d.Id));
        Assert.Equal(expectedBlockedOrder.Select(e => e.AttemptCount), blockedProjection.Select(d => d.AttemptCount));
        Assert.All(blockedProjection, d => Assert.True(d.IsBlocked));

        // 校验 earliest 时刻的 CollectDueOperationsAtEarliest 与预言机逐项一致。
        if (expectedActiveOrder.Count > 0)
        {
            var earliestInstant = expectedActiveOrder[0].OrderKey.EffectiveAt;
            var expectedEarliestOps = expectedActiveOrder
                .Where(e => e.OrderKey.EffectiveAt == earliestInstant)
                .Select(e => e.Operation)
                .Distinct()
                .ToArray();

            Assert.Equal(expectedEarliestOps, index.CollectDueOperationsAtEarliest(earliestInstant).ToArray());
            Assert.Empty(index.CollectDueOperationsAtEarliest(new LogicalInstant(earliestInstant.Ticks - 1)));
        }

        // 逐项通过 TryPeekEarliestActive + TryRemoveActive 排空，验证顺序逐字节/逐项匹配预言机。
        var drained = new List<(WorkId Id, WorkOrderKey OrderKey)>(expectedActiveOrder.Count);
        var draining = index;
        while (draining.TryPeekEarliestActive(out var next))
        {
            drained.Add((next.Id, next.OrderKey));
            Assert.True(draining.TryRemoveActive(next.Id, out var removed, out draining));
            Assert.Equal(next.Id, removed.Id);
        }

        Assert.Equal(
            expectedActiveOrder.Select(e => (e.Id, e.OrderKey)),
            drained);
        Assert.Equal(0, draining.ActiveCount);
        Assert.Equal(expectedBlockedOrder.Count, draining.BlockedCount);
        Assert.True(draining.VerifyConsistency(out var drainedErr), drainedErr);
    }

    private static WorkId RemoveAtSwap(List<WorkId> list, int index)
    {
        var value = list[index];
        var last = list.Count - 1;
        list[index] = list[last];
        list.RemoveAt(last);
        return value;
    }

    private static (RuntimeScopeToken Scope, ParticipantId Participant, OperationToken[] Ops) CreateFixture(int opCount)
    {
        var scope = new RuntimeScopeToken(new RuntimeId(Guid.Parse("99999999-9999-9999-9999-999999999999")));
        var participant = new ParticipantId(scope, 1, TestNs, new SymbolName("worker"));
        var ops = new OperationToken[opCount];
        for (var i = 0; i < opCount; i++)
        {
            ops[i] = new OperationToken(scope, i, TestNs, new SymbolName($"cmd-{i}"), participant);
        }

        return (scope, participant, ops);
    }

    private static PendingWorkEntry CreateEntry(
        WorkId id,
        OperationToken op,
        WorkOrderKey orderKey,
        ParticipantId issuer) =>
        new(
            id,
            op,
            frozenPayload: id.IssuanceSerial,
            orderKey,
            causeWorkId: null,
            WorkIssuer.FromParticipant(issuer),
            ImmutableArray<StatePrecondition>.Empty,
            CommandRejectionDisposition.BlockForRecovery,
            allowManualExecutionWhenBlocked: false);

    private static WorkFailureInfo CreateFailure(string code, int attemptCount, long rev, long instant) =>
        new(
            category: "Fault",
            code,
            message: $"failure:{code}",
            exceptionType: typeof(InvalidOperationException).FullName,
            failedAtRevision: new Revision(rev),
            failedAtInstant: new LogicalInstant(instant),
            attemptCount);
}
