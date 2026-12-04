// ============================================================================
// 模块分层：Layer 1 - Transactions（Avls.Kernel.Transactions）
// 文件职责：定义事务结果类别、正常拒绝诊断 RejectionReason、校验结果、候选校验模式（R03）、
//           强类型参与者返回契约（R04）、命令处置策略及预算耗尽异常。
//           严格区分“正常业务拒绝”与“异常/授权/结构故障”。
// ============================================================================

using Avls.Kernel.State;

namespace Avls.Kernel.Transactions;

/// <summary>
/// 表示单次事务或工作处理的顶层语义结果类别（对应不变量 I13）。
/// </summary>
public enum TransactionOutcome
{
    /// <summary>
    /// 所有合法变更已原子发布，已执行工作与其后续动作共同结算。
    /// </summary>
    Committed = 0,

    /// <summary>
    /// 正常领域规则或约束不满足；业务草稿已完整撤销，按契约返回诊断原因。
    /// </summary>
    Rejected = 1,

    /// <summary>
    /// 局部状态版本前提不匹配；未应用过时变更，允许上层重新评估并提交。
    /// </summary>
    Conflict = 2,

    /// <summary>
    /// 请求在正式接纳或执行前已取消；不撤销任何已经提交的历史结果。
    /// </summary>
    Cancelled = 3,

    /// <summary>
    /// 发生未处理异常、授权违规、上下文逃逸、结构错误或数值溢出；草稿已撤销并保留诊断。
    /// </summary>
    Faulted = 4,

    /// <summary>
    /// 达到调用深度、候选深度/次数、待处理容量或同刻工作预算上限；保留未处理工作且不假装完成。
    /// </summary>
    BudgetExhausted = 5,
}

/// <summary>
/// 表示可诊断正常拒绝的结构化分类（不得使用吞异常替代正常拒绝）。
/// </summary>
public enum RejectionCategory
{
    /// <summary>
    /// 参与者或命令处理器判定业务/领域前置规则不满足。
    /// </summary>
    RuleViolation = 0,

    /// <summary>
    /// 局部候选校验器或全局最终约束函数拒绝当前草稿状态。
    /// </summary>
    ConstraintViolation = 1,

    /// <summary>
    /// 局部状态版本前提（<see cref="StatePrecondition"/>）与当前已提交基线不匹配。
    /// </summary>
    PreconditionConflict = 2,

    /// <summary>
    /// 达到待处理工作或派生记录容量限制。
    /// </summary>
    CapacityExceeded = 3,

    /// <summary>
    /// 当前状态下不允许执行所请求的合法操作。
    /// </summary>
    InvalidOperation = 4,
}

/// <summary>
/// 描述一次正常拒绝的可诊断结构化原因，属于深度不可变值对象。
/// </summary>
[KernelProvenImmutable]
public readonly record struct RejectionReason
{
    /// <summary>
    /// 构造结构化拒绝原因。
    /// </summary>
    /// <param name="category">拒绝分类。</param>
    /// <param name="code">稳定的机器可读拒绝码，不得为 <see langword="null"/> 或空白。</param>
    /// <param name="message">面向诊断的可读说明，不得为 <see langword="null"/>。</param>
    /// <exception cref="ArgumentException">当 <paramref name="code"/> 为空或仅含空白时抛出。</exception>
    /// <exception cref="ArgumentNullException">当 <paramref name="message"/> 为 <see langword="null"/> 时抛出。</exception>
    public RejectionReason(RejectionCategory category, string code, string message)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new ArgumentException("RejectionReason code cannot be null or whitespace.", nameof(code));
        }

        ArgumentNullException.ThrowIfNull(message);
        Category = category;
        Code = code;
        Message = message;
    }

    /// <summary>
    /// 获取拒绝分类。
    /// </summary>
    public RejectionCategory Category { get; }

    /// <summary>
    /// 获取机器可读的稳定拒绝码。
    /// </summary>
    public string Code { get; }

    /// <summary>
    /// 获取人类可读的拒绝说明。
    /// </summary>
    public string Message { get; }

    /// <summary>
    /// 返回包含分类、拒绝码与说明的诊断字符串。
    /// </summary>
    /// <returns>格式化后的拒绝原因文本。</returns>
    public override string ToString() => $"[{Category}:{Code}] {Message}";
}

