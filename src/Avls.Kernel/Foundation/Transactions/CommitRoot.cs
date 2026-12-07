// ============================================================================
// 模块分层：K0 - Foundation.Transactions（Avls.Kernel.Foundation.Transactions）
// 文件职责：定义运行实例的不可变全局提交根 CommitRoot，聚合逻辑时间、版本号、
//           权威状态存储、待处理工作索引、单调排序计数器及最近一次提交记录。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;

namespace Avls.Kernel.Foundation.Transactions;

/// <summary>
/// 表示运行实例在某一提交点原子发布并对外一致可见的不可变权威根。
/// </summary>
internal sealed class CommitRoot
{
    internal CommitRoot(
        RuntimeScopeToken scope,
        LogicalInstant now,
        Revision revision,
        StateStore state,
        PendingWorkIndex pendingWork,
        long orderSequence,
        long sameInstantWorkCount,
        CommitRecord? lastCommitRecord)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(pendingWork);
        ArgumentOutOfRangeException.ThrowIfNegative(orderSequence);
        ArgumentOutOfRangeException.ThrowIfNegative(sameInstantWorkCount);

        Scope = scope;
        Now = now;
        Revision = revision;
        State = state;
        PendingWork = pendingWork;
        OrderSequence = orderSequence;
        SameInstantWorkCount = sameInstantWorkCount;
        LastCommitRecord = lastCommitRecord;
    }

    internal RuntimeScopeToken Scope { get; }

    /// <summary>运行实例当前唯一的权威模拟时刻。</summary>
    internal LogicalInstant Now { get; }

    /// <summary>单调提交版本号。</summary>
    internal Revision Revision { get; }

    /// <summary>权威隔离状态存储。</summary>
    internal StateStore State { get; }

    /// <summary>当前未执行待处理工作索引。</summary>
    internal PendingWorkIndex PendingWork { get; }

    /// <summary>已提交生效的最高确定性安排序号；事务回滚后随旧根保持不变。</summary>
    internal long OrderSequence { get; }

    /// <summary>
    /// 在当前 <see cref="Now"/> 时刻已连续执行的同刻工作计数；跨 <c>AdvanceTo</c> 调用保持，
    /// 仅当正时间推进提交或显式授予额外额度时重置/放宽。
    /// </summary>
    internal long SameInstantWorkCount { get; }

    /// <summary>产生本提交根的审计记录。</summary>
    internal CommitRecord? LastCommitRecord { get; }

    /// <summary>
    /// 基于当前不可变提交根构造线程安全的只读快照。
    /// </summary>
    internal StateSnapshot CreateSnapshot() => new(Scope, Now, Revision, State);
}
