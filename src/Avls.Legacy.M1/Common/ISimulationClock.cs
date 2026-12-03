// ============================================================================
// 模块分层：Layer 0 - 微内核基础值对象与契约层 (Avls.Kernel.Common)
// 文件职责：定义模拟世界双时钟抽象接口 (ISimulationClock) 及实时/手动测试两套实现。
//           显式绑定目标世界时区（默认东八区 Asia/Shanghai），彻底隔离 Linux 宿主机
//           系统时区为 UTC 导致的昼夜颠倒问题，并支持 1:1 常态与 N 倍速压测无缝切换。
// ============================================================================

using System.Diagnostics;

namespace Avls.Kernel.Common;

/// <summary>
/// 定义微内核统一模拟时钟契约，为事件打标、持续进程槽（Span）脉冲与冷却计算提供唯一时间真值源。
/// </summary>
/// <remarks>
/// 所有内核子系统与业务插件严禁直接调用 <see cref="DateTime.Now"/> 或 <see cref="DateTimeOffset.UtcNow"/>
/// 判断生活时间，必须一律通过本接口读取模拟世界当前时间与单调流逝分钟数。
/// </remarks>
public interface ISimulationClock
{
    /// <summary>
    /// 获取模拟世界绑定的显式地理时区（默认东八区 <c>Asia/Shanghai</c>，即 UTC+08:00）。
    /// </summary>
    TimeZoneInfo WorldTimeZone { get; }

    /// <summary>
    /// 获取当前模拟时间流速倍率（生产默认值为 <c>1.0</c>，即模拟 1 秒等于现实 1 秒；倍速测试可设为 <c>60.0</c> 等）。
    /// </summary>
    double Scale { get; }

    /// <summary>
    /// 获取已对齐到 <see cref="WorldTimeZone"/> 的当前模拟世界精确时间点。
    /// </summary>
    DateTimeOffset Now { get; }
}

/// <summary>
/// 提供跨平台（Windows 与 Linux/Ubuntu）安全的时区解析辅助工具。
/// </summary>
public static class SimulationTimeZones
{
    /// <summary>
    /// 解析并返回默认东八区（<c>Asia/Shanghai</c> / <c>China Standard Time</c>）时区对象。
    /// </summary>
    /// <returns>兼容 IANA 与 Windows 注册表命名的东八区 <see cref="TimeZoneInfo"/>。</returns>
    public static TimeZoneInfo GetAsiaShanghai()
    {
        if (TimeZoneInfo.TryFindSystemTimeZoneById("Asia/Shanghai", out var ianaTz))
        {
            return ianaTz;
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById("China Standard Time", out var winTz))
        {
            return winTz;
        }

        return TimeZoneInfo.CreateCustomTimeZone("Asia/Shanghai", TimeSpan.FromHours(8), "China Standard Time", "CST");
    }
}

/// <summary>
/// 基于高精度单调硬件计时器（<see cref="Stopwatch"/>）驱动的生产级双时钟实现。
/// </summary>
/// <remarks>
/// 采用锚点平移公式：<c>T_sim(t) = SimAnchor + (MonoNow - MonoAnchor) * Scale</c>。
/// 动态修改 <see cref="Scale"/> 时会自动重锚定当前时刻，保证时间连续单调递增、绝不发生倒流跳变。
/// </remarks>
public sealed class SystemSimulationClock : ISimulationClock
{
    private readonly object _sync = new();
    private DateTimeOffset _simAnchor;
    private long _monoAnchorTimestamp;
    private double _scale;

    /// <inheritdoc />
    public TimeZoneInfo WorldTimeZone { get; }

    /// <inheritdoc />
    public double Scale
    {
        get
        {
            lock (_sync)
            {
                return _scale;
            }
        }
    }

    /// <inheritdoc />
    public DateTimeOffset Now
    {
        get
        {
            lock (_sync)
            {
                return ComputeNowUnsafe(Stopwatch.GetTimestamp());
            }
        }
    }

