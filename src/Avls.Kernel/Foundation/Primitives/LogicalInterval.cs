// ============================================================================
// 模块分层：K0 - Foundation.Primitives（Avls.Kernel.Foundation.Primitives）
// 文件职责：定义正长度半开逻辑时间区间 LogicalInterval（[Start, End)）及无溢出跨度计算辅助。
//           本文件不触发演化回调，也不管理边界预测。
// ============================================================================

using System.Text.Json.Serialization;

namespace Avls.Kernel.Foundation.Primitives;

/// <summary>
/// 表示正长度的半开逻辑时间区间 <c>[Start, End)</c>。
/// </summary>
/// <remarks>
/// <para>
/// 区间必须满足 <c>End &gt; Start</c>，因此 <see cref="Duration"/> 严格大于 <see cref="TimeSpan.Zero"/>。
/// 零长度操作（<c>Execute</c>、<c>Schedule</c>、<c>Cancel</c> 或已达目标的 <c>AdvanceTo</c>）不构造该区间，也不触发区间演化回调。
/// </para>
/// </remarks>
public readonly record struct LogicalInterval
{
    /// <summary>
    /// 使用指定的起止逻辑时刻构造半开正时间区间 <c>[start, end)</c>。
    /// </summary>
    /// <param name="start">区间起始时刻（包含）。</param>
    /// <param name="end">区间结束时刻（不包含），必须严格晚于 <paramref name="start"/>。</param>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="end"/> 小于或等于 <paramref name="start"/> 时抛出。</exception>
    /// <exception cref="OverflowException">当起止刻度差超出 <see cref="TimeSpan"/> 可表示范围时抛出。</exception>
    [JsonConstructor]
    public LogicalInterval(LogicalInstant start, LogicalInstant end)
    {
        if (end <= start)
        {
            throw new ArgumentOutOfRangeException(
                nameof(end),
                end,
                $"LogicalInterval end ({end}) must be strictly greater than start ({start}).");
        }

        Duration = end - start;
        Start = start;
        End = end;
    }

    /// <summary>
    /// 获取区间起始逻辑时刻（包含）。
    /// </summary>
    public LogicalInstant Start { get; }

    /// <summary>
    /// 获取区间结束逻辑时刻（不包含）。
    /// </summary>
    public LogicalInstant End { get; }

    /// <summary>
    /// 获取区间持续时长，恒大于 <see cref="TimeSpan.Zero"/>。
    /// </summary>
    public TimeSpan Duration { get; }

    /// <summary>
    /// 判断指定逻辑时刻是否落在当前半开区间 <c>[Start, End)</c> 内。
    /// </summary>
    /// <param name="instant">待判断的逻辑时刻。</param>
    /// <returns>若 <c>instant &gt;= Start &amp;&amp; instant &lt; End</c> 则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool Contains(LogicalInstant instant) => instant >= Start && instant < End;

    /// <summary>
    /// 使用 <see cref="Int128"/> 算术安全计算从 <paramref name="start"/> 到 <paramref name="end"/> 的非负时间跨度，
    /// 避免在极端刻度范围下发生有符号 64 位减法溢出。
    /// </summary>
    /// <param name="start">起始逻辑时刻。</param>
    /// <param name="end">目标逻辑时刻。</param>
    /// <param name="span">当计算成功时输出非负时间间隔；失败时输出 <see cref="TimeSpan.Zero"/>。</param>
    /// <param name="error">当计算失败时输出诊断错误说明；成功时为空字符串。</param>
    /// <returns>若 <paramref name="end"/> 不早于 <paramref name="start"/> 且跨度未超出 <see cref="TimeSpan.MaxValue"/> 则返回 <see langword="true"/>。</returns>
    public static bool TryComputeNonNegativeSpan(
        LogicalInstant start,
        LogicalInstant end,
        out TimeSpan span,
        out string error)
    {
        // 1. 使用 128 位整数执行差值计算，确保极端正负刻度跨度不会先发生 long 溢出回绕。
        var delta = (Int128)end.Ticks - (Int128)start.Ticks;
        if (delta < 0)
        {
            span = default;
            error = $"Target instant ({end}) must not be earlier than current instant ({start}).";
            return false;
        }

        if (delta > TimeSpan.MaxValue.Ticks)
        {
            span = default;
            error = $"Logical span between {start} and {end} exceeds TimeSpan.MaxValue.";
            return false;
        }

        span = TimeSpan.FromTicks((long)delta);
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// 返回用于诊断的半开区间文本表示。
    /// </summary>
    /// <returns>格式为 <c>[Start, End)</c> 的字符串。</returns>
    public override string ToString() => $"[{Start}, {End})";
}
