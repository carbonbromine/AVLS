// ============================================================================
// 模块分层：K0 - Foundation.Primitives（Avls.Kernel.Foundation.Primitives）
// 文件职责：定义非泛型事务窄标识 TransactionToken、事务调用权限枚举 TransactionPermissions
//           与显式业务拒绝策略 RejectionPolicy，使 K0 提交根无需依赖 K1 Dispatch。
// ============================================================================

using System.Runtime.CompilerServices;

namespace Avls.Kernel.Foundation.Primitives;

/// <summary>
/// 指定已注册事务定义允许被哪些执行入口触发的位标志权限。
/// </summary>
[Flags]
public enum TransactionPermissions
{
    /// <summary>不允许通过任何入口触发。</summary>
    None = 0,

    /// <summary>允许外部通过 <c>Execute</c> 在当前安全点立即执行。</summary>
    ExternalExecutable = 1 << 0,

    /// <summary>允许在另一事务内部通过 <c>Invoke</c> 同步联合调用。</summary>
    InternalInvokable = 1 << 1,

    /// <summary>允许通过 <c>Schedule</c> 安排到指定逻辑时刻独立执行。</summary>
    Schedulable = 1 << 2,

    /// <summary>允许由预测函数作为边界候选返回并在时间边界触发。</summary>
    Predictable = 1 << 3,

    /// <summary>允许全部四类触发入口。</summary>
    All = ExternalExecutable | InternalInvokable | Schedulable | Predictable
}

/// <summary>
/// 声明工作项顶层执行发生显式业务拒绝时的提交与消费策略（依 D08 不由异常类型猜测）。
/// </summary>
public enum RejectionPolicy
{
    /// <summary>
    /// 必要工作语义：业务拒绝将保留原提交根与当前待处理工作，并将运行时置为 <c>Faulted</c> 停止推进。
    /// </summary>
    MustSucceed = 0,

    /// <summary>
    /// 可消费拒绝语义：在无投毒故障的前提下，丢弃业务草稿并发布一笔消费结算根以移除该工作项。
    /// </summary>
    Consumable = 1
}

