// ============================================================================
// 模块分层：Layer 1 - Runtime Coordination（Avls.Kernel.Runtime）
// 文件职责：定义运行实例状态枚举、推进选项、外部接纳/推进/取消/恢复回执、
//           有界提交历史分页（R10）及非权威诊断遥测快照（支撑 R05/R09 实测验证）。
//           所有回执与快照均不可变，不持有可变内部集合或活跃事务上下文。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Primitives;
using Avls.Kernel.Scheduling;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Runtime;

/// <summary>
/// 表示 <see cref="KernelRuntime"/> 实例当前的运行生命周期状态（对应指导 §8.3）。
/// </summary>
public enum RuntimeStatus
{
    /// <summary>正常运行状态：接受外部命令接纳与逻辑时间推进。</summary>
    Running = 0,

    /// <summary>阻塞待恢复状态：存在至少一条因故障或不可自动结算拒绝而保留的阻塞工作项，暂停越过其时间边界。</summary>
    Blocked = 1,

    /// <summary>不可推进故障状态：发生无法通过递增版本提交的根级极值故障（如 <see cref="Revision"/> 达 <see cref="long.MaxValue"/> 溢出）；最后已提交根保持完整可读。</summary>
    Faulted = 2,

    /// <summary>已关闭状态：拒绝所有新的命令接纳、推进与恢复操作；最后已提交快照仍保持只读可用。</summary>
    Closed = 3,
}

/// <summary>
/// 指定 <see cref="KernelRuntime.AdvanceTo"/> 在安全提交边界检测到并发等待接纳的外部输入时的处理策略（对应 R09）。
/// </summary>
public enum AdvanceIngressPolicy
{
    /// <summary>
    /// 默认公平让渡策略：在每个安全提交边界（单步工作或单个时间边界提交之后）若发现有外部请求等待接纳，
    /// 立即按 FIFO 排空一批等待请求并向 <c>AdvanceTo</c> 调用方返回 <see cref="AdvanceStatus.Yielded"/>，
    /// 确保外部输入永不因连续推进而饥饿，且调用方能够显式感知新到达的输入。
    /// </summary>
    YieldOnWaitingIngress = 0,

    /// <summary>
    /// 接纳并继续策略：在每个安全提交边界按 FIFO 排空一批等待的外部请求并立即唤醒对应提交者，
    /// 随后在同一 <c>AdvanceTo</c> 调用内继续推进（新接纳的到期工作将在下一微步立即被观察到）。
    /// </summary>
    AdmitAndContinue = 1,
}

/// <summary>
/// 控制单次 <see cref="KernelRuntime.AdvanceTo"/> 调用的接纳让渡策略与可选预算覆盖。
/// </summary>
public sealed record AdvanceOptions
{
    /// <summary>默认推进选项（采用 <see cref="AdvanceIngressPolicy.YieldOnWaitingIngress"/> 且无预算覆盖）。</summary>
    public static readonly AdvanceOptions Default = new();

    /// <summary>
    /// 获取安全提交边界遇到等待接纳的外部请求时的策略，默认 <see cref="AdvanceIngressPolicy.YieldOnWaitingIngress"/>。
    /// </summary>
    public AdvanceIngressPolicy IngressPolicy { get; init; } = AdvanceIngressPolicy.YieldOnWaitingIngress;

    /// <summary>
    /// 可选覆盖本次调用的最大正时长边界数（若指定必须 &gt; 0；为 <see langword="null"/> 时使用 <see cref="RuntimeOptions.MaxBoundariesPerAdvance"/>）。
    /// </summary>
    public int? MaxBoundariesOverride { get; init; }

    /// <summary>
    /// 可选覆盖本次调用的最大工作项执行数（若指定必须 &gt; 0；为 <see langword="null"/> 时使用 <see cref="RuntimeOptions.MaxWorkItemsPerAdvance"/>）。
    /// </summary>
    public int? MaxWorkItemsOverride { get; init; }