/// <summary>
/// 表示局部候选校验器或全局最终约束的纯校验结果。
/// </summary>
[KernelProvenImmutable]
public readonly record struct ValidationResult
{
    private ValidationResult(bool isValid, RejectionReason? reason)
    {
        IsValid = isValid;
        Reason = reason;
    }

    /// <summary>
    /// 获取一个值，指示校验是否通过。
    /// </summary>
    public bool IsValid { get; }

    /// <summary>
    /// 获取校验失败时的拒绝原因；通过时为 <see langword="null"/>。
    /// </summary>
    public RejectionReason? Reason { get; }

    /// <summary>
    /// 表示校验通过的静态结果值。
    /// </summary>
    public static ValidationResult Valid => new(true, null);

    /// <summary>
    /// 构造约束拒绝结果。
    /// </summary>
    /// <param name="code">稳定的拒绝码。</param>
    /// <param name="message">可读诊断说明。</param>
    /// <returns>分类为 <see cref="RejectionCategory.ConstraintViolation"/> 的拒绝结果。</returns>
    public static ValidationResult Reject(string code, string message) =>
        new(false, new RejectionReason(RejectionCategory.ConstraintViolation, code, message));

    /// <summary>
    /// 使用已构造的 <see cref="RejectionReason"/> 构造拒绝结果。
    /// </summary>
    /// <param name="reason">结构化拒绝原因。</param>
    /// <returns>携带指定原因的拒绝结果。</returns>
    public static ValidationResult Reject(RejectionReason reason) => new(false, reason);
}

/// <summary>
/// 指定显式试探候选在合并到直接父草稿前所执行的校验范围（对应 R03）。
/// </summary>
/// <remarks>
/// 无论候选采用何种模式，所有已注册的全局最终约束都会在唯一顶层提交发布前无条件执行；
/// <see cref="Local"/> 接受仅表示局部计划可合并进父草稿，<strong>绝不</strong>等价于全局可提交状态。
/// </remarks>
public enum CandidateValidationMode
{
    /// <summary>
    /// 局部候选校验：仅运行调用方显式传入的纯局部校验器（若有），允许父草稿在多参与者协作中途暂时不满足全局最终约束。
    /// </summary>
    Local = 0,

    /// <summary>
    /// 完整候选校验：除可选局部校验器外，还要求所有已注册全局最终约束在当前候选草稿上全部通过后才允许合并。
    /// </summary>
    Full = 1,
}

/// <summary>
/// 表示无业务载荷返回值的空单元值类型，用于统一无返回值参与者操作与查询契约。
/// </summary>
[KernelProvenImmutable]
public readonly record struct Unit
{
    /// <summary>
    /// 获取唯一的 <see cref="Unit"/> 默认值。
    /// </summary>
    public static Unit Value => default;
}

