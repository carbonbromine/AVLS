// ============================================================================
// 模块分层：K0 - Foundation.Primitives（Avls.Kernel.Foundation.Primitives）
// 文件职责：定义外部授权主体标识 ExternalPrincipalId、统一调用主体值对象 CallerPrincipal
//           及主体类型枚举 CallerPrincipalKind，为统一鉴权、执行帧溯源与工作签发提供不可伪造身份。
// ============================================================================

using System.Runtime.CompilerServices;

namespace Avls.Kernel.Foundation.Primitives;

/// <summary>
/// 标识统一调用主体 <see cref="CallerPrincipal"/> 的类别。
/// </summary>
public enum CallerPrincipalKind
{
    /// <summary>未初始化或空主体，不具备任何调用权限。</summary>
    None = 0,

    /// <summary>运行实例内部注册的领域权威所有者（<see cref="OwnerId"/>）。</summary>
    Owner = 1,

    /// <summary>在装配期显式注册的外部授权主体（<see cref="ExternalPrincipalId"/>）。</summary>
    External = 2,

    /// <summary>仅限受信运行装配层或驱动管理员使用的受限管理主体，绝不可由普通外部客户端自报。</summary>
    RuntimeAdmin = 3
}

/// <summary>
/// 表示在装配期注册、绑定到具体运行实例的不可伪造外部授权主体标识。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ExternalPrincipalId"/> 用于区分不同外部调用方（例如受控宿主客户端、外部脚本/决策适配器或观测者），
/// 防止将 <see cref="OwnerId"/> 暴露为可由外部参数自报的鉴权凭证。同名跨实例标识因内部作用域令牌不同而被隔离。
/// </para>
/// </remarks>
[KernelProvenImmutable]
public readonly record struct ExternalPrincipalId : IComparable<ExternalPrincipalId>
{
    internal ExternalPrincipalId(
        RuntimeScopeToken scope,
        long token,
        NamespaceId @namespace,
        SymbolName name)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(token);

        if (!@namespace.IsValid)
        {
            throw new ArgumentException("External principal namespace must be valid.", nameof(@namespace));
        }

        if (!name.IsValid)
        {
            throw new ArgumentException("External principal name must be valid.", nameof(name));
        }

        Scope = scope;
        Token = token;
        Namespace = @namespace;
        Name = name;
    }

    /// <summary>
    /// 获取所属运行实例的私有作用域令牌；外部代码无法伪造。
    /// </summary>
    internal RuntimeScopeToken? Scope { get; }

    /// <summary>
    /// 获取运行实例内唯一分配的正整数主体序号（有效值严格大于 0）。
    /// </summary>
    public long Token { get; }

    /// <summary>
    /// 获取外部主体声明的命名空间（仅用于组织与诊断，不构成权限依据）。
    /// </summary>
    public NamespaceId Namespace { get; }

    /// <summary>
    /// 获取外部主体声明的符号名称。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化时返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.RuntimeId ?? default;

    /// <summary>
    /// 获取一个值，指示当前外部主体标识是否由运行实例有效签发。
    /// </summary>
    public bool IsValid =>
        Scope is not null &&
        Token > 0 &&
        Namespace.IsValid &&
        Name.IsValid &&
        Scope.RuntimeId.IsValid;

    /// <summary>
    /// 按有效性、运行时标识、令牌序号与符号名称确定性比较两个 <see cref="ExternalPrincipalId"/>。
    /// </summary>
    /// <param name="other">要比较的另一个外部主体标识。</param>
    /// <returns>小于 0 表示当前在前，0 表示相等，大于 0 表示当前在后。</returns>
    public int CompareTo(ExternalPrincipalId other)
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

        var tokenCompare = Token.CompareTo(other.Token);
        if (tokenCompare != 0)
        {
            return tokenCompare;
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
    /// 判断两个外部主体标识是否来自同一运行作用域且全部身份字段一致。
    /// </summary>
    /// <param name="other">要比较的另一个外部主体标识。</param>
    /// <returns>完全相等返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool Equals(ExternalPrincipalId other) =>
        ReferenceEquals(Scope, other.Scope) &&
        Token == other.Token &&
        Namespace.Equals(other.Namespace) &&
        Name.Equals(other.Name);

    /// <summary>
    /// 返回与引用作用域及身份字段一致的哈希码。
    /// </summary>
    /// <returns>当前实例的哈希码。</returns>
    public override int GetHashCode() =>
        HashCode.Combine(RuntimeHelpers.GetHashCode(Scope), Token, Namespace, Name);

    /// <summary>
    /// 返回用于诊断的可读外部主体文本表示。
    /// </summary>
    /// <returns>有效实例返回 <c>"{RuntimeId}:ext:{Namespace}.{Name}#{Token}"</c>；未初始化返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() =>
        IsValid ? $"{RuntimeId}:ext:{Namespace}.{Name}#{Token}" : SymbolRules.UninitializedDisplay;
}

