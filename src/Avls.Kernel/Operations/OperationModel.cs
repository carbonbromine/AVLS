// ============================================================================
// 模块分层：Layer 1 - 通用任务契约 (Avls.Kernel.Operations)
// 文件职责：描述可拒绝的生命周期请求与已提交快照，不定义任务的领域含义。
// ============================================================================

namespace Avls.Kernel.Operations;

/// <summary>实际执行的通用任务生命周期。</summary>
public enum OperationStatus
{
    /// <summary>已接受但尚未开始；等待期不持有资源。</summary>
    Pending,
    /// <summary>正在执行，有效时长随逻辑区间累计。</summary>
    Running,
    /// <summary>已经开始但暂停；保留历史和显式保留的资源。</summary>
    Paused,
    /// <summary>满足完成条件并正常终结。</summary>
    Completed,
    /// <summary>已取消或等待到期，不可恢复。</summary>
    Cancelled,
    /// <summary>执行故障且不能继续，不可恢复。</summary>
    Faulted
}

/// <summary>请求对已存在任务施加的显式状态转换。</summary>
public enum OperationTransition
{
    /// <summary>在等待尚有效时启动 Pending 任务。</summary>
    Activate,
    /// <summary>暂停允许暂停的 Running 任务。</summary>
    Pause,
    /// <summary>原 ID 恢复一个 Paused 任务。</summary>
    Resume,
    /// <summary>在得到确认且满足目标时正常完成。</summary>
    Complete,
    /// <summary>取消一个非终态任务。</summary>
    Cancel,
    /// <summary>以故障终结一个非终态任务。</summary>
    Fail
}

/// <summary>明确接受 Pending 的等待资料；没有此资料则创建时必须是 Running。</summary>
/// <param name="Reason">非空等待理由。</param>
/// <param name="RecheckKey">上层决定何时复核所需的非空键；内核不会自动重试启动。</param>
/// <param name="ExpiresAt">必须严格晚于创建边界的逻辑到期时刻。</param>
public sealed record OperationWait(string Reason, string RecheckKey, DateTimeOffset ExpiresAt);

/// <summary>创建任务并开始执行，或明确接受一个有界等待项。</summary>
/// <param name="Id">需由本模块拥有且从未创建的 ID。</param>
/// <param name="CanPause">是否允许显式 Pause。</param>
/// <param name="Wait">可选等待资料；为空时创建为 Running。</param>
/// <param name="ProgressUnit">可选工作量单位；为空时任务不具有工作进度度量。</param>
/// <param name="CompletionTarget">可选的正整数工作量完成目标；必须同时配置单位。</param>
public readonly record struct OperationStart(OperationId Id, bool CanPause = true, OperationWait? Wait = null,
    string? ProgressUnit = null, long? CompletionTarget = null);

/// <summary>修改非终态任务生命周期的请求。</summary>
/// <param name="Id">真实任务标识。</param>
/// <param name="Transition">请求的转换，需符合原状态。</param>
/// <param name="Reason">非空可审计理由；不由内核解释其领域含义。</param>
/// <param name="CompletionConfirmed">仅 Complete 使用；获权处理器明确确认完成条件为真。</param>
public readonly record struct OperationChange(OperationId Id, OperationTransition Transition, string Reason,
    bool CompletionConfirmed = false);

/// <summary>为正在执行的任务登记一个非负、指明单位的有效工作量增量。</summary>
/// <param name="Id">真实且此前正在 Running 的任务。</param>
/// <param name="Unit">必须与注册工作量单位一致。</param>
/// <param name="Delta">非负固定刻度增量；溢出将拒绝整个计划。</param>
public readonly record struct OperationWork(OperationId Id, string Unit, long Delta);

/// <summary>可选的已提交工作量度量，与时间独立。</summary>
/// <param name="Unit">注册单位。</param>
/// <param name="Amount">已积累的非负刻度。</param>
/// <param name="Target">可选的完成阈值；达到后不隐式完成。</param>
public sealed record OperationProgress(string Unit, long Amount, long? Target);

/// <summary>协调器发布的一个任务视图；复制该记录不改变运行时状态。</summary>
/// <param name="Id">不随恢复改变的标识。</param>
/// <param name="Status">已提交的通用生命周期。</param>
/// <param name="CanPause">注册的暂停许可。</param>
/// <param name="Wait">当前尚未启动任务的有界等待资料；其他状态为空。</param>
/// <param name="StartedAt">实际开始逻辑时刻；未曾开始则为空。</param>
/// <param name="EndedAt">终结逻辑时刻；非终态为空。</param>
/// <param name="ActiveDuration">只在 Running 的上一个逻辑区间累计。</param>
/// <param name="Progress">可选的有效工作量；与自然耗时、执行时长相互独立。</param>
/// <param name="Revision">最近一次任务状态或度量写入对应的提交版本。</param>
/// <param name="LastTransitionAt">最近一次生命周期变化的逻辑时刻。</param>
/// <param name="LastReason">最近一次生命周期变化的理由或通用原因码。</param>
/// <param name="CausationId">最近一次生命周期变化的命令 ID（技术到期可为空）。</param>
public sealed record OperationSnapshot(OperationId Id, OperationStatus Status, bool CanPause, OperationWait? Wait,
    DateTimeOffset? StartedAt, DateTimeOffset? EndedAt, TimeSpan ActiveDuration, OperationProgress? Progress,
    long Revision, DateTimeOffset LastTransitionAt, string LastReason, Guid? CausationId);
