// ============================================================================
// 模块分层：Layer 1 - State（Avls.Kernel.State）
// 文件职责：定义运行时作用域令牌与强类型身份句柄（RuntimeId、OwnerId、ParticipantId），
//           严格区分仅作名称分组的 Layer 0 NamespaceId 与由运行时签发的不可伪造能力句柄。
//           本文件不负责权限表查询、事务帧管理或状态存储。
// ============================================================================

using System.Globalization;
using Avls.Kernel.Primitives;

namespace Avls.Kernel.State;

/// <summary>
/// 单个运行实例独占的不可伪造引用令牌。
/// </summary>
/// <remarks>
/// 即使两次确定性重放使用完全相同的 <see cref="RuntimeId"/>，两个运行实例也会各自创建独立的
/// <see cref="RuntimeScopeToken"/> 对象；所有句柄校验均采用引用相等（<see cref="object.ReferenceEquals"/>），
/// 从而杜绝跨实例句柄混用与外部伪造。本类型无任何可变字段，线程安全且深度不可变。
/// </remarks>
internal sealed class RuntimeScopeToken
{
    /// <summary>
    /// 使用指定的诊断/重放运行时标识初始化新的运行实例作用域令牌。
    /// </summary>
    /// <param name="id">已校验为有效的 <see cref="RuntimeId"/>。</param>
    internal RuntimeScopeToken(RuntimeId id)
    {
        if (!id.IsValid)
        {
            throw new ArgumentException("RuntimeId must be valid (non-empty Guid).", nameof(id));
        }

        Id = id;
    }

    /// <summary>
    /// 获取该运行实例对应的稳定诊断与重放标识。
    /// </summary>
    internal RuntimeId Id { get; }
}

/// <summary>
/// 表示运行实例的稳定标识值对象，用于诊断输出、快照坐标与确定性重放映射。
/// </summary>
/// <remarks>
/// <see cref="RuntimeId"/> 本身不是写权限凭据；句柄的跨实例隔离由内核私有作用域引用令牌额外保障。
/// <c>default(RuntimeId)</c> 对应 <see cref="Guid.Empty"/>，其 <see cref="IsValid"/> 为 <see langword="false"/>。
/// </remarks>
[KernelProvenImmutable]
public readonly record struct RuntimeId : IComparable<RuntimeId>
{
    /// <summary>
    /// 使用非空 <see cref="Guid"/> 构造 <see cref="RuntimeId"/>。
    /// </summary>
    /// <param name="value">非空的全局唯一标识值；不得为 <see cref="Guid.Empty"/>。</param>
    /// <exception cref="ArgumentException">当 <paramref name="value"/> 为 <see cref="Guid.Empty"/> 时抛出。</exception>
    public RuntimeId(Guid value)
    {
        if (value == Guid.Empty)
        {
            throw new ArgumentException("RuntimeId cannot be Guid.Empty.", nameof(value));
        }

        Value = value;
    }

    /// <summary>
    /// 获取底层 <see cref="Guid"/> 值；未初始化默认值返回 <see cref="Guid.Empty"/>。
    /// </summary>
    public Guid Value { get; }

    /// <summary>
    /// 获取一个值，指示当前 <see cref="RuntimeId"/> 是否为已初始化的有效标识。
    /// </summary>
    public bool IsValid => Value != Guid.Empty;

    /// <summary>
    /// 按底层 <see cref="Guid.CompareTo(Guid)"/> 顺序比较两个运行时标识。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="RuntimeId"/>。</param>
    /// <returns>小于 0 表示当前实例在前，0 表示相等，大于 0 表示当前实例在后。</returns>
    public int CompareTo(RuntimeId other) => Value.CompareTo(other.Value);

    /// <summary>
    /// 返回标准连字符格式的标识文本，未初始化实例返回 <c>"&lt;uninitialized&gt;"</c>。
    /// </summary>
    /// <returns>与文化无关的诊断文本。</returns>
    public override string ToString() => IsValid ? Value.ToString("D", CultureInfo.InvariantCulture) : "<uninitialized>";
}

