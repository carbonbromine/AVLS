// ============================================================================
// 模块分层：K1 - Runtime.Execution（Avls.Kernel.Runtime.Execution）
// 文件职责：定义运行时生命周期状态、停止原因、全部外部可观察回执契约（含强类型与结构化
//           ExecuteReceipt）、窄驱动结果 DriverStepResult 与不透明预备工作请求 PreparedWorkRequest。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;

namespace Avls.Kernel.Runtime.Execution;

/// <summary>
/// 表示 <see cref="KernelRuntime"/> 当前所处的总体生命周期状态。
/// </summary>
public enum RuntimeStatus
{
    /// <summary>正常运行中，可接纳外部请求并推进逻辑时间。</summary>
    Running = 0,

    /// <summary>因必要工作失败、边界错误或协议违例进入故障停机保护状态；可通过 <c>TryClearFault</c> 恢复。</summary>
    Faulted = 1,

    /// <summary>已不可逆关闭，拒绝一切新修改或推进，仅保留只读快照与历史查询。</summary>
    Closed = 2
}

/// <summary>
/// 标识单步执行 <c>Step</c> 或批量推进 <c>AdvanceTo</c> 的停止原因。
/// </summary>
public enum ExecutionStopReason
{
    /// <summary>已抵达目标时刻且当前无待执行的到期工作。</summary>
    Completed = 0,

    /// <summary>本次 <c>Step</c> 成功执行了一个到期工作或完成了一个正时间边界提交。</summary>
    StepExecuted = 1,

    /// <summary>触及单次/异步请求步数上限、提交记录上限或同刻连续工作上限，剩余工作安全保留。</summary>
    BudgetExhausted = 2,

    /// <summary>执行期间或前置状态下遇到未恢复故障，已停止推进并保留基线根。</summary>
    Faulted = 3,

    /// <summary>运行时已关闭，未发生任何新提交。</summary>
    Closed = 4
}

/// <summary>
/// 标识一次外部 <c>Execute</c> 或 <c>ExecuteExport</c> 请求的最终结算或终止状态。
/// </summary>
public enum ExecuteStatus
{
    /// <summary>请求已接纳、执行并通过全部最终约束，可安全读取隔离返回值。</summary>
    Committed = 0,

    /// <summary>请求未授权、参数非法、公共能力不可用，或该 <c>Consumable</c> 工作执行时发生显式业务拒绝。</summary>
    Rejected = 1,

    /// <summary>接纳或执行期间发生未捕获故障、协议违例或 <c>MustSucceed</c> 拒绝。</summary>
    Faulted = 2,

    /// <summary>由于队列已满未能接纳，或接纳后因步数/同刻预算耗尽尚未完成结算（若已接纳则保留于待处理表）。</summary>
    BudgetExhausted = 3,

    /// <summary>运行时或宿主在结算完成前关闭，已接纳但未结算工作保留于待处理表供诊断。</summary>
    Closed = 4,

    /// <summary>请求在排队阶段被外部取消令牌取消，或同刻执行前被授权事务取消。</summary>
    Cancelled = 5
}

/// <summary>
/// 标识一次外部 <c>Schedule</c> 或内部接纳提交尝试的结果状态。
/// </summary>
public enum AdmissionStatus
{
    /// <summary>工作已成功冻结参数并原子写入待处理安排表。</summary>
    Accepted = 0,

    /// <summary>输入句柄、作用域、权限、动态可用性、到期时间或参数隔离校验未通过，未污染现有提交根。</summary>
    Rejected = 1,

    /// <summary>待处理工作表或宿主外部队列已达上限。</summary>
    BudgetExhausted = 2,

    /// <summary>运行时处于故障停机状态或发生了计数/版本溢出。</summary>
    Faulted = 3,

    /// <summary>运行时已关闭，拒绝接纳新工作。</summary>
    Closed = 4,

    /// <summary>排队请求在尚未进入内核接纳安全点前被取消。</summary>
    Cancelled = 5
}

/// <summary>
/// 标识一次外部 <c>Cancel</c> 请求的最终裁决状态。
/// </summary>
public enum CancelStatus
{
    /// <summary>目标工作已从待处理索引物理移除并原子提交。</summary>
    Cancelled = 0,

