// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Perception）
// 文件职责：在来源侧合并可折叠的连续读数，保留窗口极值和双向越界次数。
//           需要逐条保序的事件由来源单独交付，不进入此摘要。
// ============================================================================

namespace Avls.Life.Mind.Perception;

/// <summary>以固定大小记录同一授权域、对象和代次的连续读数。</summary>
/// <remarks>来源只能在已收到样本后更新窗口。摘要不包含逐条时序信息，独立脉冲须另行交付。</remarks>
/// <param name="First">窗口第一个样本，保留起始方向。</param>
/// <param name="Last">最近读数，也是下一次边沿的比较基准。</param>
/// <param name="Minimum">窗口内观测的最低值。</param>
/// <param name="Peak">窗口内观测的最高值，防止回落抹去高位。</param>
/// <param name="Count">包含首个读数在内的样本数，初始化后为正。</param>
/// <param name="Up">由阈值下方进入高位的次数。</param>
/// <param name="Down">从高位降至阈值以下的次数。</param>
/// <param name="Threshold">整个窗口固定的分界值，相等归为高位。</param>
public readonly record struct SignalWindow(
    int First, int Last, int Minimum, int Peak, int Count, int Up, int Down, int Threshold)
{
    /// <summary>用首个读数建立边沿比较基准。</summary>
    /// <param name="value">首个样本，与分界值使用同一量纲。</param>
    /// <param name="threshold">固定阈值，后续读数达到此值即视为高位。</param>
    /// <returns>计数为 1、上下穿次数均为 0 的新窗口。</returns>
    public static SignalWindow Start(int value, int threshold) =>
        new(value, value, value, value, 1, 0, 0, threshold);

    /// <summary>按到达顺序合并一个样本，保留极值和越界次数。</summary>
    /// <remarks>按值返回新窗口，不改动已交付快照。</remarks>
    /// <param name="value">与本窗口来自同一对象和通道的后续读数。</param>
    /// <returns>计数加一的更新结果。</returns>
    /// <exception cref="InvalidOperationException">使用未初始化或非正计数的窗口。</exception>
    /// <exception cref="OverflowException">样本数已达整数上限。</exception>
    public SignalWindow Add(int value)
    {
        if (Count <= 0) throw new InvalidOperationException("请用 Start 初始化观测窗口。");
        return this with
        {
            Count = checked(Count + 1),
            Last = value,
            Minimum = Math.Min(Minimum, value),
            Peak = Math.Max(Peak, value),
            Up = Last < Threshold && value >= Threshold ? Up + 1 : Up,
            Down = Last >= Threshold && value < Threshold ? Down + 1 : Down
        };
    }
}
