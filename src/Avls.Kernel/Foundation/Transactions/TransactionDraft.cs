// ============================================================================
// 模块分层：K0 - Foundation.Transactions（Avls.Kernel.Foundation.Transactions）
// 文件职责：定义单次顶层事务私有草稿 TransactionDraft，集中暂存尚未提交的状态变更、
//           待处理工作增删、拟提交时刻、安排序号及被写入状态键集合。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;

namespace Avls.Kernel.Foundation.Transactions;

/// <summary>
/// 承载单次顶层事务执行期间所有暂存变更的私有可变草稿，由唯一 <see cref="TransactionSession"/> 拥有。
/// </summary>
/// <remarks>
/// 本草稿中的所有状态、工作安排与逻辑时刻在通过全部最终约束并构造新 <see cref="CommitRoot"/> 之前
/// 对外完全不可见；若事务拒绝或故障，整个草稿连同派生工作与取消操作一并丢弃。
/// </remarks>
internal sealed class TransactionDraft
{
    internal TransactionDraft(
        CommitRoot beforeRoot,
        LogicalInstant proposedNow,
        PendingWorkIndex initialPendingWork)
    {
        ArgumentNullException.ThrowIfNull(beforeRoot);
        ArgumentNullException.ThrowIfNull(initialPendingWork);

        BeforeState = beforeRoot.State;
        CurrentState = beforeRoot.State;
        CurrentPendingWork = initialPendingWork;
        Now = proposedNow;
        LastOrderSequence = beforeRoot.OrderSequence;
        WrittenKeys = ImmutableSortedSet.CreateBuilder<StateHandle>();
    }

    /// <summary>基线提交根的不可变状态视图（整个草稿生命周期内保持不变）。</summary>
    internal StateStore BeforeState { get; }

    /// <summary>当前草稿累计写入后的最新状态存储。</summary>
    internal StateStore CurrentState { get; set; }

    /// <summary>当前草稿累计增删后的待处理工作索引。</summary>
    internal PendingWorkIndex CurrentPendingWork { get; set; }

    /// <summary>当前事务草稿拟提交的目标逻辑时刻。</summary>
    internal LogicalInstant Now { get; }

    /// <summary>草稿内已分配的最大安排序号（提交失败时随草稿一同丢弃）。</summary>
    internal long LastOrderSequence { get; set; }

    /// <summary>记录本次草稿内发生过写入的全部状态键标识，供纯最终约束查验。</summary>
    internal ImmutableSortedSet<StateHandle>.Builder WrittenKeys { get; }
}
