// ============================================================================
// 模块分层：Layer 1 - Transactions（Avls.Kernel.Transactions）
// 文件职责：定义防 ABA 的工作身份 WorkId、独立的稳定逻辑排序键 WorkOrderKey、
//           跨模块窄操作令牌 OperationToken 及工作发行者凭据 WorkIssuer。
//           严格贯彻 R01：发行身份（永不复用）与逻辑排序序号（草稿内可回滚）彻底分离。
// ============================================================================

using System.Globalization;
using System.Runtime.CompilerServices;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;

namespace Avls.Kernel.Transactions;

/// <summary>
/// 表示工作项在所属运行实例内永不复用的防 ABA 身份句柄。
/// </summary>
/// <remarks>
/// <para>
/// 依据 R01 契约，<see cref="WorkId"/> 仅用于定位具体工作项，<strong>不授予</strong>取消或修改权限，
/// 也<strong>不参与</strong>同刻执行顺序的比较（同刻排序完全由 <see cref="WorkOrderKey"/> 决定）。
/// </para>
/// <para>
/// <see cref="IssuanceSerial"/> 由单逻辑写者按 <c>checked</c> 方式单调递增分配；
/// 即使候选被拒绝、外层候选整体回滚或顶层事务发生故障，已发行的 <see cref="IssuanceSerial"/> 也永不回收重发，
/// 从而杜绝失败候选逃逸句柄误取消后续新工作的 ABA 漏洞。允许发行序列存在未提交空洞，
/// 但空洞不得影响语义排序或领域结果。
/// </para>
/// </remarks>
[KernelProvenImmutable]
public readonly record struct WorkId : IComparable<WorkId>
{
    /// <summary>
    /// 所属运行实例的不可伪造引用令牌；<see langword="null"/> 表示未初始化默认值。
    /// </summary>
    internal readonly RuntimeScopeToken? Scope;

    /// <summary>
    /// 由单逻辑写者签发新的永不复用工作身份。
    /// </summary>
    /// <param name="scope">所属运行实例作用域令牌。</param>
    /// <param name="issuanceSerial">严格为正的单调发行序号。</param>
    internal WorkId(RuntimeScopeToken scope, long issuanceSerial)
    {
        Scope = scope;
        IssuanceSerial = issuanceSerial;
    }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化默认值返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.Id ?? default;

    /// <summary>
    /// 获取运行实例内严格单调递增且永不复用的发行序号（有效值 &gt;= 1）。
    /// </summary>
    /// <remarks>
    /// 该序号属于防 ABA 元数据，不是已提交 <see cref="Revision"/>，也不是 <see cref="WorkOrderKey.OrderSequence"/>。
    /// </remarks>
    public long IssuanceSerial { get; }

    /// <summary>
    /// 获取一个值，指示当前工作身份是否由有效运行实例签发。
    /// </summary>
    public bool IsValid => Scope is not null && IssuanceSerial > 0;

    /// <summary>
    /// 判断当前工作身份是否属于指定运行实例作用域。
    /// </summary>
    internal bool BelongsTo(RuntimeScopeToken scope) => IsValid && ReferenceEquals(Scope, scope);

    /// <summary>
    /// 按运行实例作用域引用与永不复用发行序号判断等价性。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="WorkId"/>。</param>
    /// <returns>同为未初始化或来自同一运行实例且发行序号一致时返回 <see langword="true"/>。</returns>
    public bool Equals(WorkId other) => ReferenceEquals(Scope, other.Scope) && IssuanceSerial == other.IssuanceSerial;

    /// <summary>
    /// 返回与 <see cref="Equals(WorkId)"/> 一致的哈希码。
    /// </summary>
    /// <returns>当前工作身份的哈希码。</returns>
    public override int GetHashCode() =>
        Scope is null ? 0 : HashCode.Combine(RuntimeHelpers.GetHashCode(Scope), IssuanceSerial);

    /// <summary>
    /// 提供仅用于诊断展示与确定性集合键的比较顺序；<strong>不得</strong>用于决定工作执行顺序。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="WorkId"/>。</param>
    /// <returns>小于 0 表示在前，0 表示相同位置，大于 0 表示在后。</returns>
    public int CompareTo(WorkId other)
    {
        if (!IsValid && !other.IsValid)
        {
            return 0;
        }

        if (!IsValid)
        {
            return -1;
        }

        if (!other.IsValid)
        {
            return 1;
        }

        var runtimeCmp = RuntimeId.CompareTo(other.RuntimeId);
        return runtimeCmp != 0 ? runtimeCmp : IssuanceSerial.CompareTo(other.IssuanceSerial);
    }

    /// <summary>
    /// 返回诊断字符串表示，不作为持久化或可恢复权限格式。
    /// </summary>
    /// <returns>格式化后的工作身份文本。</returns>
    public override string ToString() =>
        IsValid
            ? string.Create(CultureInfo.InvariantCulture, $"work#{IssuanceSerial}")
            : "<uninitialized-work-id>";
}