/// <summary>
/// 表示绑定到特定运行实例的状态所有者身份句柄。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="OwnerId"/> 只能由运行时装配入口签发，外部代码无法通过构造器伪造。
/// 即使在同一 <see cref="NamespaceId"/> 下注册两个同名所有者实例，它们也会获得不同的单调 <see cref="Token"/>，
/// 互不混淆且不能互相覆盖状态。
/// </para>
/// <para>
/// 等价性严格校验私有运行实例作用域引用与 <see cref="Token"/>；跨运行实例句柄永不相等。
/// 每个 <see cref="OwnerId"/> 仅允许绑定至唯一权威写入参与者，禁止多个参与者共享同一所有者以绕过联合事务。
/// </para>
/// </remarks>
[KernelProvenImmutable]
public readonly record struct OwnerId : IComparable<OwnerId>
{
    /// <summary>
    /// 所属运行实例的不可伪造引用令牌；<see langword="null"/> 表示未初始化默认值。
    /// </summary>
    internal readonly RuntimeScopeToken? Scope;

    /// <summary>
    /// 由装配器在冻结前签发新的状态所有者句柄。
    /// </summary>
    /// <param name="scope">所属运行实例作用域令牌。</param>
    /// <param name="token">实例内严格递增的正整数编号（从 1 开始）。</param>
    /// <param name="ns">已校验有效的命名空间名称（仅作分组标识，不授予权限）。</param>
    /// <param name="name">已校验有效的局部符号名。</param>
    internal OwnerId(RuntimeScopeToken scope, long token, NamespaceId ns, SymbolName name)
    {
        Scope = scope;
        Token = token;
        Namespace = ns;
        Name = name;
    }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化默认值返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.Id ?? default;

    /// <summary>
    /// 获取在所属运行实例内唯一且严格为正的所有者序号；未初始化默认值返回 <c>0</c>。
    /// </summary>
    public long Token { get; }

    /// <summary>
    /// 获取所有者的命名空间名称（仅作诊断与分组，不用于授权）。
    /// </summary>
    public NamespaceId Namespace { get; }

    /// <summary>
    /// 获取所有者的符号名称（仅作诊断标识，不作为唯一主键）。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取一个值，指示当前句柄是否由有效运行实例签发。
    /// </summary>
    public bool IsValid => Scope is not null && Token > 0;

    /// <summary>
    /// 判断当前句柄是否属于指定的运行实例作用域。
    /// </summary>
    /// <param name="scope">目标运行实例作用域令牌。</param>
    /// <returns>若有效且引用令牌一致则返回 <see langword="true"/>。</returns>
    internal bool BelongsTo(RuntimeScopeToken scope) => IsValid && ReferenceEquals(Scope, scope);

    /// <summary>
    /// 按运行实例作用域引用与正整数 <see cref="Token"/> 判断两个所有者句柄是否相等。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="OwnerId"/>。</param>
    /// <returns>同为未初始化或来自同一运行实例且 <see cref="Token"/> 相同则返回 <see langword="true"/>。</returns>
    public bool Equals(OwnerId other) => ReferenceEquals(Scope, other.Scope) && Token == other.Token;

    /// <summary>
    /// 返回与 <see cref="Equals(OwnerId)"/> 一致的哈希码。
    /// </summary>
    /// <returns>当前句柄的哈希码。</returns>
    public override int GetHashCode() =>
        Scope is null ? 0 : HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Scope), Token);

    /// <summary>
    /// 按诊断标识与实例内序号提供稳定全序比较；未初始化实例排在所有有效实例之前。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="OwnerId"/>。</param>
    /// <returns>小于 0 表示当前实例在前，0 表示相同位置，大于 0 表示当前实例在后。</returns>
    public int CompareTo(OwnerId other)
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
        return runtimeCmp != 0 ? runtimeCmp : Token.CompareTo(other.Token);
    }

    /// <summary>
    /// 返回可读的诊断表示文本，不作为序列化或权限凭据格式。
    /// </summary>
    /// <returns>格式化后的诊断字符串。</returns>
    public override string ToString() =>
        IsValid
            ? string.Create(CultureInfo.InvariantCulture, $"owner:{Namespace}/{Name}#{Token}")
            : "<uninitialized-owner>";
}