/// <summary>
/// 表示无载荷返回值的同步参与者、演化处理器或边界协调器暂存执行结果。
/// </summary>
/// <remarks>
/// 返回 <see cref="IsAccepted"/> 为 <see langword="true"/> 仅表示当前事务/候选草稿阶段成功，
/// 并不意味着变更已向外部原子提交；最终生效须等待顶层统一提交发布。
/// </remarks>
[KernelProvenImmutable]
public readonly record struct ParticipantResult
{
    private ParticipantResult(bool isAccepted, RejectionReason? rejection)
    {
        IsAccepted = isAccepted;
        Rejection = rejection;
    }

    /// <summary>
    /// 获取一个值，指示当前草稿阶段是否接受本次执行。
    /// </summary>
    public bool IsAccepted { get; }

    /// <summary>
    /// 获取一个值，指示当前执行是否因正常规则被拒绝。
    /// </summary>
    public bool IsRejected => !IsAccepted;

    /// <summary>
    /// 获取拒绝时的结构化原因；接受时为 <see langword="null"/>。
    /// </summary>
    public RejectionReason? Rejection { get; }

    /// <summary>
    /// 返回表示暂存接受的结果。
    /// </summary>
    /// <returns>接受状态结果。</returns>
    public static ParticipantResult Accept() => new(true, null);

    /// <summary>
    /// 返回携带结构化原因的正常拒绝结果。
    /// </summary>
    /// <param name="reason">结构化拒绝原因。</param>
    /// <returns>拒绝状态结果。</returns>
    public static ParticipantResult Reject(RejectionReason reason) => new(false, reason);

    /// <summary>
    /// 以 <see cref="RejectionCategory.RuleViolation"/> 构造正常拒绝结果。
    /// </summary>
    /// <param name="code">稳定的拒绝码。</param>
    /// <param name="message">可读诊断说明。</param>
    /// <returns>拒绝状态结果。</returns>
    public static ParticipantResult Reject(string code, string message) =>
        new(false, new RejectionReason(RejectionCategory.RuleViolation, code, message));
}

/// <summary>
/// 表示携带强类型隔离暂存返回值的同步参与者执行结果（对应 R04）。
/// </summary>
/// <typeparam name="TResult">暂存结果类型；须经 Direct 证明或 <see cref="IValueCodec{T}"/> 隔离。</typeparam>
/// <remarks>
/// 参与者可通过本类型直接向调用方返回局部计算、计划建议、工作身份或诊断信息，
/// 无需借助临时权威状态槽位、额外查询或全局变量传值。
/// 返回成功仅代表当前草稿阶段接受，真正对外生效仍以顶层提交发布为准。
/// </remarks>
public readonly record struct ParticipantResult<TResult>
{
    private readonly TResult _value;

    private ParticipantResult(bool isAccepted, TResult value, RejectionReason? rejection)
    {
        IsAccepted = isAccepted;
        _value = value;
        Rejection = rejection;
    }

    /// <summary>
    /// 获取一个值，指示当前草稿阶段是否接受本次参与者调用。
    /// </summary>
    public bool IsAccepted { get; }

    /// <summary>
    /// 获取一个值，指示本次参与者调用是否因正常规则被拒绝。
    /// </summary>
    public bool IsRejected => !IsAccepted;

    /// <summary>
    /// 获取已接受调用的隔离暂存返回值。
    /// </summary>
    /// <exception cref="InvalidOperationException">当 <see cref="IsAccepted"/> 为 <see langword="false"/> 时访问抛出。</exception>
    public TResult Value => IsAccepted
        ? _value
        : throw new InvalidOperationException($"Cannot access Value on a rejected ParticipantResult ({Rejection}).");

    /// <summary>
    /// 获取拒绝时的结构化原因；接受时为 <see langword="null"/>。
    /// </summary>
    public RejectionReason? Rejection { get; }

    /// <summary>
    /// 构造携带暂存返回值的接受结果。
    /// </summary>
    /// <param name="value">返回给调用方的暂存值（跨帧传递前将按操作隔离策略冻结/物化）。</param>
    /// <returns>接受状态结果。</returns>
    public static ParticipantResult<TResult> Accept(TResult value) => new(true, value, null);

    /// <summary>
    /// 构造携带结构化原因的正常拒绝结果。
    /// </summary>
    /// <param name="reason">结构化拒绝原因。</param>
    /// <returns>拒绝状态结果。</returns>
    public static ParticipantResult<TResult> Reject(RejectionReason reason) => new(false, default!, reason);

    /// <summary>
    /// 以 <see cref="RejectionCategory.RuleViolation"/> 构造正常拒绝结果。
    /// </summary>
    /// <param name="code">稳定的拒绝码。</param>
    /// <param name="message">可读诊断说明。</param>
    /// <returns>拒绝状态结果。</returns>
    public static ParticipantResult<TResult> Reject(string code, string message) =>
        new(false, default!, new RejectionReason(RejectionCategory.RuleViolation, code, message));
}

