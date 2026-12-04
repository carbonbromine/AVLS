// ============================================================================
// 模块分层：Layer 1 - Transactions（Avls.Kernel.Transactions）
// 文件职责：定义事务私有草稿 TransactionDraft、单事务预算限制 TransactionLimits
//           以及用于解耦 Messaging 具体实现的窄内部调度/发行接口。
//           本文件不引用 Avls.Kernel.Messaging 或 Avls.Kernel.Scheduling。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;

namespace Avls.Kernel.Transactions;

/// <summary>
/// 封装单次顶层事务内强制执行的有界预算配置（全部须为正整数）。
/// </summary>
internal sealed record TransactionLimits(
    int MaxParticipantCallDepth,
    int MaxCandidateDepth,
    int MaxCandidateAttemptsPerTransaction,
    int MaxPendingWork,
    int MaxDerivedWorkPerTransaction,
    int MaxFactsPerTransaction);

/// <summary>
/// 单逻辑写者独占的工作身份发行序号分配器（对应 R01）。
/// </summary>
/// <remarks>
/// 该计数器位于草稿之外，候选拒绝、外层回滚或顶层事务故障均<strong>不得</strong>回滚其值；
/// 溢出时必须以 <c>checked</c> 语义抛出 <see cref="OverflowException"/>，严禁回绕。
/// </remarks>
internal interface IWorkSerialIssuer
{
    /// <summary>
    /// 分配下一个运行实例内永不复用的正整数发行序号。
    /// </summary>
    long IssueNextSerial();
}

/// <summary>
/// 描述由 R06 状态变化路由规则在顶层最终草稿阶段生成的一条待暂存同刻后续工作。
/// </summary>
internal readonly record struct DerivedWorkSpec(
    int RuleIndex,
    OperationToken TargetCommand,
    object? FrozenPayload,
    CommandRejectionDisposition DefaultRejectionDisposition,
    bool AllowManualExecutionWhenBlocked);

/// <summary>
/// 由 <c>Runtime</c> / <c>Messaging</c> 注入给 <see cref="TransactionSession"/> 的窄内部回调契约，
/// 用于保持 <c>Transactions</c> 模块对具体消息路由器的零编译依赖。
/// </summary>
internal interface ITransactionDispatcher
{
    /// <summary>
    /// 校验调用方权限并在目标参与者子帧中同步执行参与者操作。
    /// </summary>
    /// <returns>若操作接受返回 <see langword="true"/> 并输出冻结结果；正常拒绝返回 <see langword="false"/> 并输出原因。</returns>
    bool InvokeParticipant(
        OperationToken operation,
        ParticipantId caller,
        object? frozenRequest,
        Func<ParticipantId, Func<TransactionContext, (bool Accepted, object? FrozenResult, RejectionReason? Rejection)>, (bool Accepted, object? FrozenResult, RejectionReason? Rejection)> runInChildFrame,
        out object? frozenResult,
        out RejectionReason? rejection);

    /// <summary>
    /// 校验调用方是否获授权延迟安排指定命令，并返回该命令的默认拒绝处置策略与阻塞期人工执行标记。
    /// </summary>
    void AuthorizeDeferredCommand(
        OperationToken command,
        ParticipantId caller,
        out CommandRejectionDisposition defaultDisposition,
        out bool allowManualWhenBlocked);

    /// <summary>
    /// 校验调用方是否获授权签发指定事实键，并返回冻结元数据。
    /// </summary>
    void AuthorizeFact(
        int factKeyIndex,
        ParticipantId issuer,
        out NamespaceId ns,
        out SymbolName name,
        out ValueSlotIsolation isolation);

    /// <summary>
    /// 使用只读 <see cref="IReadOnlyStateView"/> 同步执行已注册查询（供事务内 QueryBefore/QueryCurrent 使用）。
    /// </summary>
    object? ExecuteQuery(int queryKeyIndex, IReadOnlyStateView view, object? frozenRequest);

    /// <summary>
    /// 在顶层提交最终约束全部通过后，按稳定顺序求值匹配已写状态槽位的 R06 状态变化路由规则。
    /// </summary>
    ImmutableArray<DerivedWorkSpec> EvaluateStateChangeRules(
        ImmutableSortedSet<int> writtenSlots,
        TransactionValidationView view);
}