    /// <summary>工作身份有效但当前不在待处理索引中（例如已执行、已取消或已回滚）。</summary>
    NotFound = 1,

    /// <summary>当前绑定调用主体无权取消目标工作项。</summary>
    Unauthorized = 2,

    /// <summary>提供的 <see cref="WorkId"/> 或调用主体未初始化或属于其他运行实例。</summary>
    Invalid = 3,

    /// <summary>运行时处于故障停机状态或提交版本号溢出，保留当前工作以便故障诊断。</summary>
    Faulted = 4,

    /// <summary>运行时已关闭，无法提交新的取消变更。</summary>
    Closed = 5
}

/// <summary>
/// 描述单次 <see cref="KernelRuntime.Step"/> 调用的不可变执行回执。
/// </summary>
/// <param name="StopReason">单步停止或完成原因。</param>
/// <param name="Now">步进返回时运行实例当前的逻辑时刻。</param>
/// <param name="Revision">步进返回时运行实例当前的提交版本号。</param>
/// <param name="Commit">若本步实际发布了新提交根，对应的提交记录；否则为 <see langword="null"/>。</param>
/// <param name="Diagnostic">当发生故障或诊断说明时的文本信息。</param>
public sealed record StepReceipt(
    ExecutionStopReason StopReason,
    LogicalInstant Now,
    Revision Revision,
    CommitRecord? Commit,
    string? Diagnostic);

/// <summary>
/// 描述一次 <see cref="KernelRuntime.AdvanceTo"/> 或宿主异步推进区间内全部真实提交的连续回执。
/// </summary>
/// <param name="StopReason">推进循环停止原因。</param>
/// <param name="StartNow">本次推进开始时的逻辑时刻。</param>
/// <param name="EndNow">本次推进结束时的逻辑时刻。</param>
/// <param name="StartRevision">本次推进开始前的起始提交版本号。</param>
/// <param name="EndRevision">本次推进结束后的最终提交版本号。</param>
/// <param name="StepsExecuted">本次推进实际运行的 <c>Step</c> 次数（不含最后的空完成判定）。</param>
/// <param name="Commits">
/// 按版本号严格递增且连续覆盖 <c>(StartRevision, EndRevision]</c> 的全部真实提交记录（满足 <c>StartRevision.Value + Commits.Count == EndRevision.Value</c>）。
/// </param>
/// <param name="Diagnostic">当发生故障或额外诊断时的说明文本。</param>
public sealed record AdvanceReceipt(
    ExecutionStopReason StopReason,
    LogicalInstant StartNow,
    LogicalInstant EndNow,
    Revision StartRevision,
    Revision EndRevision,
    int StepsExecuted,
    IReadOnlyList<CommitRecord> Commits,
    string? Diagnostic);

/// <summary>
/// 描述外部 <c>Schedule</c> 或接纳操作的结果回执。
/// </summary>
/// <param name="Status">接纳尝试裁决状态。</param>
/// <param name="WorkId">接纳成功时分配的永不复用工作身份；未接纳时为 <see langword="null"/>。</param>
/// <param name="Now">返回时运行实例当前的逻辑时刻。</param>
/// <param name="Revision">返回时运行实例当前的提交版本号。</param>
/// <param name="Commit">若本次接纳发布了新根，对应的接纳提交记录。</param>
/// <param name="Diagnostic">拒绝、超限或故障的诊断信息。</param>
public sealed record AdmissionReceipt(
    AdmissionStatus Status,
    WorkId? WorkId,
    LogicalInstant Now,
    Revision Revision,
    CommitRecord? Commit,
    string? Diagnostic);