/// <summary>
/// 表示无返回载荷的显式试探候选（<c>TryCandidate</c>）执行结果。
/// </summary>
[KernelProvenImmutable]
public readonly record struct CandidateResult
{
    private CandidateResult(bool isAccepted, RejectionReason? rejection)
    {
        IsAccepted = isAccepted;
        Rejection = rejection;
    }

    /// <summary>
    /// 获取一个值，指示候选是否通过所选模式校验并已合并到直接父草稿。
    /// </summary>
    public bool IsAccepted { get; }

    /// <summary>
    /// 获取一个值，指示候选是否被拒绝并已完整回滚丢弃。
    /// </summary>
    public bool IsRejected => !IsAccepted;

    /// <summary>
    /// 获取候选被拒绝时的结构化原因；已合并时为 <see langword="null"/>。
    /// </summary>
    public RejectionReason? Rejection { get; }

    /// <summary>
    /// 创建已合并到父草稿的候选结果。
    /// </summary>
    internal static CandidateResult Accepted() => new(true, null);

    /// <summary>
    /// 创建已丢弃回滚的候选拒绝结果。
    /// </summary>
    internal static CandidateResult Rejected(RejectionReason reason) => new(false, reason);
}

/// <summary>
/// 表示携带强类型隔离暂存返回值的显式试探候选执行结果。
/// </summary>
/// <typeparam name="TResult">暂存结果类型。</typeparam>
public readonly record struct CandidateResult<TResult>
{
    private readonly TResult _value;

    private CandidateResult(bool isAccepted, TResult value, RejectionReason? rejection)
    {
        IsAccepted = isAccepted;
        _value = value;
        Rejection = rejection;
    }

    /// <summary>
    /// 获取一个值，指示候选是否通过所选模式校验并已合并到直接父草稿。
    /// </summary>
    public bool IsAccepted { get; }

    /// <summary>
    /// 获取一个值，指示候选是否被拒绝并已完整回滚丢弃。
    /// </summary>
    public bool IsRejected => !IsAccepted;

    /// <summary>
    /// 获取已合并候选的隔离暂存返回值。
    /// </summary>
    /// <exception cref="InvalidOperationException">当候选被拒绝时访问抛出。</exception>
    public TResult Value => IsAccepted
        ? _value
        : throw new InvalidOperationException($"Cannot access Value on a rejected CandidateResult ({Rejection}).");

    /// <summary>
    /// 获取候选被拒绝时的结构化原因；已合并时为 <see langword="null"/>。
    /// </summary>
    public RejectionReason? Rejection { get; }

    /// <summary>
    /// 创建已合并到父草稿的候选结果。
    /// </summary>
    internal static CandidateResult<TResult> Accepted(TResult value) => new(true, value, null);

    /// <summary>
    /// 创建已丢弃回滚的候选拒绝结果。
    /// </summary>
    internal static CandidateResult<TResult> Rejected(RejectionReason reason) => new(false, default!, reason);
}

/// <summary>
/// 指定待处理命令发生正常业务拒绝时，协调器对该必要工作项的最终处置方式（见指导 §5.4）。
/// </summary>
public enum CommandRejectionDisposition
{
    /// <summary>
    /// 默认保守策略：撤销业务草稿，并将该工作项原子转入阻塞集合等待显式重试或授权处置，停止越过其时间边界。
    /// </summary>
    BlockForRecovery = 0,

    /// <summary>
    /// 显式允许的终态拒绝：撤销失败业务草稿（不提交任何局部修改），并由协调器执行独立原子结算记录拒绝原因后消费该工作项。
    /// </summary>
    SettleAndConsume = 1,
}

