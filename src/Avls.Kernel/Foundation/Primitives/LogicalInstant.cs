// ============================================================================
// 模块分层：K0 - Foundation.Primitives（Avls.Kernel.Foundation.Primitives）
// 文件职责：定义不可变逻辑时刻坐标 LogicalInstant（100ns 有符号刻度），提供显式
//           checked 算术与关系比较，不包含时钟源、日历映射或时间轴身份管理。
// ============================================================================

using System.Globalization;
using System.Text.Json.Serialization;

namespace Avls.Kernel.Foundation.Primitives;

/// <summary>
/// 表示逻辑时间轴上的坐标值对象，单位固定为 100 纳秒（与 <see cref="TimeSpan.Ticks"/> 一致）。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="LogicalInstant"/> 不是 UTC 时间戳，也不是时钟服务；不规定采样步长、日历映射或真实时间流速。
/// 仅在同一运行时实例的逻辑时间轴内比较与求差才有实际意义。
/// </para>
/// <para>
/// 允许 <see cref="long.MinValue"/> 至 <see cref="long.MaxValue"/> 的全部有符号刻度，
/// <c>default(LogicalInstant)</c> 与 <see cref="Zero"/> 等价。负坐标仅表示相对于原点的位置。
/// </para>
/// <para>
/// 所有加减与求差运算均在内部显式使用 <c>checked</c> 语义，不受调用方 <c>unchecked</c> 上下文影响；
/// 越界时抛出 <see cref="OverflowException"/>，不截断、不饱和、不回绕。
/// </para>
/// </remarks>
public readonly record struct LogicalInstant : IComparable<LogicalInstant>
{
    /// <summary>
    /// 使用指定的有符号 100 纳秒刻度构造 <see cref="LogicalInstant"/>。
    /// </summary>
    /// <param name="ticks">相对于逻辑时间轴原点的刻度值，允许全部 <see cref="long"/> 范围。</param>
    [JsonConstructor]
    public LogicalInstant(long ticks)
    {
        Ticks = ticks;
    }

    /// <summary>
    /// 获取以 100 纳秒为单位的有符号刻度值。
    /// </summary>
    public long Ticks { get; }

    /// <summary>
    /// 获取刻度为 0 的逻辑时间原点，与 <c>default(LogicalInstant)</c> 等价。
    /// </summary>
    public static LogicalInstant Zero => default;

    /// <summary>
    /// 按整数刻度顺序比较当前实例与另一实例，不通过相减实现以避免溢出。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="LogicalInstant"/>。</param>
    /// <returns>小于 0 表示当前实例早于 <paramref name="other"/>，0 表示相等，大于 0 表示晚于。</returns>
    public int CompareTo(LogicalInstant other) => Ticks.CompareTo(other.Ticks);

    /// <summary>
    /// 判断当前实例与另一实例的刻度值是否相等。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="LogicalInstant"/>。</param>
    /// <returns>若刻度相等则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool Equals(LogicalInstant other) => Ticks == other.Ticks;

    /// <summary>
    /// 返回基于底层整数刻度的哈希码。
    /// </summary>
    /// <returns>当前实例的哈希码。</returns>
    public override int GetHashCode() => Ticks.GetHashCode();

    /// <summary>
    /// 将逻辑时刻平移指定的时间间隔。
    /// </summary>
    /// <param name="instant">起始逻辑时刻。</param>
    /// <param name="duration">待累加的时间间隔（可为正、负或零）。</param>
    /// <returns>平移后的逻辑时刻。</returns>
    /// <exception cref="OverflowException">当结果超出 <see cref="long"/> 可表示范围时抛出。</exception>
    public static LogicalInstant operator +(LogicalInstant instant, TimeSpan duration) =>
        new(checked(instant.Ticks + duration.Ticks));

    /// <summary>
    /// 将逻辑时刻减去指定的时间间隔。直接执行 <c>checked</c> 减法，不先对 <paramref name="duration"/> 取负，
    /// 因此如 <c>new LogicalInstant(long.MinValue) - TimeSpan.MinValue</c> 等合法运算可正常返回。
    /// </summary>
    /// <param name="instant">起始逻辑时刻。</param>
    /// <param name="duration">待减去的时间间隔（可为正、负或零）。</param>
    /// <returns>相减后的逻辑时刻。</returns>
    /// <exception cref="OverflowException">当结果超出 <see cref="long"/> 可表示范围时抛出。</exception>
    public static LogicalInstant operator -(LogicalInstant instant, TimeSpan duration) =>
        new(checked(instant.Ticks - duration.Ticks));

    /// <summary>
    /// 计算两个逻辑时刻的有符号时间差（<paramref name="left"/> 减去 <paramref name="right"/>）。
    /// </summary>
    /// <param name="left">被减逻辑时刻。</param>
    /// <param name="right">减数逻辑时刻。</param>
    /// <returns>两个逻辑时刻之间的时间差，允许负值。</returns>
    /// <exception cref="OverflowException">当刻度差值超出 <see cref="long"/> 可表示范围时抛出。</exception>
    public static TimeSpan operator -(LogicalInstant left, LogicalInstant right) =>
        TimeSpan.FromTicks(checked(left.Ticks - right.Ticks));

    /// <summary>
    /// 判断 <paramref name="left"/> 是否严格小于 <paramref name="right"/>。
    /// </summary>
    /// <param name="left">左侧逻辑时刻。</param>
    /// <param name="right">右侧逻辑时刻。</param>
    /// <returns>若 <paramref name="left"/> 刻度小于 <paramref name="right"/> 刻度则返回 <see langword="true"/>。</returns>
    public static bool operator <(LogicalInstant left, LogicalInstant right) => left.Ticks < right.Ticks;

    /// <summary>
    /// 判断 <paramref name="left"/> 是否小于或等于 <paramref name="right"/>。
    /// </summary>
    /// <param name="left">左侧逻辑时刻。</param>
    /// <param name="right">右侧逻辑时刻。</param>
    /// <returns>若 <paramref name="left"/> 刻度小于或等于 <paramref name="right"/> 刻度则返回 <see langword="true"/>。</returns>
    public static bool operator <=(LogicalInstant left, LogicalInstant right) => left.Ticks <= right.Ticks;

    /// <summary>
    /// 判断 <paramref name="left"/> 是否严格大于 <paramref name="right"/>。
    /// </summary>
    /// <param name="left">左侧逻辑时刻。</param>
    /// <param name="right">右侧逻辑时刻。</param>
    /// <returns>若 <paramref name="left"/> 刻度大于 <paramref name="right"/> 刻度则返回 <see langword="true"/>。</returns>
    public static bool operator >(LogicalInstant left, LogicalInstant right) => left.Ticks > right.Ticks;

    /// <summary>
    /// 判断 <paramref name="left"/> 是否大于或等于 <paramref name="right"/>。
    /// </summary>
    /// <param name="left">左侧逻辑时刻。</param>
    /// <param name="right">右侧逻辑时刻。</param>
    /// <returns>若 <paramref name="left"/> 刻度大于或等于 <paramref name="right"/> 刻度则返回 <see langword="true"/>。</returns>
    public static bool operator >=(LogicalInstant left, LogicalInstant right) => left.Ticks >= right.Ticks;

    /// <summary>
    /// 返回与文化无关的十进制整数刻度字符串（不附加日期、时区或单位后缀），仅用于诊断。
    /// </summary>
    /// <returns><see cref="CultureInfo.InvariantCulture"/> 格式化的刻度十进制文本。</returns>
    public override string ToString() => Ticks.ToString(CultureInfo.InvariantCulture);
}