/// <summary>
/// 描述外部强类型立即执行请求（<c>Execute</c>）从接纳到最终结算的完整回执。
/// </summary>
/// <typeparam name="TResult">事务返回值类型。</typeparam>
/// <param name="Status">最终结算或中途停止状态。</param>
/// <param name="WorkId">若成功写入待处理队列，所分配的唯一工作身份；接纳前失败时为 <see langword="null"/>。</param>
/// <param name="Now">回执产生时运行实例当前的逻辑时刻。</param>
/// <param name="AdmissionRevision">工作写入待处理队列时的接纳提交版本号；未接纳时为当时基线版本。</param>
/// <param name="SettlementRevision">工作最终结算（或终止返回）时运行实例的提交版本号。</param>
/// <param name="HasResult">指示 <paramref name="Result"/> 是否包含有效已提交返回值。</param>
/// <param name="Result">当 <paramref name="HasResult"/> 为 <see langword="true"/> 时，经过深度隔离物化的返回值。</param>
/// <param name="Rejection">若事务被显式业务拒绝，对应的拒绝原因。</param>
/// <param name="Diagnostic">拒绝、预算耗尽、关闭或故障的诊断说明。</param>
public sealed record ExecuteReceipt<TResult>(
    ExecuteStatus Status,
    WorkId? WorkId,
    LogicalInstant Now,
    Revision AdmissionRevision,
    Revision SettlementRevision,
    bool HasResult,
    TResult? Result,
    RejectionReason? Rejection,
    string? Diagnostic);

/// <summary>
/// 描述外部通过公共导出执行结构化命令请求（<c>ExecuteExport</c>）从接纳到最终结算的完整回执。
/// </summary>
/// <param name="Status">最终结算或中途停止状态。</param>
/// <param name="ExportId">解析到的稳定公共导出标识（未找到时为 <see langword="null"/>）。</param>
/// <param name="WorkId">若成功写入待处理队列，所分配的唯一工作身份；接纳前失败时为 <see langword="null"/>。</param>
/// <param name="Now">回执产生时运行实例当前的逻辑时刻。</param>
/// <param name="AdmissionRevision">工作写入待处理队列时的接纳提交版本号。</param>
/// <param name="SettlementRevision">工作最终结算时的提交版本号。</param>
/// <param name="Result">当 <paramref name="Status"/> 为 <see cref="ExecuteStatus.Committed"/> 时的隔离结构化返回值。</param>
/// <param name="Rejection">若事务被显式业务拒绝或动态不可用消费结算，对应的拒绝原因。</param>
/// <param name="Diagnostic">拒绝、超限、关闭或故障诊断说明。</param>
public sealed record StructuredExecuteReceipt(
    ExecuteStatus Status,
    ExportId? ExportId,
    WorkId? WorkId,
    LogicalInstant Now,
    Revision AdmissionRevision,
    Revision SettlementRevision,
    StructuredPayload? Result,
    RejectionReason? Rejection,
    string? Diagnostic);

/// <summary>
/// 描述外部取消待处理工作请求的结果回执。
/// </summary>
/// <param name="Status">取消操作裁决状态。</param>
/// <param name="WorkId">请求取消的目标工作身份。</param>
/// <param name="Now">返回时运行实例当前的逻辑时刻。</param>
/// <param name="Revision">返回时运行实例当前的提交版本号。</param>
/// <param name="Commit">若成功取消并发布新根，对应的取消提交记录。</param>
/// <param name="Diagnostic">无效身份、越权或故障诊断说明。</param>
public sealed record CancelReceipt(
    CancelStatus Status,
    WorkId? WorkId,
    LogicalInstant Now,
    Revision Revision,
    CommitRecord? Commit,
    string? Diagnostic);

/// <summary>
/// 表示从有界提交历史缓冲区读取的一页连续提交记录，并显式报告是否发生覆盖缺口。
/// </summary>
/// <param name="RequestedFromRevision">调用方请求读取的起始版本号（含）。</param>
/// <param name="EarliestRetainedRevision">当前缓冲区仍保留的最早提交版本号（无提交时为 <see cref="Revision.Zero"/>）。</param>
/// <param name="LatestRevision">运行实例迄今已发布的最新提交版本号。</param>
/// <param name="HasGap">指示请求起点之前是否有历史记录已被有界环形缓冲覆盖而无法完整提供。</param>
/// <param name="Commits">从可用起点起按版本号严格升序排列的提交记录。</param>
public sealed record CommitHistoryPage(
    Revision RequestedFromRevision,
    Revision EarliestRetainedRevision,
    Revision LatestRevision,
    bool HasGap,
    IReadOnlyList<CommitRecord> Commits);

