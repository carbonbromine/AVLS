// ============================================================================
// 模块分层：K0 - Foundation.Primitives（Avls.Kernel.Foundation.Primitives）
// 文件职责：定义非泛型只读查询窄标识 QueryHandle、
//           操作种类 CapabilityOperationKind 与统一访问入口标志 CapabilityAccessModes。
// ============================================================================

using System.Runtime.CompilerServices;

namespace Avls.Kernel.Foundation.Primitives;

/// <summary>
/// 标识已注册或已导出能力的执行性质（仅为运行层读写区分，不包含任何业务领域分类）。
/// </summary>
public enum CapabilityOperationKind
{
    /// <summary>事务型命令，通过统一事务上下文修改权威状态或安排工作。</summary>
    Command = 0,

    /// <summary>纯只读查询，不产生提交根、不推进逻辑时间、不修改状态或安排表。</summary>
    Query = 1
}

/// <summary>
/// 指定主体对某项已注册或已导出能力允许使用的调用模式位标志。
/// </summary>
/// <remarks>
/// 静态授权必须与目标定义自身声明的入口标志同时满足（取交集）；
/// 任何授权都不能越过定义未开放的触发入口，查询也不参与调度或预测入口。
/// </remarks>
[Flags]
public enum CapabilityAccessModes
{
    /// <summary>不授予任何调用模式。</summary>
    None = 0,

    /// <summary>允许通过外部立即执行入口（<c>Execute</c>）触发命令。</summary>
    Execute = 1 << 0,

    /// <summary>允许在活跃事务内部通过同步联合调用（<c>Invoke</c>）触发命令。</summary>
    Invoke = 1 << 1,

    /// <summary>允许通过调度入口（<c>Schedule</c>）安排未来或同刻独立执行。</summary>
    Schedule = 1 << 2,

    /// <summary>允许由预测器作为边界候选返回并在正时间边界触发。</summary>
    Predict = 1 << 3,

    /// <summary>允许以只读方式执行查询（外部快照查询或事务内当前草稿查询）。</summary>
    Query = 1 << 4,

    /// <summary>包含命令侧的全部四类调用模式（不含 <see cref="Query"/>）。</summary>
    AllCommandModes = Execute | Invoke | Schedule | Predict
}

/// <summary>
/// 表示绑定到具体运行实例的非泛型只读查询定义窄标识。
/// </summary>
/// <remarks>
/// 与 <see cref="TransactionHandle"/> 对称，本结构不携带委托实现，仅保存不可伪造作用域、
/// 注册序号、所有者、命名空间、符号名称。
/// </remarks>
public readonly record struct QueryHandle : IComparable<QueryHandle>
{
    internal QueryHandle(
        RuntimeScopeToken scope,
        int registrationIndex,
        OwnerId owner,
        NamespaceId @namespace,
        SymbolName name)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegative(registrationIndex);

        if (!owner.IsValid || !ReferenceEquals(owner.Scope, scope))
        {
            throw new ArgumentException("Query owner must be valid and belong to the same runtime scope.", nameof(owner));
        }

        if (!@namespace.IsValid)
        {
            throw new ArgumentException("Query namespace must be valid.", nameof(@namespace));
        }

        if (!name.IsValid)
        {
            throw new ArgumentException("Query name must be valid.", nameof(name));
        }

        Scope = scope;
        RegistrationIndex = registrationIndex;
        Owner = owner;
        Namespace = @namespace;
        Name = name;
    }

    internal RuntimeScopeToken? Scope { get; }

    internal int RegistrationIndex { get; }

    /// <summary>
    /// 获取拥有该查询处理函数的领域权威身份。
    /// </summary>
    public OwnerId Owner { get; }

    /// <summary>
    /// 获取查询所属命名空间。
    /// </summary>
    public NamespaceId Namespace { get; }

    /// <summary>
    /// 获取查询符号名称。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化时返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.RuntimeId ?? default;

    /// <summary>
    /// 获取一个值，指示当前查询标识是否已由运行实例有效装配。
    /// </summary>
    public bool IsValid =>
        Scope is not null &&
        RegistrationIndex >= 0 &&
        Owner.IsValid &&
        ReferenceEquals(Owner.Scope, Scope) &&
        Namespace.IsValid &&
        Name.IsValid;

    /// <summary>
    /// 确定性地比较两个查询窄标识的顺序。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="QueryHandle"/>。</param>
    /// <returns>小于 0 表示当前在前，0 表示相等，大于 0 表示当前在后。</returns>
    public int CompareTo(QueryHandle other)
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
    /// 判断两个查询窄标识是否同属同一作用域且全部字段一致。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="QueryHandle"/>。</param>
    /// <returns>相等返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool Equals(QueryHandle other) =>
        ReferenceEquals(Scope, other.Scope) &&
        RegistrationIndex == other.RegistrationIndex &&
        Owner.Equals(other.Owner) &&
        Namespace.Equals(other.Namespace) &&
        Name.Equals(other.Name);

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
        return hc.ToHashCode();
    }

    /// <summary>
    /// 返回用于诊断的可读查询标识文本。
    /// </summary>
    /// <returns>有效标识返回 <c>"{RuntimeId}:query:{Namespace}.{Name}#{RegistrationIndex}"</c>；未初始化返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() =>
        IsValid ? $"{RuntimeId}:query:{Namespace}.{Name}#{RegistrationIndex}" : SymbolRules.UninitializedDisplay;
}
