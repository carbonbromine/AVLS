// ============================================================================
// 模块分层：K0 - Foundation.Transactions（Avls.Kernel.Foundation.Transactions）
// 文件职责：定义事务执行结果枚举 TransactionOutcome、提交来源 CommitSource、工作签发者
//           元数据 WorkIssuer、拒绝原因 RejectionReason、提交记录 CommitRecord 及拒绝异常。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Foundation.Transactions;

/// <summary>
/// 标识待处理工作实例是由何种入口签发并排入安排表的。
/// </summary>
public enum WorkIssuerKind
{
    /// <summary>由运行时外部入口（直接调用或有界宿主）接纳。</summary>
    External = 0,

    /// <summary>由某领域所有者在活跃事务内部通过 <c>Schedule</c> 派生。</summary>
    Owner = 1,

    /// <summary>由边界预测器产生并在时间边界直接触发（一般不滞留安排表，仅用于溯源审计）。</summary>
    Prediction = 2
}

/// <summary>
/// 记录待处理工作实例的签发来源类型、真实调用主体、原始根来源，动态可用性由目标句柄统一复核。
/// </summary>
/// <param name="Kind">工作签发入口类型。</param>
/// <param name="Principal">实际签发该工作的绑定调用主体（领域所有者、外部主体或受信管理主体）。</param>
/// <param name="Origin">触发本次工作链的原始根主体，仅用于溯源审计，不构成隐式权限继承。</param>
public readonly record struct WorkIssuer(
    WorkIssuerKind Kind,
    CallerPrincipal Principal,
    CallerPrincipal Origin = default)
{
    /// <summary>
    /// 获取当 <see cref="Principal"/> 为领域所有者时的 <see cref="OwnerId"/>；否则返回 <c>default(OwnerId)</c>。
    /// </summary>
    public OwnerId Owner => Principal.Kind == CallerPrincipalKind.Owner ? Principal.Owner : default;
}

/// <summary>
/// 表示单次事务执行或边界提交尝试的最终裁决结果。
/// </summary>
public enum TransactionOutcome
{
    /// <summary>业务变更或时间边界成功通过全部约束并原子发布新提交根。</summary>
    Committed = 0,

    /// <summary>发生无投毒故障的显式业务拒绝，且按 <see cref="RejectionPolicy.Consumable"/> 结算消费了对应工作。</summary>
    Rejected = 1,

    /// <summary>发生未捕获异常、协议/隔离违例、约束失败或必要工作拒绝，保留原提交根并停止推进。</summary>
    Faulted = 2
}

/// <summary>
/// 标识一笔实际进入提交历史或返回回执的提交根是由哪一类运行操作产生的。
/// </summary>
public enum CommitSource
{
    /// <summary>装配期冻结后生成的第 0 号初始提交根。</summary>
    Initial = 0,

    /// <summary>外部 <c>Execute</c> 或 <c>Schedule</c> 将新工作写入待处理安排表的接纳提交。</summary>
    Admission = 1,

    /// <summary>执行通过 <c>Execute</c> 接纳的同刻即时工作产生的业务提交。</summary>
    Execute = 2,

    /// <summary>执行通过 <c>Schedule</c> 安排的到期工作产生的业务提交。</summary>
    ScheduledWork = 3,

    /// <summary>正时间推进边界（区间演化 + 预测事务 + 可选协调 + 新时刻）的统一提交。</summary>
    TimeBoundary = 4,

    /// <summary>外部授权取消尚未执行的待处理工作产生的提交。</summary>
    Cancel = 5,

    /// <summary>可消费工作被显式拒绝后，丢弃业务草稿并仅消费该工作项产生的结算提交。</summary>
    RejectionSettlement = 6
}

/// <summary>
/// 描述事务通过 <see cref="TransactionContext.Reject"/> 表达的可预期业务不可行原因。
/// </summary>
/// <param name="Code">机器可读的业务拒绝代码（非空）。</param>
/// <param name="Message">面向诊断的可读拒绝说明文本。</param>
/// <param name="RejectedBy">发起本次显式拒绝的执行帧所有者（若适用）。</param>
public sealed record RejectionReason(string Code, string Message, OwnerId? RejectedBy = null);

/// <summary>
/// 记录一次实际原子根提交的不可变审计摘要。
/// </summary>
/// <param name="Revision">本次提交产生的新根单调版本号。</param>
/// <param name="Instant">本次提交完成后的逻辑时刻 <c>Now</c>。</param>
/// <param name="Source">触发本次根提交的运行入口类别。</param>
/// <param name="WorkId">关联的待处理工作身份（若适用）。</param>
/// <param name="Transaction">关联的事务窄标识（若适用）。</param>
/// <param name="Outcome">本次提交的最终结果裁决。</param>
/// <param name="Rejection">若发生业务拒绝，对应的拒绝原因。</param>
/// <param name="Diagnostic">可选诊断说明文本。</param>
public sealed record CommitRecord(
    Revision Revision,
    LogicalInstant Instant,
    CommitSource Source,
    WorkId? WorkId,
    TransactionHandle? Transaction,
    TransactionOutcome Outcome,
    RejectionReason? Rejection,
    string? Diagnostic)
{
    /// <summary>由本次根执行实际撤销的已接纳工作，按取消顺序排列。</summary>
    /// <remarks>
    /// 只有成功提交的根操作才发布此列表，数量不超过根开始时的待处理数。同一草稿中新排后撤的工作尚未对外生效。
    /// 独立取消仍使用原有的 <see cref="CommitSource.Cancel"/> 和 <see cref="WorkId"/>。历史过期后无法据此推断终态。
    /// </remarks>
    public IReadOnlyList<WorkId> CancelledWork { get; internal init; } = Array.Empty<WorkId>();
}

/// <summary>
/// 当事务处理函数调用 <see cref="TransactionContext.Reject"/> 时抛出，用于立即中断当前执行流。
/// </summary>
/// <remarks>
/// 注意：即使调用方通过 <c>try/catch</c> 捕获了本异常，底层的事务会话拒绝标志仍然不可逆地保持激活，
/// 因此顶层事务绝不会在吞掉内层拒绝后提交半截修改。
/// </remarks>
public sealed class TransactionRejectedException : Exception
{
    /// <summary>
    /// 使用指定的业务拒绝原因构造 <see cref="TransactionRejectedException"/>。
    /// </summary>
    /// <param name="reason">结构化的业务拒绝原因。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="reason"/> 为 <see langword="null"/> 时抛出。</exception>
    public TransactionRejectedException(RejectionReason reason)
        : base($"Transaction rejected [{reason?.Code}]: {reason?.Message}")
    {
        ArgumentNullException.ThrowIfNull(reason);
        Reason = reason;
    }

    /// <summary>
    /// 获取导致事务中断的业务拒绝原因。
    /// </summary>
    public RejectionReason Reason { get; }
}
