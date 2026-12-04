// ============================================================================
// 模块分层：Layer 1 - Scheduling（Avls.Kernel.Scheduling）
// 文件职责：定义严格正时长的半开逻辑时间区间 LogicalInterval，以及无副作用、
//           防溢出的非负时间差计算辅助方法，用于区间演化与推进边界校验。
// ============================================================================

using System.Globalization;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;

namespace Avls.Kernel.Scheduling;

/// <summary>
/// 表示逻辑时间轴上严格正时长的半开区间 <c>[Start, End)</c>。
/// </summary>
/// <remarks>
/// <para>
/// 所有通过显式构造器创建的 <see cref="LogicalInterval"/> 均保证 <c>End &gt; Start</c>，
/// 且时长 <see cref="Duration"/> 严格为正、可由 <see cref="TimeSpan"/> 无溢出精确表示（基于 <c>checked</c> 差值）。
/// </para>
/// <para>
/// 注意：<c>default(LogicalInterval)</c> 的起止坐标均为 <see cref="LogicalInstant.Zero"/>、时长为 <see cref="TimeSpan.Zero"/>，
/// 不构成有效的正时长演化区间，内核调度器仅向区间演化处理器传递经显式构造的有效区间。
/// </para>
/// </remarks>
[KernelProvenImmutable]
public readonly record struct LogicalInterval
{
    /// <summary>
    /// 使用指定的起始与结束逻辑时刻构造严格正时长的半开区间 <c>[start, end)</c>。
    /// </summary>
    /// <param name="start">区间起始逻辑时刻（包含）。</param>
    /// <param name="end">区间结束逻辑时刻（不包含），必须严格晚于 <paramref name="start"/>。</param>
    /// <exception cref="ArgumentException">当 <paramref name="end"/> 小于或等于 <paramref name="start"/> 时抛出。</exception>
    /// <exception cref="OverflowException">当 <paramref name="end"/> 与 <paramref name="start"/> 的刻度差超出 <see cref="TimeSpan.MaxValue"/> 时抛出。</exception>
    public LogicalInterval(LogicalInstant start, LogicalInstant end)
    {
        if (end <= start)
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"LogicalInterval requires end ({end}) to be strictly greater than start ({start})."),
                nameof(end));
        }

        // 委托 LogicalInstant.operator - 执行显式 checked 减法；若差值超过 long.MaxValue 刻度则直接抛出 OverflowException。
        Duration = end - start;
        Start = start;
        End = end;
    }

    /// <summary>
    /// 获取区间的起始逻辑时刻（包含）。
    /// </summary>
    public LogicalInstant Start { get; }

    /// <summary>
    /// 获取区间的结束逻辑时刻（不包含）。
    /// </summary>
    public LogicalInstant End { get; }

    /// <summary>
    /// 获取区间对应的精确时间长度（<c>End - Start</c>）；有效实例严格大于 <see cref="TimeSpan.Zero"/>。
    /// </summary>
    public TimeSpan Duration { get; }

    /// <summary>
    /// 在不抛出异常且不修改任何状态的前提下，尝试计算从 <paramref name="start"/> 到 <paramref name="end"/> 的非负时间差。
    /// </summary>
    /// <param name="start">起始逻辑时刻。</param>
    /// <param name="end">目标逻辑时刻。</param>
    /// <param name="span">计算成功时输出非负时间差；失败时输出 <see cref="TimeSpan.Zero"/>。</param>
    /// <param name="error">计算失败时输出与文化无关的诊断说明；成功时输出空字符串。</param>
    /// <returns>若 <paramref name="end"/> 大于等于 <paramref name="start"/> 且刻度差未超过 <see cref="TimeSpan.MaxValue"/> 则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public static bool TryComputeNonNegativeSpan(
        LogicalInstant start,
        LogicalInstant end,
        out TimeSpan span,
        out string error)
    {
        if (end < start)
        {
            span = TimeSpan.Zero;
            error = string.Create(
                CultureInfo.InvariantCulture,
                $"Target instant {end} precedes start instant {start}.");
            return false;
        }

        // 在 Int128 宽整数域中求差，避免 Int64 减法在跨正负极端刻度（如 long.MinValue 至 0）时溢出或依赖异常控制流。
        var diff = (Int128)end.Ticks - (Int128)start.Ticks;
        if (diff > long.MaxValue)
        {
            span = TimeSpan.Zero;
            error = string.Create(
                CultureInfo.InvariantCulture,
                $"Logical time span from {start} to {end} ({diff} ticks) exceeds TimeSpan.MaxValue ({long.MaxValue} ticks).");
            return false;
        }

        span = TimeSpan.FromTicks((long)diff);
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// 返回与文化无关的半开区间诊断文本，格式为 <c>[Start, End) (Duration.Ticks ticks)</c>。
    /// </summary>
    /// <returns>格式化后的区间诊断字符串。</returns>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"[{Start}, {End}) ({Duration.Ticks} ticks)");
}