/// <summary>
/// 表示绑定到特定运行实例的非泛型窄事务句柄标识，供 K0 待处理工作索引引用。
/// </summary>
/// <remarks>
/// <see cref="TransactionToken"/> 不包含委托实现，仅记录不可伪造作用域、注册槽位索引、
/// 所有者、名称、调用权限、默认拒绝策略以及入参/返回值静态类型，从而保证 K0 零反向依赖 K1。
/// </remarks>
[KernelProvenImmutable]
public readonly record struct TransactionToken : IComparable<TransactionToken>
{
    internal TransactionToken(
        RuntimeScopeToken scope,
        int registrationIndex,
        OwnerId owner,
        NamespaceId @namespace,
        SymbolName name,
        TransactionPermissions permissions,
        RejectionPolicy defaultRejectionPolicy,
        Type argsType,
        Type resultType)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegative(registrationIndex);
        ArgumentNullException.ThrowIfNull(argsType);
        ArgumentNullException.ThrowIfNull(resultType);

        if (!owner.IsValid || !ReferenceEquals(owner.Scope, scope))
        {
            throw new ArgumentException("Transaction owner must be valid and belong to the same runtime scope.", nameof(owner));
        }

        if (!@namespace.IsValid)
        {
            throw new ArgumentException("Transaction namespace must be valid.", nameof(@namespace));
        }

        if (!name.IsValid)
        {
            throw new ArgumentException("Transaction name must be valid.", nameof(name));
        }

        Scope = scope;
        RegistrationIndex = registrationIndex;
        Owner = owner;
        Namespace = @namespace;
        Name = name;
        Permissions = permissions;
        DefaultRejectionPolicy = defaultRejectionPolicy;
        ArgsType = argsType;
        ResultType = resultType;
    }

    /// <summary>
    /// 获取所属运行实例的私有作用域令牌。
    /// </summary>
    internal RuntimeScopeToken? Scope { get; }

    /// <summary>
    /// 获取事务定义在装配期注册表中的稳定序号索引（有效值大于或等于 0）。
    /// </summary>
    internal int RegistrationIndex { get; }

    /// <summary>
    /// 获取拥有该事务处理函数的领域权威身份。
    /// </summary>
    public OwnerId Owner { get; }

    /// <summary>
    /// 获取事务所属命名空间。
    /// </summary>
    public NamespaceId Namespace { get; }

    /// <summary>
    /// 获取事务名称。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取该事务允许的调用入口权限标志。
    /// </summary>
    public TransactionPermissions Permissions { get; }

    /// <summary>
    /// 获取该事务的默认显式业务拒绝策略。
    /// </summary>
    public RejectionPolicy DefaultRejectionPolicy { get; }

    /// <summary>
    /// 获取事务入参静态类型（未初始化时为 <see langword="null"/>）。
    /// </summary>
    public Type? ArgsType { get; }

    /// <summary>
    /// 获取事务返回值静态类型（未初始化时为 <see langword="null"/>）。
    /// </summary>
    public Type? ResultType { get; }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化时返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.RuntimeId ?? default;

    /// <summary>
    /// 获取一个值，指示当前事务标识是否由有效运行实例装配产生且各字段完整。
    /// </summary>
    public bool IsValid =>
        Scope is not null &&
        RegistrationIndex >= 0 &&
        Owner.IsValid &&
        ReferenceEquals(Owner.Scope, Scope) &&
        Namespace.IsValid &&
        Name.IsValid &&
        ArgsType is not null &&
        ResultType is not null;

    /// <summary>
    /// 确定性地比较两个事务标识的顺序；未初始化标识排在所有有效标识之前。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="TransactionToken"/>。</param>
    /// <returns>小于 0 表示当前在前，0 表示相等，大于 0 表示当前在后。</returns>
    public int CompareTo(TransactionToken other)
    {
        var validCompare = IsValid.CompareTo(other.IsValid);
        if (validCompare != 0)
        {
            return validCompare;
        }

        if (!IsValid)
        {
            return 0;
        }

        var runtimeCompare = RuntimeId.CompareTo(other.RuntimeId);
        if (runtimeCompare != 0)
        {
            return runtimeCompare;
        }

        var indexCompare = RegistrationIndex.CompareTo(other.RegistrationIndex);
        if (indexCompare != 0)
        {
            return indexCompare;
        }

        var ownerCompare = Owner.CompareTo(other.Owner);
        if (ownerCompare != 0)
        {
            return ownerCompare;
        }

        var nsCompare = Namespace.CompareTo(other.Namespace);
        if (nsCompare != 0)
        {
            return nsCompare;
        }

        var nameCompare = Name.CompareTo(other.Name);
        if (nameCompare != 0)
        {
            return nameCompare;
        }

        if (ReferenceEquals(Scope, other.Scope))
        {
            return 0;
        }

        return RuntimeHelpers.GetHashCode(Scope).CompareTo(RuntimeHelpers.GetHashCode(other.Scope));
    }

    /// <summary>
    /// 判断两个事务标识是否属于同一运行作用域且全部元数据完全一致。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="TransactionToken"/>。</param>
    /// <returns>相等返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool Equals(TransactionToken other) =>
        ReferenceEquals(Scope, other.Scope) &&
        RegistrationIndex == other.RegistrationIndex &&
        Owner.Equals(other.Owner) &&
        Namespace.Equals(other.Namespace) &&
        Name.Equals(other.Name) &&
        Permissions == other.Permissions &&
        DefaultRejectionPolicy == other.DefaultRejectionPolicy &&
        ArgsType == other.ArgsType &&
        ResultType == other.ResultType;

    /// <summary>
    /// 返回与引用作用域及全部字段一致的哈希码。
    /// </summary>
    /// <returns>当前实例的哈希码。</returns>
    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(RuntimeHelpers.GetHashCode(Scope));
        hc.Add(RegistrationIndex);
        hc.Add(Owner);
        hc.Add(Namespace);
        hc.Add(Name);
        hc.Add(Permissions);
        hc.Add(DefaultRejectionPolicy);
        hc.Add(ArgsType);
        hc.Add(ResultType);
        return hc.ToHashCode();
    }

    /// <summary>
    /// 返回用于诊断的可读事务标识文本。
    /// </summary>
    /// <returns>有效标识返回 <c>"{RuntimeId}:{Namespace}.{Name}#{RegistrationIndex}"</c>；未初始化返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() =>
        IsValid ? $"{RuntimeId}:{Namespace}.{Name}#{RegistrationIndex}" : SymbolRules.UninitializedDisplay;
}