    /// <summary>
    /// 初始化 <see cref="SystemSimulationClock"/> 实例。
    /// </summary>
    /// <param name="initialSimTime">初始模拟世界锚点时间；若为 <see langword="null"/> 则取当前真实 UTC 时间转换至目标世界时区。</param>
    /// <param name="scale">初始时间流速倍率（必须大于 0，默认 <c>1.0</c>）。</param>
    /// <param name="worldTimeZone">目标世界时区；若为 <see langword="null"/> 默认采用东八区 <c>Asia/Shanghai</c>。</param>
    public SystemSimulationClock(
        DateTimeOffset? initialSimTime = null,
        double scale = 1.0,
        TimeZoneInfo? worldTimeZone = null)
    {
        if (scale <= 0 || double.IsNaN(scale) || double.IsInfinity(scale))
        {
            throw new ArgumentOutOfRangeException(nameof(scale), "时间流速倍率必须为有限正数。");
        }

        WorldTimeZone = worldTimeZone ?? SimulationTimeZones.GetAsiaShanghai();
        var anchor = initialSimTime ?? DateTimeOffset.UtcNow;
        _simAnchor = TimeZoneInfo.ConvertTime(anchor, WorldTimeZone);
        _monoAnchorTimestamp = Stopwatch.GetTimestamp();
        _scale = scale;
    }

    /// <summary>
    /// 平滑调整模拟时间流速倍率，同时重定时间锚点以确保切换瞬间模拟时间无跳变。
    /// </summary>
    /// <param name="newScale">新的时间流速倍率（必须为有限正数）。</param>
    public void SetScale(double newScale)
    {
        if (newScale <= 0 || double.IsNaN(newScale) || double.IsInfinity(newScale))
        {
            throw new ArgumentOutOfRangeException(nameof(newScale), "时间流速倍率必须为有限正数。");
        }

        lock (_sync)
        {
            var currentTimestamp = Stopwatch.GetTimestamp();
            _simAnchor = ComputeNowUnsafe(currentTimestamp);
            _monoAnchorTimestamp = currentTimestamp;
            _scale = newScale;
        }
    }

    private DateTimeOffset ComputeNowUnsafe(long currentMonoTimestamp)
    {
        var realElapsed = Stopwatch.GetElapsedTime(_monoAnchorTimestamp, currentMonoTimestamp);
        var simTicks = (long)Math.Round(realElapsed.Ticks * _scale);
        return _simAnchor.AddTicks(simTicks);
    }
}

/// <summary>
/// 面向确定性单元测试与离线恢复推演的可控手动模拟时钟。
/// </summary>
/// <remarks>
/// 除非显式调用 <see cref="Advance"/> 或 <see cref="SetNow"/>，否则其时间保持绝对静止，
/// 可在毫秒级无抖动测试跨越数小时乃至数天的持续进程（Span）与紧迫度冷却期逻辑。
/// </remarks>
public sealed class ManualSimulationClock : ISimulationClock
{
    private readonly object _sync = new();
    private DateTimeOffset _now;

    /// <inheritdoc />
    public TimeZoneInfo WorldTimeZone { get; }

    /// <inheritdoc />
    public double Scale { get; set; }

    /// <inheritdoc />
    public DateTimeOffset Now
    {
        get
        {
            lock (_sync)
            {
                return _now;
            }
        }
    }

    /// <summary>
    /// 初始化手动模拟时钟实例。
    /// </summary>
    /// <param name="initialSimTime">起始模拟时间点（将自动转换至 <paramref name="worldTimeZone"/>）。</param>
    /// <param name="worldTimeZone">目标世界时区，默认东八区。</param>
    /// <param name="scale">名义倍率标记，默认 <c>1.0</c>。</param>
    public ManualSimulationClock(
        DateTimeOffset initialSimTime,
        TimeZoneInfo? worldTimeZone = null,
        double scale = 1.0)
    {
        WorldTimeZone = worldTimeZone ?? SimulationTimeZones.GetAsiaShanghai();
        _now = TimeZoneInfo.ConvertTime(initialSimTime, WorldTimeZone);
        Scale = scale;
    }

    /// <summary>
    /// 将模拟时钟向前推进指定的时间跨度（严禁传入负时间跨度导致时光倒流）。
    /// </summary>
    /// <param name="delta">要向前推进的正向时间增量。</param>
    /// <returns>推进完成后的最新模拟时间点。</returns>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="delta"/> 小于零时抛出。</exception>
    public DateTimeOffset Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delta), "模拟时钟严禁向过去倒退。");
        }

        lock (_sync)
        {
            _now = _now.Add(delta);
            return _now;
        }
    }

    /// <summary>
    /// 将模拟时钟直接拨至不早于当前时刻的新时间点（常用于长休眠时间胶囊对齐）。
    /// </summary>
    /// <param name="targetTime">目标模拟时间点。</param>
    public void SetNow(DateTimeOffset targetTime)
    {
        var aligned = TimeZoneInfo.ConvertTime(targetTime, WorldTimeZone);
        lock (_sync)
        {
            if (aligned < _now)
            {
                throw new ArgumentOutOfRangeException(nameof(targetTime), "目标时间早于当前模拟时刻，违反单调性约束。");
            }
            _now = aligned;
        }
    }
}