    /// <summary>
    /// 可选为当前逻辑时刻显式追加的同刻工作预算额度（必须 &gt;= 0，默认 0）。
    /// </summary>
    /// <remarks>
    /// 依据指导 §6.3，同一逻辑时刻的累计工作计数跨 <c>AdvanceTo</c> 批次持久保存，防止无条件循环绕过同刻环路保护；
    /// 仅当人工/上层显式传入正值追加额度或逻辑时间严格前进后，才允许继续处理该时刻剩余工作。
    /// </remarks>
    public int AdditionalSameInstantWorkBudget { get; init; }

    /// <summary>
    /// 可选为当前逻辑时刻显式追加的最大微步骤编号额度（必须 &gt;= 0，默认 0）。
    /// </summary>
    public long AdditionalSameInstantMicrostepBudget { get; init; }

    /// <summary>校验推进选项合法性。</summary>
    internal void Validate()
    {
        if (MaxBoundariesOverride.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxBoundariesOverride.Value, nameof(MaxBoundariesOverride));
        }

        if (MaxWorkItemsOverride.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxWorkItemsOverride.Value, nameof(MaxWorkItemsOverride));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(AdditionalSameInstantWorkBudget, nameof(AdditionalSameInstantWorkBudget));
        ArgumentOutOfRangeException.ThrowIfNegative(AdditionalSameInstantMicrostepBudget, nameof(AdditionalSameInstantMicrostepBudget));
    }
}

/// <summary>
/// 表示外部命令提交（接纳阶段）的结果状态；明确区分“到达缓冲”与“已写入权威待处理根”。
/// </summary>
public enum AdmissionStatus
{
    /// <summary>已正式写入权威 <c>CommitRoot.PendingWork</c> 并发布接纳提交记录（尚未执行业务处理器）。</summary>
    Admitted = 0,

    /// <summary>在单逻辑写者正式接纳之前调用方已取消 <see cref="CancellationToken"/>，未写入任何权威状态。</summary>
    Cancelled = 1,

    /// <summary>外部未接纳等待缓冲区已满（背压拒绝），未丢弃任何已有工作。</summary>
    Backpressure = 2,

    /// <summary>权威待处理工作索引（活跃 + 阻塞）已达 <see cref="RuntimeOptions.MaxPendingWork"/> 上限，拒绝接纳且保留既有工作。</summary>
    PendingCapacityExceeded = 3,

    /// <summary>显式指定的逻辑生效时刻早于正式接纳时的当前逻辑时刻 <c>Now</c>（不回滚历史）。</summary>
    PastInstantRejected = 4,

    /// <summary>运行实例已关闭或正在关闭，拒绝新输入。</summary>
    Closed = 5,

    /// <summary>正式接纳时发生根级故障（例如版本号、发行序号或安排序号溢出）；原提交根保持不变。</summary>
    Faulted = 6,
}

/// <summary>
/// 表示一次外部命令提交的不可变接纳回执。
/// </summary>
/// <remarks>
/// 返回 <see cref="AdmissionStatus.Admitted"/> 仅表示该命令已原子纳入权威待处理工作索引，
/// 不代表其业务处理器已完成执行；业务执行结果将在后续 <see cref="KernelRuntime.AdvanceTo"/> 的 <see cref="CommitRecord"/> 中体现。
/// </remarks>
public sealed record AdmissionReceipt
{
    /// <summary>构造外部命令接纳回执。</summary>
    /// <param name="status">接纳状态。</param>
    /// <param name="workId">接纳成功时分配的永不复用工作身份；未接纳时为 <see langword="null"/>。</param>
    /// <param name="effectiveAt">接纳成功时确定的逻辑生效时刻。</param>
    /// <param name="orderSequence">接纳成功时分配的稳定逻辑安排序号。</param>
    /// <param name="revision">接纳提交发布后的权威版本号。</param>
    /// <param name="commit">接纳成功时对应的统一 <see cref="CommitRecord"/>。</param>
    /// <param name="diagnostic">失败或拒绝时的可读诊断信息。</param>
    public AdmissionReceipt(
        AdmissionStatus status,
        WorkId? workId,
        LogicalInstant? effectiveAt,
        long? orderSequence,
        Revision? revision,
        CommitRecord? commit,
        string? diagnostic)
    {
        Status = status;
        WorkId = workId;
        EffectiveAt = effectiveAt;
        OrderSequence = orderSequence;
        Revision = revision;
        Commit = commit;
        Diagnostic = diagnostic;
    }

