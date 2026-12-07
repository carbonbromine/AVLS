// ============================================================================
// 模块分层：K0 - Foundation.Primitives（Avls.Kernel.Foundation.Primitives）
// 文件职责：定义不可变非负整数提交版本值对象 Revision，不包含递增算术、全局计数器
//           或作用域归属语义。
// ============================================================================

using System.Globalization;
using System.Text.Json.Serialization;

namespace Avls.Kernel.Foundation.Primitives;

/// <summary>
/// 表示非负整数提交版本的值对象（有效范围为 <c>0</c> 至 <see cref="long.MaxValue"/>）。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Revision"/> 仅表达纯非负版本数值，不提供递增运算符或 <c>Next()</c> 方法，
/// 也不维护全局版本计数器；版本分配、递增策略与所属作用域由提交根管理负责。
/// </para>
/// <para>
/// <c>default(Revision)</c> 与 <see cref="Zero"/> 等价，不存在未初始化的特殊负值。
/// </para>
/// </remarks>
public readonly record struct Revision : IComparable<Revision>
{
    /// <summary>
    /// 使用指定的非负整数构造 <see cref="Revision"/>。
    /// </summary>
    /// <param name="value">非负版本号，范围为 <c>0</c> 至 <see cref="long.MaxValue"/>（含两端）。</param>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="value"/> 小于 0 时抛出。</exception>
    [JsonConstructor]
    public Revision(long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        Value = value;
    }

    /// <summary>
    /// 获取非负整数版本号。
    /// </summary>
    public long Value { get; }

    /// <summary>
    /// 获取版本号 0，与 <c>default(Revision)</c> 等价。
    /// </summary>
    public static Revision Zero => default;

    /// <summary>
    /// 按整数大小顺序比较当前实例与另一实例，不通过相减实现以避免溢出。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="Revision"/>。</param>
    /// <returns>小于 0 表示当前实例较小，0 表示相等，大于 0 表示当前实例较大。</returns>
    public int CompareTo(Revision other) => Value.CompareTo(other.Value);

    /// <summary>
    /// 判断当前实例与另一实例的版本数值是否相等。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="Revision"/>。</param>
    /// <returns>若数值相等则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool Equals(Revision other) => Value == other.Value;

    /// <summary>
    /// 返回基于底层整数值的哈希码。
    /// </summary>
    /// <returns>当前实例的哈希码。</returns>
    public override int GetHashCode() => Value.GetHashCode();

    /// <summary>
    /// 判断 <paramref name="left"/> 是否严格小于 <paramref name="right"/>。
    /// </summary>
    /// <param name="left">左侧版本号。</param>
    /// <param name="right">右侧版本号。</param>
    /// <returns>若 <paramref name="left"/> 数值小于 <paramref name="right"/> 数值则返回 <see langword="true"/>。</returns>
    public static bool operator <(Revision left, Revision right) => left.Value < right.Value;

    /// <summary>
    /// 判断 <paramref name="left"/> 是否小于或等于 <paramref name="right"/>。
    /// </summary>
    /// <param name="left">左侧版本号。</param>
    /// <param name="right">右侧版本号。</param>
    /// <returns>若 <paramref name="left"/> 数值小于或等于 <paramref name="right"/> 数值则返回 <see langword="true"/>。</returns>
    public static bool operator <=(Revision left, Revision right) => left.Value <= right.Value;

    /// <summary>
    /// 判断 <paramref name="left"/> 是否严格大于 <paramref name="right"/>。
    /// </summary>
    /// <param name="left">左侧版本号。</param>
    /// <param name="right">右侧版本号。</param>
    /// <returns>若 <paramref name="left"/> 数值大于 <paramref name="right"/> 数值则返回 <see langword="true"/>。</returns>
    public static bool operator >(Revision left, Revision right) => left.Value > right.Value;

    /// <summary>
    /// 判断 <paramref name="left"/> 是否大于或等于 <paramref name="right"/>。
    /// </summary>
    /// <param name="left">左侧版本号。</param>
    /// <param name="right">右侧版本号。</param>
    /// <returns>若 <paramref name="left"/> 数值大于或等于 <paramref name="right"/> 数值则返回 <see langword="true"/>。</returns>
    public static bool operator >=(Revision left, Revision right) => left.Value >= right.Value;

    /// <summary>
    /// 返回与文化无关的十进制整数字符串，仅用于诊断。
    /// </summary>
    /// <returns><see cref="CultureInfo.InvariantCulture"/> 格式化的十进制版本号文本。</returns>
    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}