/// <summary>
/// 维护单次事务或单个试探候选的可回滚私有草稿。
/// </summary>
/// <remarks>
/// 所有集合字段均为持久化不可变结构，因此 <see cref="CreateChild"/> 与 <see cref="AdoptChild"/>
/// 均为 O(1) 引用赋值，绝不修改父草稿或已提交 <see cref="CommitRoot"/>。
/// <see cref="LastOrderSequence"/> 存放在草稿中，候选拒绝时自然回滚不产生语义排序空洞；
/// 与之相对，<see cref="WorkId.IssuanceSerial"/> 由外部 <see cref="IWorkSerialIssuer"/> 分配且永不回滚。
/// </remarks>
internal sealed class TransactionDraft
{
    /// <summary>基于当前已提交根初始化顶层事务草稿。</summary>
    internal TransactionDraft(
        StateStore currentState,
        PendingWorkIndex pendingWork,
        LogicalInstant now,
        long baseMicrostep,
        long lastOrderSequence)
    {
        CurrentState = currentState;
        PendingWork = pendingWork;
        Now = now;
        BaseMicrostep = baseMicrostep;
        LastOrderSequence = lastOrderSequence;
        WrittenSlots = ImmutableSortedSet<int>.Empty;
        ScheduledWorkIds = ImmutableList<WorkId>.Empty;
        CancelledWorkIds = ImmutableList<WorkId>.Empty;
        ConsumedWorkIds = ImmutableList<WorkId>.Empty;
        StagedFacts = ImmutableList<StagedFact>.Empty;
        DerivedWorkCount = 0;
        IsRejected = false;
        Rejection = null;
    }

    private TransactionDraft(TransactionDraft parent)
    {
        CurrentState = parent.CurrentState;
        PendingWork = parent.PendingWork;
        Now = parent.Now;
        BaseMicrostep = parent.BaseMicrostep;
        LastOrderSequence = parent.LastOrderSequence;
        WrittenSlots = parent.WrittenSlots;
        ScheduledWorkIds = parent.ScheduledWorkIds;
        CancelledWorkIds = parent.CancelledWorkIds;
        ConsumedWorkIds = parent.ConsumedWorkIds;
        StagedFacts = parent.StagedFacts;
        DerivedWorkCount = parent.DerivedWorkCount;
        IsRejected = false;
        Rejection = null;
    }

    /// <summary>当前草稿可见的最新状态存储。</summary>
    internal StateStore CurrentState { get; set; }

    /// <summary>当前草稿可见的持久化有序工作索引。</summary>
    internal PendingWorkIndex PendingWork { get; set; }

    /// <summary>当前草稿对应的有效逻辑时刻（边界事务中为区间终点 <c>end</c>）。</summary>
    internal LogicalInstant Now { get; }

    /// <summary>当前执行所处的基线微步骤（工作项为自身微步骤；边界事务为 0）。仅在实际产生同刻后续工作时执行 <c>checked(BaseMicrostep + 1)</c>。</summary>
    internal long BaseMicrostep { get; }

    /// <summary>按 <c>checked</c> 语义计算同刻派生后续工作应落入的下一微步骤编号。</summary>
    internal long ComputeFollowUpMicrostep() => checked(BaseMicrostep + 1);

    /// <summary>当前草稿内已分配的最大逻辑安排序号（候选失败时随草稿丢弃回滚）。</summary>
    internal long LastOrderSequence { get; set; }

    /// <summary>当前草稿内显式写入过的状态槽位索引有序集合（用于 R06 与提交记录）。</summary>
    internal ImmutableSortedSet<int> WrittenSlots { get; set; }

    /// <summary>当前草稿内新增的待处理工作身份日志（按暂存顺序）。</summary>
    internal ImmutableList<WorkId> ScheduledWorkIds { get; set; }

    /// <summary>当前草稿内取消的待处理工作身份日志（按取消顺序）。</summary>
    internal ImmutableList<WorkId> CancelledWorkIds { get; set; }

    /// <summary>当前草稿内消费的待处理工作身份日志。</summary>
    internal ImmutableList<WorkId> ConsumedWorkIds { get; set; }

    /// <summary>当前草稿内暂存的未发布事实记录列表。</summary>
    internal ImmutableList<StagedFact> StagedFacts { get; set; }

    /// <summary>当前草稿内累计新增的派生工作数量（用于强制执行单事务派生上限）。</summary>
    internal int DerivedWorkCount { get; set; }

    /// <summary>指示当前草稿作用域是否已因直接参与者拒绝而进入不可提交的拒绝态。</summary>
    internal bool IsRejected { get; private set; }

    /// <summary>当 <see cref="IsRejected"/> 为 <see langword="true"/> 时的拒绝原因。</summary>
    internal RejectionReason? Rejection { get; private set; }

    /// <summary>将当前草稿标记为已拒绝，防止后续忽略拒绝结果继续写入或提交半成品。</summary>
    internal void MarkRejected(RejectionReason reason)
    {
        if (!IsRejected)
        {
            IsRejected = true;
            Rejection = reason;
        }
    }

    /// <summary>在 O(1) 内以当前草稿为基线派生隔离的子候选草稿。</summary>
    internal TransactionDraft CreateChild() => new(this);

    /// <summary>在 O(1) 内将已通过校验的子候选草稿原子合并回直接父草稿。</summary>
    internal void AdoptChild(TransactionDraft child)
    {
        CurrentState = child.CurrentState;
        PendingWork = child.PendingWork;
        LastOrderSequence = child.LastOrderSequence;
        WrittenSlots = child.WrittenSlots;
        ScheduledWorkIds = child.ScheduledWorkIds;
        CancelledWorkIds = child.CancelledWorkIds;
        ConsumedWorkIds = child.ConsumedWorkIds;
        StagedFacts = child.StagedFacts;
        DerivedWorkCount = child.DerivedWorkCount;
    }
}