/// <summary>
/// 表示绑定到特定运行实例的可执行参与者（模块实例）身份句柄。
/// </summary>
/// <remarks>
/// <para>
/// 参与者是事务帧、命令处理器、参与者调用授权、状态变化路由目标与事实签发者的主体。
/// 单个参与者可以独占拥有零个、一个或多个 <see cref="OwnerId"/> 状态范围，但两个不同参与者不得共享同一 <see cref="OwnerId"/> 的写入权。
/// </para>
/// <para>
/// 本句柄只能由运行时装配入口签发；跨运行实例或未初始化句柄在所有内核入口中均会被明确拒绝。
/// </para>
/// </remarks>
[KernelProvenImmutable]
public readonly record struct ParticipantId : IComparable<ParticipantId>
{
    /// <summary>
    /// 所属运行实例的不可伪造引用令牌；<see langword="null"/> 表示未初始化默认值。
    /// </summary>
    internal readonly RuntimeScopeToken? Scope;

    /// <summary>
    /// 由装配器在冻结前签发新的参与者句柄。
    /// </summary>
    /// <param name="scope">所属运行实例作用域令牌。</param>
    /// <param name="token">实例内严格递增的正整数编号（从 1 开始）。</param>
    /// <param name="ns">已校验有效的命名空间名称（仅作分组标识）。</param>
    /// <param name="name">已校验有效的局部符号名。</param>
    internal ParticipantId(RuntimeScopeToken scope, long token, NamespaceId ns, SymbolName name)
    {
        Scope = scope;
        Token = token;
        Namespace = ns;
        Name = name;
    }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化默认值返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.Id ?? default;

    /// <summary>
    /// 获取在所属运行实例内唯一且严格为正的参与者序号；未初始化默认值返回 <c>0</c>。
    /// </summary>
    public long Token { get; }

    /// <summary>
    /// 获取参与者的命名空间名称（仅作诊断与分组，不用于授权）。
    /// </summary>
    public NamespaceId Namespace { get; }

    /// <summary>
    /// 获取参与者的符号名称（仅作诊断标识）。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取一个值，指示当前句柄是否由有效运行实例签发。
    /// </summary>
    public bool IsValid => Scope is not null && Token > 0;

    /// <summary>
    /// 判断当前句柄是否属于指定的运行实例作用域。
    /// </summary>
    /// <param name="scope">目标运行实例作用域令牌。</param>
    /// <returns>若有效且引用令牌一致则返回 <see langword="true"/>。</returns>
    internal bool BelongsTo(RuntimeScopeToken scope) => IsValid && ReferenceEquals(Scope, scope);

    /// <summary>
    /// 按运行实例作用域引用与正整数 <see cref="Token"/> 判断两个参与者句柄是否相等。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="ParticipantId"/>。</param>
    /// <returns>同为未初始化或来自同一运行实例且 <see cref="Token"/> 相同则返回 <see langword="true"/>。</returns>
    public bool Equals(ParticipantId other) => ReferenceEquals(Scope, other.Scope) && Token == other.Token;

    /// <summary>
    /// 返回与 <see cref="Equals(ParticipantId)"/> 一致的哈希码。
    /// </summary>
    /// <returns>当前句柄的哈希码。</returns>
    public override int GetHashCode() =>
        Scope is null ? 0 : HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Scope), Token);

    /// <summary>
    /// 按诊断标识与实例内序号提供稳定全序比较；未初始化实例排在所有有效实例之前。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="ParticipantId"/>。</param>
    /// <returns>小于 0 表示当前实例在前，0 表示相同位置，大于 0 表示当前实例在后。</returns>
    public int CompareTo(ParticipantId other)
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
        return runtimeCmp != 0 ? runtimeCmp : Token.CompareTo(other.Token);
    }

    /// <summary>
    /// 返回可读的诊断表示文本，不作为序列化或权限凭据格式。
    /// </summary>
    /// <returns>格式化后的诊断字符串。</returns>
    public override string ToString() =>
        IsValid
            ? string.Create(CultureInfo.InvariantCulture, $"participant:{Namespace}/{Name}#{Token}")
            : "<uninitialized-participant>";
}
