// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：纯函数试算完整向量，确定性排序、手部互斥和次选模式均不依赖业务回调。
// ============================================================================

namespace Avls.Life.Activity;

/// <summary>一项已经过滤委托与业务资格的需求，原有参与者和临时请求共享排序。</summary>
internal sealed record Demand(long Id, string Provider, string Session, int Priority, Mode[] Modes,
    Mode? Current, Grant? Previous, bool MayInterrupt);

/// <summary>试算结果中未获最低向量的需求零占用，调用方负责持久化变化。</summary>
internal sealed record Distribution(Allocation[] Granted, Dictionary<long, string> Blocked);

/// <summary>确定性两轮贪心。仅分配资源，不积分业务产出或修改任何插件状态。</summary>
internal static class Allocator
{
    /// <summary>稳定顺序保护不能中断的会话。无抢占许可的新动作只能争用剩余资源。</summary>
    internal static Distribution Solve(Capacity capacity, IEnumerable<Demand> demands)
    {
        if (capacity.Points < 0) throw new InvalidOperationException("容量不能为负。");
        int points = capacity.Points;
        bool left = capacity.Left, right = capacity.Right;
        List<(Demand Owner, Mode Mode, bool Left, bool Right)> selected = [];
        Dictionary<long, string> blocked = [];
        // 1. 身份序号就是首次接纳顺序，重复枚举或目录顺序变化不影响裁决。
        var sorted = demands.OrderBy(d => d.Current is { Interruptible: false } ? 0 :
                d.Current is not null || d.MayInterrupt ? 1 : 2)
            .ThenByDescending(d => d.Priority).ThenByDescending(d => d.Current is not null).ThenBy(d => d.Id).ToArray();
        // 刚从临时投入转正的高优先级会话也受原授权限制。保留尚未处理的合法最低向量，
        // 避免在下一轮从右手换到左手或升级模式时抢掉别人。硬降容不足以保留时按优先级裁决。
        bool Valid(Demand d) => d.Current is { } mode && d.Modes.Contains(mode) && Meets(capacity, mode) &&
            d.Previous is { } g && (!g.Left || capacity.Left) && (!g.Right || capacity.Right);
        var protectedRows = sorted.Where(Valid).ToArray();
        long pending = protectedRows.Sum(d => (long)d.Current!.Minimum);
        bool enough = pending <= points;
        long? reservedLeft = protectedRows.FirstOrDefault(d => d.Previous!.Left)?.Id;
        long? reservedRight = protectedRows.FirstOrDefault(d => d.Previous!.Right)?.Id;
        foreach (var demand in sorted)
        {
            if (reservedLeft == demand.Id) reservedLeft = null;
            if (reservedRight == demand.Id) reservedRight = null;
            if (Valid(demand)) pending -= demand.Current!.Minimum;
            bool protect = enough && !demand.MayInterrupt;
            bool canLeft = left && (!protect || reservedLeft is null);
            bool canRight = right && (!protect || reservedRight is null);
            int count = selected.Count;
            string reason = "HardCondition";
            foreach (var mode in demand.Modes)
            {
                if (!Meets(capacity, mode)) continue;
                if (points < mode.Minimum || protect && points - pending < mode.Minimum)
                {
                    if (reason == "HardCondition") reason = "Cognition";
                    continue;
                }
                bool useLeft = mode.Hands is Hands.Both or Hands.Left || mode.Hands == Hands.Either && canLeft;
                bool useRight = mode.Hands is Hands.Both or Hands.Right || mode.Hands == Hands.Either && !canLeft;
                // 2. 全部门槛通过才扣除最低值，缺手不提前占用认知。
                if (useLeft && !canLeft || useRight && !canRight)
                {
                    reason = "Hands";
                    continue;
                }
                points -= mode.Minimum;
                if (points < pending) enough = false;
                left &= !useLeft;
                right &= !useRight;
                selected.Add((demand, mode, useLeft, useRight));
                break;
            }
            if (selected.Count == count) blocked.Add(demand.Id, reason);
        }
        // 3. 再按原顺序补量，避免理想投入挤掉其他需求的最低保障。
        List<Allocation> grants = [];
        foreach (var (owner, mode, l, r) in selected)
        {
            int extra = Math.Min(points, mode.Ideal - mode.Minimum);
            points -= extra;
            grants.Add(new(owner.Id, owner.Provider, new(owner.Session, mode.Name, mode.Minimum + extra, l, r, 0)));
        }
        return new([.. grants.OrderBy(x => x.Id)], blocked);
    }

    internal static bool Meets(Capacity capacity, Mode mode) =>
        (!mode.Awake || capacity.Awake) && (!mode.Swallow || capacity.Swallow) && (!mode.Screen || capacity.Screen);
}
