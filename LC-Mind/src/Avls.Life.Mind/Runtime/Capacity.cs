// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Runtime）
// 文件职责：维护可选认知工作的逻辑窗口配额和多角色轮转顺序。
//           不结算身体投入或真实货币，必要复核与保护由宿主独立保障。
// ============================================================================

namespace Avls.Life.Mind.Runtime;

/// <summary>记录一个角色在当前逻辑窗口中的可选计算额度。</summary>
/// <remarks>按值更新，同窗修订不重置既有费用。仅用于本地计算预算，不影响活动投入。</remarks>
/// <param name="Window">宿主递增的窗口编号，离线初始窗口为零。</param>
/// <param name="Revision">本窗口生效的版本号，更新时须为正且同窗递增。</param>
/// <param name="TurnLimit">该窗口可选问题次数的非负上限。</param>
/// <param name="CostLimit">该窗口可消耗的非负成本单位上限。</param>
/// <param name="Turns">已处理的可选问题次数，默认零。</param>
/// <param name="Spent">本窗已计入的非负成本，默认零。</param>
public sealed record Capacity(long Window, long Revision, int TurnLimit, long CostLimit,
    int Turns = 0, long Spent = 0)
{
    /// <summary>计算同时受名额和成本上限限制的可用量。</summary>
    /// <value>名额用尽或余额非正时为零，其他情况为剩余单位数。</value>
    public long Available => Turns >= TurnLimit ? 0 : Math.Max(0, CostLimit - Spent);

    /// <summary>使用宿主批准的较新窗口或修订更新上限。</summary>
    /// <remarks>同窗只能更换上限，下一窗口才清空累计使用量。</remarks>
    /// <param name="window">待生效的逻辑窗口编号。</param>
    /// <param name="revision">更新版本，必须为正且不能回退。</param>
    /// <param name="turns">新的可选问题次数上限，允许为零。</param>
    /// <param name="cost">新的可选计算成本上限，允许为零。</param>
    /// <returns>合法更新返回新快照，负额度、过时窗口或旧版本返回原记录。</returns>
    public Capacity Amend(long window, long revision, int turns, long cost)
    {
        // 1. 先验证版本与值，拒绝用重复通知刷新已扣预算。
        if (turns < 0 || cost < 0 || revision <= 0 || window < Window || window == Window && revision <= Revision)
            return this;
        // 2. 同窗保留已用量。若新上限低于已用量，剩余额度由读取端钳制为零。
        return window == Window
            ? this with { Revision = revision, TurnLimit = turns, CostLimit = cost }
            : new(window, revision, turns, cost);
    }

    /// <summary>记入一次可选问题的已核验费用。</summary>
    /// <remarks>即使成本为零也要消耗一个可用名额。</remarks>
    /// <param name="cost">非负的本题成本，不得大于当前余额。</param>
    /// <returns>次数和费用同时增加后的新记录。</returns>
    /// <exception cref="InvalidOperationException">费用为负、额度已经耗尽或费用超过余额。</exception>
    /// <exception cref="OverflowException">累计次数或成本无法用其声明类型表示。</exception>
    public Capacity Charge(long cost)
    {
        if (cost < 0 || Available == 0 || cost > Available)
            throw new InvalidOperationException("认知调用超出当前窗口的预算。");
        return this with { Turns = checked(Turns + 1), Spent = checked(Spent + cost) };
    }
}

/// <summary>在同一逻辑窗口的合格角色间轮转分配名额。</summary>
/// <remarks>单个宿主顺序调用，同一索引应稳定对应同一角色。仅决定分配次序，不负责执行。</remarks>
public sealed class FairShare
{
    // 下次从上一个获选角色的后继开始。无人入选时保留原轮转位置。
    private int _cursor;
    /// <summary>从上次轮转位置开始，至多扫描一轮申请列表。</summary>
    /// <remarks>每个符合资格的索引本轮至多入选一次，结果保留分配次序。</remarks>
    /// <param name="waiting">稳定顺序的当前申请资格，真值表示尚未过期且具备入场资格。</param>
    /// <param name="slots">本轮可分配的非负名额数。</param>
    /// <returns>入选索引组成的新数组。无人申请或名额为零时为空。</returns>
    /// <exception cref="ArgumentOutOfRangeException">名额数为负。</exception>
    public int[] Allocate(ReadOnlySpan<bool> waiting, int slots)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slots);
        // 1. 按可用名额和申请数的较小值分配结果空间，避免大额配置放大内存。
        var winners = new List<int>(Math.Min(slots, waiting.Length));
        for (int i = 0; i < waiting.Length && winners.Count < slots; i++)
        {
            int id = (_cursor + i) % waiting.Length;
            if (waiting[id]) winners.Add(id);
        }
        // 2. 只在有人获选时推进游标，使未获服务者有机会在下轮优先入场。
        if (winners.Count != 0) _cursor = (winners[^1] + 1) % waiting.Length;
        return winners.ToArray();
    }
}
