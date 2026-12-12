// ============================================================================
// 模块分层：K0 - Foundation.Primitives（Avls.Kernel.Foundation.Primitives）
// 文件职责：定义运行时实例私有作用域令牌 RuntimeScopeToken、诊断标识 RuntimeId 及
//           合并后的单一权威身份 OwnerId（依 D01 取消独立参与者双身份体系）。
// ============================================================================

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Avls.Kernel.Foundation.Primitives;

/// <summary>
/// 表示单个运行实例不可伪造的引用相等性作用域令牌。
/// </summary>
/// <remarks>
/// 即使两个独立运行实例使用完全相同的 <see cref="RuntimeId"/>、名称与注册顺序，
/// 各自的 <see cref="RuntimeScopeToken"/> 引用也不相等，从而彻底杜绝跨实例句柄混用。
/// </remarks>
internal sealed class RuntimeScopeToken
{
    /// <summary>
    /// 使用指定运行时诊断标识构造私有作用域令牌。
    /// </summary>
    /// <param name="runtimeId">已校验有效的运行时诊断标识。</param>
    internal RuntimeScopeToken(RuntimeId runtimeId)
    {
        if (!runtimeId.IsValid)
        {
            throw new ArgumentException("RuntimeId must be valid when creating a scope token.", nameof(runtimeId));
        }

        RuntimeId = runtimeId;
    }

    /// <summary>
    /// 获取关联的运行时诊断标识。
    /// </summary>
    internal RuntimeId RuntimeId { get; }

    // 仅在首次绑定时为当前运行生成凭据认证密钥。独立于可重复使用的 RuntimeId，不参与工作排序或业务演算。
    // 没有预约的运行无额外密钥分配。密钥和凭据均不属于跨实例持久化或确定性重放的输入。
    private byte[]? _reservationKey;
    private const int ReservationLength = sizeof(long) + HMACSHA256.HashSizeInBytes;

    /// <summary>实例内工作定位凭据仅保存序号及认证码，不注册额外工作，也不复制截止时间与所有权。</summary>
    internal string BindReservation(WorkId id)
    {
        var key = LazyInitializer.EnsureInitialized(ref _reservationKey,
            static () => RandomNumberGenerator.GetBytes(HMACSHA256.HashSizeInBytes));
        Span<byte> token = stackalloc byte[ReservationLength];
        BinaryPrimitives.WriteInt64BigEndian(token, id.IssuanceSerial);
        HMACSHA256.HashData(key, token[..sizeof(long)], token[sizeof(long)..]);
        return Convert.ToHexString(token);
    }

    /// <summary>严格检查长度、编码、作用域认证码和序号，成功后仍须在权威索引重查角色和待处理状态。</summary>
    internal bool TryResolveReservation(string? value, out WorkId id)
    {
        // 1. 拒绝非规范文本和未经本实例绑定的请求。输入长度上限固定，不因外部字符串增长而分配。
        id = default;
        var key = _reservationKey;
        if (key is null || value is not { Length: ReservationLength * 2 } ||
            value.AsSpan().ContainsAnyInRange('a', 'f')) return false;
        Span<byte> token = stackalloc byte[ReservationLength];
        if (Convert.FromHexString(value, token, out _, out _) != System.Buffers.OperationStatus.Done) return false;

        // 2. 先校验实例内凭据，再恢复原有身份。裸序号、换号、同名实例旧数据均不能定位工作。
        Span<byte> expected = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(key, token[..sizeof(long)], expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, token[sizeof(long)..])) return false;
        var serial = BinaryPrimitives.ReadInt64BigEndian(token);
        if (serial <= 0) return false;
        id = new WorkId(this, serial);
        return true;
    }

    // 每个运行实例独立跟踪同步验证器所在的线程。只在调用的栈帧存活期间占用槽位，
    // 其他线程仍可并发读取同一不可变快照，不能误投毒无关操作。
    private readonly ThreadLocal<ValidationFrame?> _validation = new();

    private sealed class ValidationFrame
    {
        internal bool Violated { get; set; }
    }

    internal void EnsureOutsideValidation()
    {
        if (_validation.Value is { } frame)
        {
            // 先记录不可逆的违规，再抛错。验证器即使自行吞掉异常也不能返回成功。
            frame.Violated = true;
            throw new InvalidOperationException("Runtime access from a payload validator is forbidden.");
        }
    }

    internal bool Validate(EncodedValue? value, int maxBytes, PayloadValidator validator)
    {
        // 1. 空引用和超长输入不得进入受信任的验证回调，更不能先执行目标业务。
        EnsureOutsideValidation();
        if (value is null || value.Length > maxBytes)
        {
            return false;
        }

        // 2. 同一线程只允许一层验证。协议异常统一封装，防止伪造业务拒绝或泄露内容。
        var frame = new ValidationFrame();
        _validation.Value = frame;
        try
        {
            var valid = validator(value);
            if (frame.Violated)
            {
                throw new InvalidOperationException("Payload validator violated isolation.");
            }

            return valid;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Payload validator failed.", ex);
        }
        finally
        {
            _validation.Value = null;
        }
    }
}