/// <summary>
/// 表示已通过静态鉴权、Schema 校验与参数冻结、待由独占驱动租约在安全点接纳的不透明工作请求包。
/// </summary>
/// <remarks>
/// 本类型仅能由 <see cref="KernelDriverLease"/> 的 <c>TryPrepare*</c> 方法构造，外部代码无法篡改其中已冻结载荷、
/// 调用主体或路径标记，用于保障 <c>Avls.Hosting</c> 在零反向依赖与零权限旁路的前提下缓存并接纳外部请求。
/// </remarks>
public sealed class PreparedWorkRequest
{
    private object? _frozenArgs;

    internal PreparedWorkRequest(
        RuntimeScopeToken scope,
        TransactionToken token,
        object? frozenArgs,
        CallerPrincipal caller,
        bool isImmediateExecute,
        LogicalInstant dueAt,
        bool isPublicPath,
        ExportId? exportId,
        RejectionPolicy? rejectionPolicyOverride,
        bool encodeStructuredResult)
    {
        Scope = scope;
        Token = token;
        _frozenArgs = frozenArgs;
        Caller = caller;
        IsImmediateExecute = isImmediateExecute;
        DueAt = dueAt;
        IsPublicPath = isPublicPath;
        ExportId = exportId;
        RejectionPolicyOverride = rejectionPolicyOverride;
        EncodeStructuredResult = encodeStructuredResult;
    }

    internal RuntimeScopeToken Scope { get; }

    internal TransactionToken Token { get; }

    internal object? FrozenArgs => _frozenArgs;

    internal CallerPrincipal Caller { get; }

    internal bool IsImmediateExecute { get; }

    internal LogicalInstant DueAt { get; }

    internal bool IsPublicPath { get; }

    internal ExportId? ExportId { get; }

    internal RejectionPolicy? RejectionPolicyOverride { get; }

    internal bool EncodeStructuredResult { get; }

    /// <summary>
    /// 立即释放已冻结参数引用（在队列取消、关闭或接纳完成后调用，保障 F20 物理内存回收）。
    /// </summary>
    public void ClearPayload()
    {
        _frozenArgs = null;
    }
}

/// <summary>
/// 面向独占驱动租约 <see cref="KernelDriverLease"/> 公开的受限单步执行结果包，
/// 仅传递工作结算关联与隔离返回值，不暴露内部提交根、会话或注册表。
/// </summary>
/// <param name="Receipt">标准单步执行回执。</param>
/// <param name="SettledWorkId">若本步结算了一项到期工作，其对应的 <see cref="WorkId"/>。</param>
/// <param name="WorkOutcome">若本步结算了一项工作，其最终事务结果。</param>
/// <param name="IsolatedResult">强类型隔离返回值（若存在）。</param>
/// <param name="HasIsolatedResult">指示是否存在有效强类型返回值。</param>
/// <param name="StructuredResult">若工作由公共结构化导出触发且成功提交，对应的隔离结构化返回值。</param>
/// <param name="Rejection">若发生业务拒绝，对应的拒绝原因。</param>
public sealed record DriverStepResult(
    StepReceipt Receipt,
    WorkId? SettledWorkId,
    TransactionOutcome? WorkOutcome,
    object? IsolatedResult,
    bool HasIsolatedResult,
    StructuredPayload? StructuredResult,
    RejectionReason? Rejection);

/// <summary>
/// 内部单步执行结果载体，用于在内核内部组装外部强类型或结构化回执。
/// </summary>
internal sealed record StepExecutionDetail(
    StepReceipt Receipt,
    WorkId? SettledWorkId,
    TransactionOutcome? WorkOutcome,
    object? IsolatedResult,
    bool HasIsolatedResult,
    StructuredPayload? StructuredResult,
    RejectionReason? Rejection)
{
    internal DriverStepResult ToDriverResult() =>
        new(
            Receipt,
            SettledWorkId,
            WorkOutcome,
            IsolatedResult,
            HasIsolatedResult,
            StructuredResult,
            Rejection);
}