/// <summary>
/// 表示运行实例内经过作用域绑定的统一调用主体，封装领域所有者、外部主体或受信管理身份。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="CallerPrincipal"/> 用于承载执行帧中的直接调用者（<c>Caller</c>）、根触发来源（<c>Origin</c>）、
/// 待处理工作签发者与静态授权目标。该值对象仅表达主体身份，不包含隐式权限继承语义。
/// </para>
/// </remarks>
[KernelProvenImmutable]
public readonly record struct CallerPrincipal : IComparable<CallerPrincipal>
{
    private CallerPrincipal(
        RuntimeScopeToken? scope,
        CallerPrincipalKind kind,
        OwnerId owner,
        ExternalPrincipalId externalPrincipal)
    {
        Scope = scope;
        Kind = kind;
        Owner = owner;
        ExternalPrincipal = externalPrincipal;
    }

    /// <summary>
    /// 获取所属运行实例的私有作用域令牌。
    /// </summary>
    internal RuntimeScopeToken? Scope { get; }

    /// <summary>
    /// 获取当前调用主体的类别。
    /// </summary>
    public CallerPrincipalKind Kind { get; }

    /// <summary>
    /// 当 <see cref="Kind"/> 为 <see cref="CallerPrincipalKind.Owner"/> 时，获取关联的领域所有者标识；否则为 <see langword="default"/>。
    /// </summary>
    public OwnerId Owner { get; }

    /// <summary>
    /// 当 <see cref="Kind"/> 为 <see cref="CallerPrincipalKind.External"/> 时，获取关联的外部授权主体标识；否则为 <see langword="default"/>。
    /// </summary>
    public ExternalPrincipalId ExternalPrincipal { get; }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化时返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.RuntimeId ?? default;

    /// <summary>
    /// 获取一个值，指示当前调用主体是否已有效初始化且内部作用域完全一致。
    /// </summary>
    public bool IsValid => Kind switch
    {
        CallerPrincipalKind.Owner => Scope is not null && Owner.IsValid && ReferenceEquals(Owner.Scope, Scope),
        CallerPrincipalKind.External => Scope is not null && ExternalPrincipal.IsValid && ReferenceEquals(ExternalPrincipal.Scope, Scope),
        CallerPrincipalKind.RuntimeAdmin => Scope is not null && Scope.RuntimeId.IsValid,
        _ => false
    };

    /// <summary>
    /// 由有效的领域所有者标识构造 <see cref="CallerPrincipal"/>。
    /// </summary>
    /// <param name="owner">由目标运行实例签发的有效 <see cref="OwnerId"/>。</param>
    /// <returns>绑定到同一作用域的所有者调用主体。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="owner"/> 未初始化时抛出。</exception>
    public static CallerPrincipal FromOwner(OwnerId owner)
    {
        if (!owner.IsValid || owner.Scope is null)
        {
            throw new ArgumentException("OwnerId must be valid to construct a CallerPrincipal.", nameof(owner));
        }

        return new CallerPrincipal(owner.Scope, CallerPrincipalKind.Owner, owner, default);
    }

    /// <summary>
    /// 由有效的外部主体标识构造 <see cref="CallerPrincipal"/>。
    /// </summary>
    /// <param name="principal">由目标运行实例签发的有效 <see cref="ExternalPrincipalId"/>。</param>
    /// <returns>绑定到同一作用域的外部调用主体。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="principal"/> 未初始化时抛出。</exception>
    public static CallerPrincipal FromExternal(ExternalPrincipalId principal)
    {
        if (!principal.IsValid || principal.Scope is null)
        {
            throw new ArgumentException("ExternalPrincipalId must be valid to construct a CallerPrincipal.", nameof(principal));
        }

        return new CallerPrincipal(principal.Scope, CallerPrincipalKind.External, default, principal);
    }

    /// <summary>
    /// 构造仅限内核内部与受信装配层使用的运行管理主体。
    /// </summary>
    internal static CallerPrincipal CreateAdmin(RuntimeScopeToken scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new CallerPrincipal(scope, CallerPrincipalKind.RuntimeAdmin, default, default);
    }

    /// <summary>
    /// 确定性地比较两个调用主体的顺序。
    /// </summary>
    /// <param name="other">要比较的另一个调用主体。</param>
    /// <returns>小于 0 表示当前在前，0 表示相等，大于 0 表示当前在后。</returns>
    public int CompareTo(CallerPrincipal other)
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

        var kindCompare = Kind.CompareTo(other.Kind);
        if (kindCompare != 0)
        {
            return kindCompare;
        }

        return Kind switch
        {
            CallerPrincipalKind.Owner => Owner.CompareTo(other.Owner),
            CallerPrincipalKind.External => ExternalPrincipal.CompareTo(other.ExternalPrincipal),
            _ => ReferenceEquals(Scope, other.Scope)
                ? 0
                : RuntimeHelpers.GetHashCode(Scope).CompareTo(RuntimeHelpers.GetHashCode(other.Scope))
        };
    }

    /// <summary>
    /// 判断两个调用主体是否同属同一运行作用域且身份完全相等。
    /// </summary>
    /// <param name="other">要比较的另一个调用主体。</param>
    /// <returns>相等返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool Equals(CallerPrincipal other) =>
        ReferenceEquals(Scope, other.Scope) &&
        Kind == other.Kind &&
        Owner.Equals(other.Owner) &&
        ExternalPrincipal.Equals(other.ExternalPrincipal);

    /// <summary>
    /// 返回与引用作用域及身份字段一致的哈希码。
    /// </summary>
    /// <returns>当前实例的哈希码。</returns>
    public override int GetHashCode() =>
        HashCode.Combine(RuntimeHelpers.GetHashCode(Scope), Kind, Owner, ExternalPrincipal);

    /// <summary>
    /// 返回用于诊断的可读主体文本表示。
    /// </summary>
    /// <returns>有效主体返回对应文本；未初始化返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() => Kind switch
    {
        CallerPrincipalKind.Owner when IsValid => Owner.ToString(),
        CallerPrincipalKind.External when IsValid => ExternalPrincipal.ToString(),
        CallerPrincipalKind.RuntimeAdmin when IsValid => $"{RuntimeId}:admin",
        _ => SymbolRules.UninitializedDisplay
    };
}