/// <summary>
/// 表示运行实例的可读诊断标识值对象。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="RuntimeId"/> 仅用于日志、回执与诊断标识；同名 <see cref="RuntimeId"/>
/// 不授予任何跨实例访问权限，实际隔离由不可伪造的内部作用域令牌保证。
/// </para>
/// <para>
/// 遵循与 <see cref="NamespaceId"/> 相同的纯 ASCII 分段命名文法。
/// </para>
/// </remarks>
public readonly record struct RuntimeId : IComparable<RuntimeId>
{
    private readonly string? _value;

    private RuntimeId(string validatedValue, bool _)
    {
        _value = validatedValue;
    }

    /// <summary>
    /// 使用满足分段符号文法的字符串构造 <see cref="RuntimeId"/>。
    /// </summary>
    /// <param name="value">运行时标识字符串，长度需在 1 至 128 个 ASCII 字符之间。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="value"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="value"/> 不符合符号文法时抛出。</exception>
    public RuntimeId(string value)
    {
        _value = SymbolRules.Validate(value, nameof(value), nameof(RuntimeId));
    }

    /// <summary>
    /// 获取经校验的运行时标识字符串。
    /// </summary>
    /// <exception cref="InvalidOperationException">当实例为未初始化默认值时抛出。</exception>
    public string Value =>
        _value ?? throw new InvalidOperationException("Cannot access Value on an uninitialized RuntimeId.");

    /// <summary>
    /// 获取一个值，指示当前 <see cref="RuntimeId"/> 是否为有效已初始化标识。
    /// </summary>
    public bool IsValid => _value is not null;

    /// <summary>
    /// 获取默认的运行时标识（<c>"avls.kernel"</c>）。
    /// </summary>
    public static RuntimeId Default => new("avls.kernel", true);

    /// <summary>
    /// 尝试解析字符串为 <see cref="RuntimeId"/>。
    /// </summary>
    /// <param name="value">待解析文本，可为 <see langword="null"/>。</param>
    /// <param name="result">解析成功时输出有效标识；失败时输出 <see langword="default"/>。</param>
    /// <returns>若文本符合文法则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public static bool TryParse(string? value, out RuntimeId result)
    {
        if (SymbolRules.IsValid(value))
        {
            result = new RuntimeId(value, true);
            return true;
        }

        result = default;
        return false;
    }

    /// <summary>
    /// 按 Ordinal 顺序比较两个 <see cref="RuntimeId"/>。
    /// </summary>
    /// <param name="other">要比较的另一实例。</param>
    /// <returns>小于 0 表示当前在前，0 表示相等，大于 0 表示当前在后。</returns>
    public int CompareTo(RuntimeId other) => string.CompareOrdinal(_value, other._value);

    /// <summary>
    /// 判断两个 <see cref="RuntimeId"/> 是否按 Ordinal 相等。
    /// </summary>
    /// <param name="other">要比较的另一实例。</param>
    /// <returns>相等返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool Equals(RuntimeId other) => string.Equals(_value, other._value, StringComparison.Ordinal);

    /// <summary>
    /// 返回与 Ordinal 相等性一致的哈希码。
    /// </summary>
    /// <returns>当前实例的哈希码。</returns>
    public override int GetHashCode() => _value is null ? 0 : StringComparer.Ordinal.GetHashCode(_value);

    /// <summary>
    /// 返回诊断字符串表示。
    /// </summary>
    /// <returns>原始有效文本或 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() => _value ?? SymbolRules.UninitializedDisplay;
}

/// <summary>
/// 表示绑定到具体运行实例的单一领域权威身份（依 R3 决策 D01 合并状态所有者与调用参与者）。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="OwnerId"/> 只能由运行装配器在装配期签发，内部携带不可伪造的作用域引用。
/// 命名空间与名称仅用于诊断与注册防重，不构成跨实例权限推导依据。
/// </para>
/// </remarks>
public readonly record struct OwnerId : IComparable<OwnerId>
{
    internal OwnerId(
        RuntimeScopeToken scope,
        long token,
        NamespaceId @namespace,
        SymbolName name)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(token);

        if (!@namespace.IsValid)
        {
            throw new ArgumentException("Owner namespace must be valid.", nameof(@namespace));
        }

        if (!name.IsValid)
        {
            throw new ArgumentException("Owner name must be valid.", nameof(name));
        }

        Scope = scope;
        Token = token;
        Namespace = @namespace;
        Name = name;
    }

    /// <summary>
    /// 获取所属运行实例的私有作用域令牌；外部不可构造或伪造。
    /// </summary>
    internal RuntimeScopeToken? Scope { get; }

    /// <summary>
    /// 获取运行实例内唯一分配的正整数令牌序号（有效值严格大于 0）。
    /// </summary>
    public long Token { get; }

    /// <summary>
    /// 获取所有者声明的命名空间（仅用于组织与诊断，不作为权限依据）。
    /// </summary>
    public NamespaceId Namespace { get; }

    /// <summary>
    /// 获取所有者声明的符号名称。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化时返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.RuntimeId ?? default;

    /// <summary>
    /// 获取一个值，指示当前 <see cref="OwnerId"/> 是否已由运行实例有效签发。
    /// </summary>
    public bool IsValid =>
        Scope is not null &&
        Token > 0 &&
        Namespace.IsValid &&
        Name.IsValid &&
        Scope.RuntimeId.IsValid;

    /// <summary>
    /// 确定性地比较两个 <see cref="OwnerId"/> 的顺序；未初始化实例排在所有有效实例之前。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="OwnerId"/>。</param>
    /// <returns>小于 0 表示当前在前，0 表示相等，大于 0 表示当前在后。</returns>
    public int CompareTo(OwnerId other)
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
    /// 判断两个 <see cref="OwnerId"/> 是否来自同一作用域令牌且具有完全相同的身份字段。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="OwnerId"/>。</param>
    /// <returns>若同属同一作用域且身份字段完全一致返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool Equals(OwnerId other) =>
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
    /// 返回用于诊断的可读标识文本。
    /// </summary>
    /// <returns>有效实例返回 <c>"{RuntimeId}:{Namespace}.{Name}#{Token}"</c>；未初始化返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() =>
        IsValid ? $"{RuntimeId}:{Namespace}.{Name}#{Token}" : SymbolRules.UninitializedDisplay;
}