/// <summary>
/// 表示待处理工作项的确定性逻辑执行排序键 <c>(EffectiveAt, Microstep, OrderSequence)</c>。
/// </summary>
/// <remarks>
/// 排序完全独立于 <see cref="WorkId.IssuanceSerial"/>：
/// 先按逻辑生效时刻 <see cref="EffectiveAt"/> 升序，其次按同刻微步骤 <see cref="Microstep"/> 升序，
/// 最后按草稿内可回滚的稳定安排序号 <see cref="OrderSequence"/> 升序。
/// 被拒绝的候选会回滚 <see cref="OrderSequence"/>，因此失败试探不会污染语义排序序列。
/// </remarks>
[KernelProvenImmutable]
public readonly record struct WorkOrderKey : IComparable<WorkOrderKey>
{
    /// <summary>
    /// 构造工作项逻辑排序键。
    /// </summary>
    /// <param name="effectiveAt">工作项的逻辑生效时刻。</param>
    /// <param name="microstep">同一逻辑时刻内的非负微步骤编号（初始/未来批次为 0，派生即时工作严格递增）。</param>
    /// <param name="orderSequence">严格为正的稳定接纳/安排序号。</param>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="microstep"/> 为负或 <paramref name="orderSequence"/> 小于等于 0 时抛出。</exception>
    public WorkOrderKey(LogicalInstant effectiveAt, long microstep, long orderSequence)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(microstep);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(orderSequence);
        EffectiveAt = effectiveAt;
        Microstep = microstep;
        OrderSequence = orderSequence;
    }

    /// <summary>
    /// 获取工作项的逻辑生效时刻。
    /// </summary>
    public LogicalInstant EffectiveAt { get; }

    /// <summary>
    /// 获取同刻微步骤编号（0 表示该时刻首批到期工作；同刻派生工作进入 <c>current + 1</c>，不得抢占当前批次）。
    /// </summary>
    public long Microstep { get; }

    /// <summary>
    /// 获取草稿内可回滚的稳定接纳/安排序号，用于打破同刻同微步骤的平局。
    /// </summary>
    public long OrderSequence { get; }

    /// <summary>
    /// 按 <c>(EffectiveAt, Microstep, OrderSequence)</c> 字典序比较两个排序键。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="WorkOrderKey"/>。</param>
    /// <returns>小于 0 表示先执行，0 表示相同位置，大于 0 表示后执行。</returns>
    public int CompareTo(WorkOrderKey other)
    {
        var instantCmp = EffectiveAt.CompareTo(other.EffectiveAt);
        if (instantCmp != 0)
        {
            return instantCmp;
        }

        var microCmp = Microstep.CompareTo(other.Microstep);
        return microCmp != 0 ? microCmp : OrderSequence.CompareTo(other.OrderSequence);
    }

    /// <summary>
    /// 返回诊断字符串表示。
    /// </summary>
    /// <returns>形如 <c>(t=..., m=..., seq=...)</c> 的文化无关字符串。</returns>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"(t={EffectiveAt}, m={Microstep}, seq={OrderSequence})");
}

