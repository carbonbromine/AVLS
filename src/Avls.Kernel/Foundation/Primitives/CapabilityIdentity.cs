// ============================================================================
// 模块分层：K0 - Foundation.Primitives（Avls.Kernel.Foundation.Primitives）
// 文件职责：定义公共能力导出标识 ExportId、非泛型只读查询窄标识 QueryToken、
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

    /// <summary>允许在活跃事务内部通过同步联合调用（<c>Invoke</c> / <c>InvokeExport</c>）触发命令。</summary>
    Invoke = 1 << 1,

    /// <summary>允许通过调度入口（<c>Schedule</c> / <c>ScheduleExport</c>）安排未来或同刻独立执行。</summary>
    Schedule = 1 << 2,

    /// <summary>允许由预测器作为边界候选返回并在正时间边界触发。</summary>
    Predict = 1 << 3,

    /// <summary>允许以只读方式执行查询（外部快照查询或事务内当前草稿查询）。</summary>
    Query = 1 << 4,

    /// <summary>包含命令侧的全部四类调用模式（不含 <see cref="Query"/>）。</summary>
    AllCommandModes = Execute | Invoke | Schedule | Predict
}

/// <summary>
/// 表示绑定到具体运行实例的公共能力导出稳定标识，与内部定义索引相互独立。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ExportId"/> 仅标识一项在装配期显式导出的公共契约；持有 <see cref="ExportId"/>
/// 不等于拥有调用权限，实际执行时仍须在统一分派路径校验运行作用域、静态授权与当前状态下的动态可用性。
/// </para>
/// </remarks>
[KernelProvenImmutable]
public readonly record struct ExportId : IComparable<ExportId>
{
    internal ExportId(
        RuntimeScopeToken scope,
        int exportIndex,
        string publicName,
        CapabilityOperationKind kind)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegative(exportIndex);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicName);

        Scope = scope;
        ExportIndex = exportIndex;
        PublicName = publicName;
        Kind = kind;
    }

    /// <summary>
    /// 获取所属运行实例的私有作用域令牌。
    /// </summary>
    internal RuntimeScopeToken? Scope { get; }

    /// <summary>
    /// 获取导出目录中固定冻结的确定性序号索引（有效值大于或等于 0）。
    /// </summary>
    internal int ExportIndex { get; }

    /// <summary>
    /// 获取运行实例内全局唯一且稳定的公共导出名称（例如 <c>"domain.action"</c>）。
    /// </summary>
    public string? PublicName { get; }

    /// <summary>
    /// 获取该公共导出对应的底层操作性质（命令或只读查询）。
    /// </summary>
    public CapabilityOperationKind Kind { get; }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化时返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.RuntimeId ?? default;

    /// <summary>
    /// 获取一个值，指示当前导出标识是否由有效运行实例在装配期签发。
    /// </summary>
    public bool IsValid =>
        Scope is not null &&
        ExportIndex >= 0 &&
        !string.IsNullOrWhiteSpace(PublicName);

    /// <summary>
    /// 按有效性、运行时标识、导出序号与公共名称确定性比较两个 <see cref="ExportId"/>。
    /// </summary>
    /// <param name="other">要比较的另一个导出标识。</param>
    /// <returns>小于 0 表示当前在前，0 表示相等，大于 0 表示当前在后。</returns>
    public int CompareTo(ExportId other)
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

        var indexCompare = ExportIndex.CompareTo(other.ExportIndex);
        if (indexCompare != 0)
        {
            return indexCompare;
        }

        var nameCompare = string.CompareOrdinal(PublicName, other.PublicName);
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
    /// 判断两个导出标识是否来自同一作用域且导出槽位、名称与类型完全一致。
    /// </summary>
    /// <param name="other">要比较的另一个导出标识。</param>
    /// <returns>相等返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool Equals(ExportId other) =>
        ReferenceEquals(Scope, other.Scope) &&
        ExportIndex == other.ExportIndex &&
        Kind == other.Kind &&
        string.Equals(PublicName, other.PublicName, StringComparison.Ordinal);

    /// <summary>
    /// 返回与引用作用域及导出元数据一致的哈希码。
    /// </summary>
    /// <returns>当前实例的哈希码。</returns>
    public override int GetHashCode() =>
        HashCode.Combine(
            RuntimeHelpers.GetHashCode(Scope),
            ExportIndex,
            Kind,
            PublicName is null ? 0 : StringComparer.Ordinal.GetHashCode(PublicName));

    /// <summary>
    /// 返回用于诊断的可读导出标识文本。
    /// </summary>
    /// <returns>有效标识返回 <c>"{RuntimeId}:export:{PublicName}#{ExportIndex}"</c>；未初始化返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() =>
        IsValid ? $"{RuntimeId}:export:{PublicName}#{ExportIndex}" : SymbolRules.UninitializedDisplay;
}

/// <summary>
/// 表示绑定到具体运行实例的非泛型只读查询定义窄标识。
/// </summary>
/// <remarks>
/// 与 <see cref="TransactionToken"/> 对称，本结构不携带委托实现，仅保存不可伪造作用域、
/// 注册序号、所有者、命名空间、符号名称及入参/返回值静态类型。
/// </remarks>
[KernelProvenImmutable]
public readonly record struct QueryToken : IComparable<QueryToken>
{
    internal QueryToken(
        RuntimeScopeToken scope,
        int registrationIndex,
        OwnerId owner,
        NamespaceId @namespace,
        SymbolName name,
        Type argsType,
        Type resultType)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegative(registrationIndex);
        ArgumentNullException.ThrowIfNull(argsType);
        ArgumentNullException.ThrowIfNull(resultType);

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
        ArgsType = argsType;
        ResultType = resultType;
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
    /// 获取查询输入参数静态类型（未初始化时为 <see langword="null"/>）。
    /// </summary>
    public Type? ArgsType { get; }

    /// <summary>
    /// 获取查询返回值静态类型（未初始化时为 <see langword="null"/>）。
    /// </summary>
    public Type? ResultType { get; }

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
        Name.IsValid &&
        ArgsType is not null &&
        ResultType is not null;

    /// <summary>
    /// 确定性地比较两个查询窄标识的顺序。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="QueryToken"/>。</param>
    /// <returns>小于 0 表示当前在前，0 表示相等，大于 0 表示当前在后。</returns>
    public int CompareTo(QueryToken other)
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
    /// <param name="other">要比较的另一个 <see cref="QueryToken"/>。</param>
    /// <returns>相等返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool Equals(QueryToken other) =>
        ReferenceEquals(Scope, other.Scope) &&
        RegistrationIndex == other.RegistrationIndex &&
        Owner.Equals(other.Owner) &&
        Namespace.Equals(other.Namespace) &&
        Name.Equals(other.Name) &&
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
        hc.Add(ArgsType);
        hc.Add(ResultType);
        return hc.ToHashCode();
    }

    /// <summary>
    /// 返回用于诊断的可读查询标识文本。
    /// </summary>
    /// <returns>有效标识返回 <c>"{RuntimeId}:query:{Namespace}.{Name}#{RegistrationIndex}"</c>；未初始化返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() =>
        IsValid ? $"{RuntimeId}:query:{Namespace}.{Name}#{RegistrationIndex}" : SymbolRules.UninitializedDisplay;
}
