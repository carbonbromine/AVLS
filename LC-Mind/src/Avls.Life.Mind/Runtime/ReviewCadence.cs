// ============================================================================
// 模块分层：Domain / Mind 普通回顾排期
// 文件职责：在宿主允许的逻辑时间范围内分散普通回顾，不读取角色状态或推进时钟。
// ============================================================================

namespace Avls.Life.Mind.Runtime;

/// <summary>为一个角色分配稳定的普通回顾时段。无计时器、积压队列或全局计数。</summary>
/// <remarks>仅对宿主选择的可延后复查使用。进入框架时单位为模拟刻度，宿主分散周期输入时也可统一使用帧号。</remarks>
public sealed class ReviewCadence
{
    private readonly long _cycle;
    private readonly long _phase;

    /// <summary>将连续角色序号均匀分配到一个周期内的多个时段。</summary>
    /// <param name="cycle">正周期长度，单位与调用者传入的时刻相同。</param>
    /// <param name="slots">时段数，至少一个且不多于周期长度。</param>
    /// <param name="ordinal">稳定的非负角色序号，由宿主提供，不能来自外部投递。</param>
    /// <exception cref="ArgumentOutOfRangeException">周期、时段数或角色序号无效。</exception>
    public ReviewCadence(long cycle, int slots, int ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cycle);
        if (slots < 1 || slots > cycle) throw new ArgumentOutOfRangeException(nameof(slots));
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        _cycle = cycle;
        // 与按帧轮换的 (frame + ordinal) % slots 相同。宽整数避免大周期乘法溢出。
        int slot = (slots - ordinal % slots) % slots;
        _phase = (long)((Int128)cycle * slot / slots);
    }

    /// <summary>检查指定离散时刻是否属于本角色的周期起点，适于固定帧率的可选输入。</summary>
    /// <param name="instant">非负的逻辑刻度或帧号。</param>
    /// <returns>本角色轮到本期回顾时为真。</returns>
    public bool IsDue(long instant) => instant >= 0 && instant % _cycle == _phase;

    /// <summary>选取最早可用的时段。若该时段会越界，保留原定时刻。</summary>
    /// <param name="earliest">原有规则确定的非负最早时刻。</param>
    /// <param name="latest">不损失原条件的最迟时刻，包含此刻。</param>
    /// <returns>在闭区间内的实际回顾时刻，永不早于原定时刻。</returns>
    /// <exception cref="ArgumentOutOfRangeException">原时刻为负或时间区间为空。</exception>
    public long Align(long earliest, long latest)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(earliest);
        ArgumentOutOfRangeException.ThrowIfLessThan(latest, earliest);
        long delta = _phase - earliest % _cycle;
        if (delta < 0) delta += _cycle;
        return delta <= latest - earliest ? earliest + delta : earliest;
    }
}