    /// <summary>获取接纳结果状态。</summary>
    public AdmissionStatus Status { get; }

    /// <summary>获取一个值，指示该命令是否已正式进入权威待处理工作根。</summary>
    public bool IsAdmitted => Status == AdmissionStatus.Admitted;

    /// <summary>获取正式接纳后分配的永不复用 <see cref="WorkId"/>。</summary>
    public WorkId? WorkId { get; }

    /// <summary>获取正式接纳时确定的逻辑生效时刻（未显式指定时为接纳瞬间的 <c>Now</c>）。</summary>
    public LogicalInstant? EffectiveAt { get; }

    /// <summary>获取正式接纳时分配的稳定逻辑安排序号。</summary>
    public long? OrderSequence { get; }

    /// <summary>获取接纳根发布后的权威版本号。</summary>
    public Revision? Revision { get; }

    /// <summary>获取接纳产生的统一提交记录（<see cref="CommitKind.Admission"/>）。</summary>
    public CommitRecord? Commit { get; }

    /// <summary>获取拒绝、背压或故障时的可读诊断说明。</summary>
    public string? Diagnostic { get; }
}

/// <summary>
/// 表示单次 <see cref="KernelRuntime.AdvanceTo"/> 驱动调用的终止原因。
/// </summary>
public enum AdvanceStatus
{
    /// <summary>已到达目标逻辑时刻，且该时刻之前及该时刻全部已接纳到期工作已处理或明确终态结算。</summary>
    Completed = 0,

    /// <summary>在安全提交边界检测到等待接纳的外部请求并完成排空让渡，尚未抵达目标或仍有到期工作待继续驱动（R09）。</summary>
    Yielded = 1,

    /// <summary>触及单次推进边界数、单次工作数、同刻累计工作数、同刻微步骤上限或单事务预算；未处理工作已完整保留。</summary>
    BudgetExhausted = 2,

    /// <summary>存在阻塞待恢复的工作项（已有或本批新产生），停止越过其时间边界。</summary>
    Blocked = 3,

    /// <summary>时间推进边界事务被演化器、边界协调器或全局最终约束正常拒绝；<c>Now</c> 与根状态保持推进前版本。</summary>
    Rejected = 4,

    /// <summary>发生预测提供者无效建议、演化/协调异常或极值溢出；原提交根保持不变。</summary>
    Faulted = 5,

    /// <summary>请求目标非法（如 <c>target &lt; Now</c> 或整段正跨度超出 <see cref="TimeSpan"/> 可表示范围）。</summary>
    InvalidTarget = 6,

    /// <summary>运行实例已关闭或在安全提交边界检测到关闭请求而提前停止。</summary>
    Closed = 7,
}