/// <summary>
/// 表示顶层命令处理器的执行结果与拒绝处置指示。
/// </summary>
[KernelProvenImmutable]
public readonly record struct CommandResult
{
    private CommandResult(bool isAccepted, RejectionReason? rejection, CommandRejectionDisposition? dispositionOverride)
    {
        IsAccepted = isAccepted;
        Rejection = rejection;
        DispositionOverride = dispositionOverride;
    }

    /// <summary>
    /// 获取一个值，指示命令处理器是否接受本次事务草稿。
    /// </summary>
    public bool IsAccepted { get; }

    /// <summary>
    /// 获取一个值，指示命令是否正常拒绝。
    /// </summary>
    public bool IsRejected => !IsAccepted;

    /// <summary>
    /// 获取正常拒绝的结构化原因；接受时为 <see langword="null"/>。
    /// </summary>
    public RejectionReason? Rejection { get; }

    /// <summary>
    /// 获取处理器显式指定的拒绝处置覆盖策略；为 <see langword="null"/> 时沿用命令注册时的默认策略。
    /// </summary>
    public CommandRejectionDisposition? DispositionOverride { get; }

    /// <summary>
    /// 返回接受本次命令执行的结果（仍须通过全局最终约束方可原子提交）。
    /// </summary>
    /// <returns>接受状态结果。</returns>
    public static CommandResult Accept() => new(true, null, null);

    /// <summary>
    /// 返回正常拒绝结果，并沿用命令注册时的默认拒绝处置策略。
    /// </summary>
    /// <param name="reason">结构化拒绝原因。</param>
    /// <returns>拒绝状态结果。</returns>
    public static CommandResult Reject(RejectionReason reason) => new(false, reason, null);

    /// <summary>
    /// 返回正常拒绝结果，并要求保留该工作项为阻塞状态等待显式恢复。
    /// </summary>
    /// <param name="reason">结构化拒绝原因。</param>
    /// <returns>阻塞处置的拒绝结果。</returns>
    public static CommandResult RejectAndBlock(RejectionReason reason) =>
        new(false, reason, CommandRejectionDisposition.BlockForRecovery);

    /// <summary>
    /// 返回正常拒绝结果，并声明允许协调器在丢弃业务草稿后独立原子结算并消费该工作项。
    /// </summary>
    /// <param name="reason">结构化拒绝原因。</param>
    /// <returns>终态结算的拒绝结果。</returns>
    public static CommandResult RejectAndSettle(RejectionReason reason) =>
        new(false, reason, CommandRejectionDisposition.SettleAndConsume);

    /// <summary>
    /// 以 <see cref="RejectionCategory.RuleViolation"/> 构造终态结算拒绝结果。
    /// </summary>
    /// <param name="code">稳定的拒绝码。</param>
    /// <param name="message">可读诊断说明。</param>
    /// <returns>终态结算的拒绝结果。</returns>
    public static CommandResult RejectAndSettle(string code, string message) =>
        RejectAndSettle(new RejectionReason(RejectionCategory.RuleViolation, code, message));
}

/// <summary>
/// 表示单次事务内触及调用深度、候选深度、候选尝试次数、派生工作数、事实记录数或待处理容量上限的内部/公开预算异常。
/// </summary>
/// <remarks>
/// 该异常会立即毒化当前顶层事务会话，防止调用方捕获后偷偷提交部分变更；
/// 顶层协调器据此将结果准确归类为 <see cref="TransactionOutcome.BudgetExhausted"/> 并完整保留原待处理工作。
/// </remarks>
public sealed class TransactionBudgetExceededException : InvalidOperationException
{
    /// <summary>
    /// 使用触发上限的预算类别、配置阈值与诊断消息初始化 <see cref="TransactionBudgetExceededException"/> 实例。
    /// </summary>
    /// <param name="budgetKind">触发上限的预算名称标识。</param>
    /// <param name="limit">配置的上限值。</param>
    /// <param name="message">可读诊断信息。</param>
    public TransactionBudgetExceededException(string budgetKind, long limit, string message)
        : base(message)
    {
        BudgetKind = budgetKind;
        Limit = limit;
    }

    /// <summary>
    /// 获取触发上限的预算类别名称。
    /// </summary>
    public string BudgetKind { get; }

    /// <summary>
    /// 获取对应的配置上限值。
    /// </summary>
    public long Limit { get; }
}
