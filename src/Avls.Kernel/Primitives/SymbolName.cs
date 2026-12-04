// ============================================================================
// 模块分层：Layer 0 - Primitives (Avls.Kernel.Primitives)
// 文件职责：定义不可变符号名值对象 SymbolName，与 NamespaceId 共享命名文法但
//           保持完全独立的类型身份，不提供跨类型隐式转换。
// ============================================================================

namespace Avls.Kernel.Primitives;

/// <summary>
/// 表示稳定的机器可读符号名值对象。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="SymbolName"/> 与 <see cref="NamespaceId"/> 共享相同的 ASCII 分段命名文法与默认值语义，
/// 但两者类型相互独立，不提供跨类型隐式转换，也不因底层字符串相同而具有跨类型等价性。
/// </para>
/// <para>
/// 本类型仅适用于符合文法的稳定符号名，不要求上层将所有外部标识或自由文本强制建模为 <see cref="SymbolName"/>。
/// </para>
/// <para>
/// 合法文法为 <c>segment ('.' segment)*</c>，其中 <c>segment := [a-z][a-z0-9_-]*</c>，
/// 总长度为 1 至 128 个 ASCII 字符（含分隔点）。不做静默裁剪、大小写转换或 Unicode 归一化。
/// </para>
/// <para>
/// <c>default(SymbolName)</c> 为未初始化值：<see cref="IsValid"/> 返回 <see langword="false"/>，
/// 访问 <see cref="Value"/> 抛出 <see cref="InvalidOperationException"/>，
/// <see cref="ToString"/> 返回 <c>"&lt;uninitialized&gt;"</c>，且在 <see cref="CompareTo"/> 中排在所有有效值之前。
/// </para>
/// </remarks>
public readonly record struct SymbolName : IComparable<SymbolName>
{
    private readonly string? _value;

    private SymbolName(string validatedValue, bool _)
    {
        _value = validatedValue;
    }

    /// <summary>
    /// 使用已满足命名文法的原始 ASCII 字符串构造 <see cref="SymbolName"/>。
    /// </summary>
    /// <param name="value">原始符号名字符串，长度需在 1 至 128 个 ASCII 字符之间。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="value"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="value"/> 不符合命名文法或长度越界时抛出。</exception>
    public SymbolName(string value)
    {
        _value = SymbolRules.Validate(value, nameof(value), nameof(SymbolName));
    }

    /// <summary>
    /// 获取经校验的原始符号名字符串。
    /// </summary>
    /// <exception cref="InvalidOperationException">当当前实例为未初始化的默认值时抛出。</exception>
    public string Value =>
        _value ?? throw new InvalidOperationException("Cannot access Value on an uninitialized SymbolName.");

    /// <summary>
    /// 获取一个值，指示当前实例是否为已通过校验的有效符号名。
    /// </summary>
    public bool IsValid => _value is not null;

    /// <summary>
    /// 尝试将输入字符串解析为 <see cref="SymbolName"/>，失败时不抛出参数校验异常。
    /// </summary>
    /// <param name="value">待校验的字符串，可为 <see langword="null"/>。</param>
    /// <param name="result">解析成功时输出有效实例；失败时输出 <see langword="default"/>。</param>
    /// <returns>若 <paramref name="value"/> 合法则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public static bool TryParse(string? value, out SymbolName result)
    {
        if (SymbolRules.IsValid(value))
        {
            result = new SymbolName(value, true);
            return true;
        }

        result = default;
        return false;
    }

    /// <summary>
    /// 使用与文化无关的 Ordinal 顺序比较当前实例与另一实例。
    /// 未初始化默认值彼此相等，且排在所有有效值之前。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="SymbolName"/>。</param>
    /// <returns>小于 0 表示当前实例在前，0 表示相等，大于 0 表示当前实例在后。</returns>
    public int CompareTo(SymbolName other) => string.CompareOrdinal(_value, other._value);

    /// <summary>
    /// 使用与文化无关的 Ordinal 比较判断当前实例与另一实例是否具有相同的值。
    /// 未初始化默认值彼此相等。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="SymbolName"/>。</param>
    /// <returns>若两实例均为默认值或底层字符串按 Ordinal 相等，则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool Equals(SymbolName other) => string.Equals(_value, other._value, StringComparison.Ordinal);

    /// <summary>
    /// 返回与当前实例 Ordinal 值相等性一致的哈希码；未初始化默认值返回 0。
    /// 不保证跨进程哈希值稳定。
    /// </summary>
    /// <returns>当前实例的哈希码。</returns>
    public override int GetHashCode() => _value is null ? 0 : StringComparer.Ordinal.GetHashCode(_value);

    /// <summary>
    /// 返回用于诊断的字符串表示；不作为持久化协议格式。
    /// </summary>
    /// <returns>有效实例返回原始合法字符串；未初始化默认值返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() => _value ?? SymbolRules.UninitializedDisplay;
}