/// <summary>
/// 表示单次 <see cref="KernelRuntime.AdvanceTo"/> 驱动调用的完整不可变回执，包含本批全部真实提交记录（对应 R10）。
/// </summary>
public sealed record AdvanceReceipt
{
    /// <summary>构造推进回执。</summary>
    /// <param name="status">本次推进的终止状态。</param>
    /// <param name="startInstant">开始推进前的逻辑时刻。</param>
    /// <param name="endInstant">本次推进结束时的实际逻辑时刻。</param>
    /// <param name="targetInstant">调用方请求的目标逻辑时刻。</param>
    /// <param name="startRevision">开始推进前的权威版本号。</param>
    /// <param name="endRevision">本次推进结束时的权威版本号。</param>
    /// <param name="boundariesExecuted">本次推进实际提交的正时长边界次数。</param>
    /// <param name="workItemsExecuted">本次推进实际尝试结算的工作项次数。</param>
    /// <param name="admittedDuringAdvanceCount">本次推进期间在安全边界顺带排空接纳的外部命令数量。</param>
    /// <param name="hasPendingDueWork">结束时在 <paramref name="endInstant"/> 是否仍有未处理的到期活跃工作。</param>
    /// <param name="waitingIngressCount">结束时外部缓冲区中仍待接纳的请求数。</param>
    /// <param name="commits">本次推进自身产生的全部真实 <see cref="CommitRecord"/>（按版本升序）。</param>
    /// <param name="rejection">若因边界拒绝停止，记录结构化拒绝原因。</param>
    /// <param name="failure">若因工作阻塞或故障停止，记录失败诊断。</param>
    /// <param name="diagnostic">可读诊断说明。</param>
    public AdvanceReceipt(
        AdvanceStatus status,
        LogicalInstant startInstant,
        LogicalInstant endInstant,
        LogicalInstant targetInstant,
        Revision startRevision,
        Revision endRevision,
        int boundariesExecuted,
        int workItemsExecuted,
        int admittedDuringAdvanceCount,
        bool hasPendingDueWork,
        int waitingIngressCount,
        ImmutableArray<CommitRecord> commits,
        RejectionReason? rejection,
        WorkFailureInfo? failure,
        string? diagnostic)
    {
        Status = status;
        StartInstant = startInstant;
        EndInstant = endInstant;
        TargetInstant = targetInstant;
        StartRevision = startRevision;
        EndRevision = endRevision;
        BoundariesExecuted = boundariesExecuted;
        WorkItemsExecuted = workItemsExecuted;
        AdmittedDuringAdvanceCount = admittedDuringAdvanceCount;
        HasPendingDueWork = hasPendingDueWork;
        WaitingIngressCount = waitingIngressCount;
        Commits = commits;
        Rejection = rejection;
        Failure = failure;
        Diagnostic = diagnostic;
    }

    /// <summary>获取本次推进的终止状态。</summary>
    public AdvanceStatus Status { get; }

    /// <summary>获取推进开始时的逻辑时刻。</summary>
    public LogicalInstant StartInstant { get; }

    /// <summary>获取推进结束时的实际逻辑时刻。</summary>
    public LogicalInstant EndInstant { get; }

    /// <summary>获取调用方请求的目标逻辑时刻。</summary>
    public LogicalInstant TargetInstant { get; }

    /// <summary>获取推进开始时的权威版本号。</summary>
    public Revision StartRevision { get; }

    /// <summary>获取推进结束时的权威版本号。</summary>
    public Revision EndRevision { get; }

    /// <summary>获取本次推进成功提交的正时长区间边界次数。</summary>
    public int BoundariesExecuted { get; }

    /// <summary>获取本次推进处理的工作项次数（含成功消费、终态拒绝结算与转入阻塞）。</summary>
    public int WorkItemsExecuted { get; }

    /// <summary>获取本次推进期间在安全提交边界为避免饥饿而接纳的外部命令数量（R09）。</summary>
    public int AdmittedDuringAdvanceCount { get; }

    /// <summary>获取结束时当前时刻是否仍存在未消费的到期活跃工作。</summary>
    public bool HasPendingDueWork { get; }

    /// <summary>获取结束时外部未接纳缓冲区中仍排队的请求数量。</summary>
    public int WaitingIngressCount { get; }

    /// <summary>获取本次推进期间由驱动本身发布的全部 <see cref="CommitRecord"/>（不仅限于最后一条）。</summary>
    public ImmutableArray<CommitRecord> Commits { get; }

    /// <summary>当因边界拒绝停止时记录的结构化拒绝原因。</summary>
    public RejectionReason? Rejection { get; }

    /// <summary>当因工作阻塞或故障停止时记录的失败诊断。</summary>
    public WorkFailureInfo? Failure { get; }

    /// <summary>获取可读诊断说明。</summary>
    public string? Diagnostic { get; }
}

/// <summary>
/// 表示外部调用 <see cref="KernelRuntime.CancelExternalWork"/> 的结果状态。
/// </summary>
public enum ExternalCancelStatus
{
    /// <summary>目标外部待处理工作已原子移除并发布取消提交记录。</summary>
    Cancelled = 0,