/// <summary>
/// 表示已注册命令或参与者操作的非泛型窄身份令牌。
/// </summary>
/// <remarks>
/// 用于在 <c>Transactions</c>、<c>Messaging</c> 与 <c>Scheduling</c> 之间安全传递操作标识，
/// 避免 <c>Transactions</c> 反向依赖具体消息路由器或调度器实现。
/// </remarks>
[KernelProvenImmutable]
public readonly record struct OperationToken : IComparable<OperationToken>
{
    /// <summary>
    /// 所属运行实例的不可伪造引用令牌；<see langword="null"/> 表示未初始化默认值。
    /// </summary>
    internal readonly RuntimeScopeToken? Scope;

    /// <summary>
    /// 在所属路由器冻结表中的稠密注册索引（有效时 &gt;= 0）。
    /// </summary>
    internal readonly int RegistrationIndex;

    /// <summary>
    /// 由装配器在冻结前构造操作令牌。
    /// </summary>
    internal OperationToken(
        RuntimeScopeToken scope,
        int registrationIndex,
        NamespaceId ns,
        SymbolName name,
        ParticipantId targetParticipant)
    {
        Scope = scope;
        RegistrationIndex = registrationIndex;
        Namespace = ns;
        Name = name;
        TargetParticipant = targetParticipant;
    }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化默认值返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.Id ?? default;

    /// <summary>
    /// 获取操作所属命名空间名称。
    /// </summary>
    public NamespaceId Namespace { get; }

    /// <summary>
    /// 获取操作的符号名。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取负责执行该操作的目标参与者句柄。
    /// </summary>
    public ParticipantId TargetParticipant { get; }

    /// <summary>
    /// 获取一个值，指示当前操作令牌是否有效。
    /// </summary>
    public bool IsValid => Scope is not null && RegistrationIndex >= 0 && TargetParticipant.IsValid;

    /// <summary>
    /// 判断当前令牌是否属于指定运行实例作用域。
    /// </summary>
    internal bool BelongsTo(RuntimeScopeToken scope) => IsValid && ReferenceEquals(Scope, scope);

    /// <summary>
    /// 按运行实例作用域引用与注册索引判断等价性。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="OperationToken"/>。</param>
    /// <returns>同为未初始化或来自同一运行实例且注册索引一致时返回 <see langword="true"/>。</returns>
    public bool Equals(OperationToken other) =>
        ReferenceEquals(Scope, other.Scope) && RegistrationIndex == other.RegistrationIndex && IsValid == other.IsValid;

    /// <summary>
    /// 返回与 <see cref="Equals(OperationToken)"/> 一致的哈希码。
    /// </summary>
    /// <returns>当前操作令牌的哈希码。</returns>
    public override int GetHashCode() =>
        Scope is null ? 0 : HashCode.Combine(RuntimeHelpers.GetHashCode(Scope), RegistrationIndex);

    /// <summary>
    /// 按运行实例标识与注册索引提供稳定全序比较。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="OperationToken"/>。</param>
    /// <returns>小于 0 表示在前，0 表示相同，大于 0 表示在后。</returns>
    public int CompareTo(OperationToken other)
    {
        if (!IsValid && !other.IsValid)
        {
            return 0;
        }

        if (!IsValid)
        {
            return -1;
        }

        if (!other.IsValid)
        {
            return 1;
        }

        var runtimeCmp = RuntimeId.CompareTo(other.RuntimeId);
        return runtimeCmp != 0 ? runtimeCmp : RegistrationIndex.CompareTo(other.RegistrationIndex);
    }

    /// <summary>
    /// 返回可读的诊断表示文本。
    /// </summary>
    /// <returns>包含命名空间、符号名与目标参与者的诊断字符串。</returns>
    public override string ToString() =>
        IsValid
            ? string.Create(CultureInfo.InvariantCulture, $"op:{Namespace}/{Name}@{TargetParticipant.Token}")
            : "<uninitialized-op>";
}

/// <summary>
/// 表示待处理工作项的发行来源类别，用于严格校验取消权限与因果审计。
/// </summary>
public enum WorkIssuerKind
{
    /// <summary>
    /// 由外部调用方通过运行时接纳入口提交的命令（仅允许经外部取消入口取消）。
    /// </summary>
    External = 0,

    /// <summary>
    /// 由特定参与者在事务内通过 <c>Defer</c> 暂存的后续命令（仅允许原发行参与者取消）。
    /// </summary>
    Participant = 1,

    /// <summary>
    /// 由静态装配的状态变化路由规则（R06）在最终提交阶段自动派生的必要后续工作（不可由普通参与者任意取消）。
    /// </summary>
    StateChangeRule = 2,
}

/// <summary>
/// 记录工作项的发行主体信息，用于执行最小权限的取消授权校验与因果追踪。
/// </summary>
[KernelProvenImmutable]
public readonly record struct WorkIssuer
{
    /// <summary>
    /// 构造工作发行主体描述。
    /// </summary>
    /// <param name="kind">发行来源类别。</param>
    /// <param name="participant">当 <paramref name="kind"/> 为 <see cref="WorkIssuerKind.Participant"/> 时为发行参与者句柄；否则为 <see langword="default"/>。</param>
    /// <param name="ruleIndex">当 <paramref name="kind"/> 为 <see cref="WorkIssuerKind.StateChangeRule"/> 时为规则索引；否则为 <c>-1</c>。</param>
    internal WorkIssuer(WorkIssuerKind kind, ParticipantId participant, int ruleIndex)
    {
        Kind = kind;
        Participant = participant;
        RuleIndex = ruleIndex;
    }

    /// <summary>
    /// 获取发行来源类别。
    /// </summary>
    public WorkIssuerKind Kind { get; }

    /// <summary>
    /// 获取发行参与者句柄（仅 <see cref="Kind"/> 为 <see cref="WorkIssuerKind.Participant"/> 时有效）。
    /// </summary>
    public ParticipantId Participant { get; }

    /// <summary>
    /// 获取触发派生的状态变化规则索引（非规则派生时为 <c>-1</c>）。
    /// </summary>
    public int RuleIndex { get; }

    /// <summary>
    /// 表示外部接纳命令的发行主体常量。
    /// </summary>
    public static WorkIssuer External => new(WorkIssuerKind.External, default, -1);

    /// <summary>
    /// 创建参与者发行主体。
    /// </summary>
    internal static WorkIssuer FromParticipant(ParticipantId participant) =>
        new(WorkIssuerKind.Participant, participant, -1);

    /// <summary>
    /// 创建状态变化路由规则发行主体。
    /// </summary>
    internal static WorkIssuer FromStateChangeRule(int ruleIndex) =>
        new(WorkIssuerKind.StateChangeRule, default, ruleIndex);
}