    /// <summary>目标工作不存在、来自已撤销候选、已消费、已取消或位于阻塞集合（不递增版本，不撤销已提交历史）。</summary>
    NotFoundOrAlreadySettled = 1,

    /// <summary>目标工作存在但并非由外部接纳发行（例如由内部参与者或 R06 规则派生），拒绝外部取消。</summary>
    Unauthorized = 2,

    /// <summary>运行实例已关闭。</summary>
    Closed = 3,

    /// <summary>发生版本号溢出或无效/跨实例句柄故障。</summary>
    Faulted = 4,
}

/// <summary>
/// 表示外部取消待处理工作请求的不可变回执。
/// </summary>
public sealed record ExternalCancelReceipt
{
    /// <summary>构造外部取消回执。</summary>
    /// <param name="status">取消状态。</param>
    /// <param name="workId">请求取消的工作身份。</param>
    /// <param name="commit">取消成功时发布的提交记录（<see cref="CommitKind.WorkCancellation"/>）。</param>
    /// <param name="diagnostic">可读诊断说明。</param>
    public ExternalCancelReceipt(
        ExternalCancelStatus status,
        WorkId workId,
        CommitRecord? commit,
        string? diagnostic)
    {
        Status = status;
        WorkId = workId;
        Commit = commit;
        Diagnostic = diagnostic;
    }

    /// <summary>获取取消结果状态。</summary>
    public ExternalCancelStatus Status { get; }

    /// <summary>获取请求取消的目标工作身份。</summary>
    public WorkId WorkId { get; }

    /// <summary>获取取消成功时发布的统一提交记录；未发生根变更时为 <see langword="null"/>。</summary>
    public CommitRecord? Commit { get; }

    /// <summary>获取可读诊断说明。</summary>
    public string? Diagnostic { get; }
}

/// <summary>
/// 表示显式恢复操作（重试阻塞工作、终态处置阻塞工作、阻塞期人工执行授权修复命令）的结果状态。
/// </summary>
public enum RecoveryStatus
{
    /// <summary>操作成功提交并原子结算目标工作。</summary>
    Succeeded = 0,

    /// <summary>重试或人工执行时业务正常拒绝且允许终态结算，已丢弃业务草稿并移除该工作。</summary>
    RejectedAndSettled = 1,

    /// <summary>重试再次拒绝、冲突或故障，目标工作仍安全保留在阻塞集合并已更新失败诊断。</summary>
    StillBlocked = 2,

    /// <summary>未在目标集合中找到对应工作项（如已成功重试结算、已处置或来自失败候选）。</summary>
    NotFound = 3,

    /// <summary>操作未获授权（例如命令未声明允许阻塞期人工执行）。</summary>
    Unauthorized = 4,

    /// <summary>运行实例已关闭。</summary>
    Closed = 5,

    /// <summary>发生句柄无效/跨实例或版本号溢出等根级故障。</summary>
    Faulted = 6,
}

/// <summary>
/// 表示显式故障恢复操作的不可变回执。
/// </summary>
public sealed record RecoveryReceipt
{
    /// <summary>构造恢复回执。</summary>
    /// <param name="status">恢复结果状态。</param>
    /// <param name="workId">目标工作身份。</param>
    /// <param name="commit">若产生了根发布，记录对应的统一提交记录。</param>
    /// <param name="rejection">若发生正常拒绝，记录结构化原因。</param>
    /// <param name="failure">若仍阻塞或故障，记录失败诊断。</param>
    /// <param name="diagnostic">可读诊断说明。</param>
    public RecoveryReceipt(
        RecoveryStatus status,
        WorkId workId,
        CommitRecord? commit,
        RejectionReason? rejection,
        WorkFailureInfo? failure,
        string? diagnostic)
    {
        Status = status;
        WorkId = workId;
        Commit = commit;
        Rejection = rejection;
        Failure = failure;
        Diagnostic = diagnostic;
    }

    /// <summary>获取恢复结果状态。</summary>
    public RecoveryStatus Status { get; }

    /// <summary>获取目标工作身份。</summary>
    public WorkId WorkId { get; }

    /// <summary>获取本次恢复产生的统一提交记录（未发生根变更时为 <see langword="null"/>）。</summary>
    public CommitRecord? Commit { get; }

    /// <summary>获取正常拒绝的结构化原因（若有）。</summary>
    public RejectionReason? Rejection { get; }

    /// <summary>获取失败或仍阻塞时的诊断信息（若有）。</summary>
    public WorkFailureInfo? Failure { get; }

    /// <summary>获取可读诊断说明。</summary>
    public string? Diagnostic { get; }
}

/// <summary>
/// 表示从有界提交历史环形缓冲区按版本导出的结果页（对应 R10）。
/// </summary>
/// <remarks>
/// 若 <see cref="HasGap"/> 为 <see langword="true"/>，表示请求起始版本至 <see cref="EarliestAvailableRevision"/> 之间
/// 存在已被覆盖的旧提交记录；可靠业务消费者不得依赖有界诊断环缓冲作为唯一持久化来源。
/// </remarks>
public sealed record CommitHistoryPage
{
    /// <summary>构造提交历史分页结果。</summary>
    /// <param name="requestedFromRevision">调用方请求的起始版本号（含）。</param>
    /// <param name="currentRevision">读取瞬间运行时已记录的最新版本号。</param>
    /// <param name="earliestAvailableRevision">当前缓冲区内最早可用记录的版本号；缓冲为空时为 <see langword="null"/>。</param>
    /// <param name="hasGap">是否检测到请求范围内存在已被覆盖淘汰的历史缺口。</param>
    /// <param name="records">当前缓冲区内满足条件的连续提交记录（按版本号升序）。</param>
    public CommitHistoryPage(
        Revision requestedFromRevision,
        Revision currentRevision,
        Revision? earliestAvailableRevision,
        bool hasGap,
        ImmutableArray<CommitRecord> records)
    {
        RequestedFromRevision = requestedFromRevision;
        CurrentRevision = currentRevision;
        EarliestAvailableRevision = earliestAvailableRevision;
        HasGap = hasGap;
        Records = records;
    }

    /// <summary>获取调用方请求的起始版本号（含）。</summary>
    public Revision RequestedFromRevision { get; }

    /// <summary>获取读取瞬间最新已发布的权威版本号。</summary>
    public Revision CurrentRevision { get; }

    /// <summary>获取缓冲区当前保留的最早提交版本号；缓冲为空时为 <see langword="null"/>。</summary>
    public Revision? EarliestAvailableRevision { get; }

    /// <summary>获取一个值，指示请求范围内是否存在因有界容量覆盖导致的历史缺口。</summary>
    public bool HasGap { get; }

    /// <summary>获取按版本号严格升序排列的可用提交记录列表。</summary>
    public ImmutableArray<CommitRecord> Records { get; }
}

/// <summary>
/// 表示运行实例的非权威只读诊断遥测快照（不参与任何可重放领域决策）。
/// </summary>
/// <remarks>
/// 包含实际边界协调器路由派发次数与跳过次数（<see cref="TotalCoordinatorDispatches"/> /
/// <see cref="TotalCoordinatorSkipped"/>），用于直接验证 R05/G06 选择性边界调度是否真正跳过未匹配回调。
/// </remarks>
public sealed record RuntimeDiagnosticsSnapshot
{
    /// <summary>构造诊断遥测快照。</summary>
    /// <param name="status">当前运行状态。</param>
    /// <param name="now">当前已提交逻辑时刻。</param>
    /// <param name="revision">当前已提交权威版本号。</param>
    /// <param name="activePendingCount">活跃待处理工作数。</param>
    /// <param name="blockedWorkCount">阻塞待恢复工作数。</param>
    /// <param name="bufferedIngressCount">外部尚未正式接纳的缓冲请求数。</param>
    /// <param name="lastWorkIssuanceSerial">最近一次发行的防 ABA 工作序号（含已撤销候选）。</param>
    /// <param name="lastOrderSequence">最近一次已提交的稳定逻辑安排序号。</param>
    /// <param name="sameInstantWorkCount">当前逻辑时刻已累计执行的工作项数。</param>
    /// <param name="peakActivePendingCount">运行期间观测到的活跃待处理工作峰值。</param>
    /// <param name="totalBoundariesExecuted">累计成功提交的正时长边界数。</param>
    /// <param name="totalCoordinatorDispatches">累计实际派发执行的边界协调器回调次数。</param>
    /// <param name="totalCoordinatorSkipped">累计因 <see cref="BoundaryTrigger"/> 未匹配而直接跳过的边界协调器次数。</param>
    /// <param name="sourceTriggerCounts">各预测源/采样网格实际命中的累计次数。</param>
    /// <param name="lastFaultDiagnostic">最近一次故障诊断文本（无故障时为 <see langword="null"/>）。</param>
    public RuntimeDiagnosticsSnapshot(
        RuntimeStatus status,
        LogicalInstant now,
        Revision revision,
        int activePendingCount,
        int blockedWorkCount,
        int bufferedIngressCount,
        long lastWorkIssuanceSerial,
        long lastOrderSequence,
        long sameInstantWorkCount,
        int peakActivePendingCount,
        long totalBoundariesExecuted,
        long totalCoordinatorDispatches,
        long totalCoordinatorSkipped,
        ImmutableDictionary<BoundarySourceId, long> sourceTriggerCounts,
        string? lastFaultDiagnostic)
    {
        Status = status;
        Now = now;
        Revision = revision;
        ActivePendingCount = activePendingCount;
        BlockedWorkCount = blockedWorkCount;
        BufferedIngressCount = bufferedIngressCount;
        LastWorkIssuanceSerial = lastWorkIssuanceSerial;
        LastOrderSequence = lastOrderSequence;
        SameInstantWorkCount = sameInstantWorkCount;
        PeakActivePendingCount = peakActivePendingCount;
        TotalBoundariesExecuted = totalBoundariesExecuted;
        TotalCoordinatorDispatches = totalCoordinatorDispatches;
        TotalCoordinatorSkipped = totalCoordinatorSkipped;
        SourceTriggerCounts = sourceTriggerCounts;
        LastFaultDiagnostic = lastFaultDiagnostic;
    }

    /// <summary>获取当前运行生命周期状态。</summary>
    public RuntimeStatus Status { get; }

    /// <summary>获取当前已提交逻辑时刻。</summary>
    public LogicalInstant Now { get; }

    /// <summary>获取当前已提交权威版本号。</summary>
    public Revision Revision { get; }

    /// <summary>获取当前活跃待处理工作数量。</summary>
    public int ActivePendingCount { get; }

    /// <summary>获取当前阻塞待恢复工作数量。</summary>
    public int BlockedWorkCount { get; }

    /// <summary>获取当前外部未接纳等待缓冲区中的请求数量。</summary>
    public int BufferedIngressCount { get; }

    /// <summary>获取最近已发行的永不复用工作序号（可能大于已提交工作数，因失败候选序号不回收）。</summary>
    public long LastWorkIssuanceSerial { get; }

    /// <summary>获取最近已提交的逻辑安排序号。</summary>
    public long LastOrderSequence { get; }

    /// <summary>获取当前逻辑时刻已累计执行的工作项数量。</summary>
    public long SameInstantWorkCount { get; }

    /// <summary>获取实例启动以来观测到的活跃待处理工作队列峰值。</summary>
    public int PeakActivePendingCount { get; }

    /// <summary>获取累计成功提交的正时长边界数。</summary>
    public long TotalBoundariesExecuted { get; }

    /// <summary>获取累计实际调用的边界协调器回调次数。</summary>
    public long TotalCoordinatorDispatches { get; }

    /// <summary>获取累计因触发器未匹配而被跳过的边界协调器次数。</summary>
    public long TotalCoordinatorSkipped { get; }

    /// <summary>获取各预测源与采样网格命中边界的累计次数映射。</summary>
    public ImmutableDictionary<BoundarySourceId, long> SourceTriggerCounts { get; }

    /// <summary>获取最近一次故障诊断文本；无故障时为 <see langword="null"/>。</summary>
    public string? LastFaultDiagnostic { get; }
}
