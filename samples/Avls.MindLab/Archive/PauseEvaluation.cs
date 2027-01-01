// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：比较现在做完、放弃和保留进度的未来价值。这里只估计，不发布业务或角色决定。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 中途离开不改变工作量。本人越久没有接触原来的思路，主观上越难立即恢复专注。
    private static int Reentry(ResumptionPolicy policy, long away)
    {
        long interval = policy.RemindMinutes * TimeSpan.TicksPerMinute;
        return policy.ReentryCost + (int)((Int128)policy.ReentryCost * away / ((Int128)away + interval));
    }

    private PauseOption? ConsiderPause(PluginReadContext ctx, Engagement active, ActionPulse pulse,
        Prospect current, Opportunity? best, ReflectionMoment? reflection, Grounding? otherItem = null)
    {
        if (_profile.Engagement?.Resumption is not { } policy || !pulse.CanInterrupt ||
            !pulse.Engaged || pulse.Passive || pulse.FinishBy is not { } by || pulse.SessionVersion is not > 0 ||
            pulse.Effective is not > 0 || current.Effort is not > 0 ||
            pulse.Expected - pulse.Effective != current.Effort || ctx.States.Get(_pause).Pending.Length >= HoldCapacity ||
            !IsCurrent(ctx, active.Item) || by > active.Item.Until) return null;

        // 只把业务方的确定期限与真实投放结合。连下一次表态都等不到时不给出虚假的暂停选项。
        long now = ctx.Now.Ticks;
        long latest = by - current.Effort.Value;
        long ready = End(now, _rhythm.MinimumPause.Ticks);
        if (latest < ready) return null;
        long interval = policy.RemindMinutes * TimeSpan.TicksPerMinute;
        long? other = Budget(best?.Other.Effort, reflection);
        long back = End(End(ready, other ?? interval), _rhythm.MinimumPause.Ticks);
        long spare = Math.Max(0, latest - back);
        long buffer = policy.BufferSeconds * TimeSpan.TicksPerSecond;
        // 主观把握反映时间余量，不是统计校准的成功率。承诺只覆盖原会话，仍可能遇到新情况。
        int confidence = (int)((Int128)spare * (other is null ? 50 : 100) / ((Int128)spare + buffer));
        bool exclusive = otherItem is not null && active.Item.Source == otherItem.Source &&
            active.Item.Topic == otherItem.Topic && _lanes.Any(l => l.Port.RetainsSlot &&
                l.Port.Source == active.Item.Source && l.Port.Topic == active.Item.Topic);
        if (exclusive) confidence = 0;
        int kept = Math.Max(0, current.Net) * confidence / 100;
        int cost = Reentry(policy, back - now);
        int? advantage = exclusive ? null : best?.Advantage + kept - cost;
        return new(by, latest, confidence, kept, cost, advantage,
            advantage > _profile.Engagement.Margin && advantage > best?.Advantage) { Exclusive = exclusive };
    }

    private static string PauseWords(PauseOption pause, long now)
    {
        string urgency = pause.Exclusive ? "但要改做刚想到的那件事，得先放弃这份进度。" :
            pause.Confidence == 0 ? "如果先去做别的，很可能赶不上回来做完。" :
            pause.Confidence < 50 ? "中途有耽搁就不一定来得及。" : "我估计还有一点周转余地。";
        return $"我可以暂时搁下，保留已经做的部分。即便回来后能一直专心，最晚也要在{Duration(pause.LatestStart - now)}内接着做。" +
            urgency + "重新收心也费劲。直接放弃就会丢掉进度。";
    }

    private static string Duration(long ticks) => ticks switch
    {
        < TimeSpan.TicksPerSecond => "不到一秒",
        < TimeSpan.TicksPerMinute => FormattableString.Invariant($"约{ticks / (decimal)TimeSpan.TicksPerSecond:0.#}秒"),
        _ => FormattableString.Invariant($"约{ticks / (decimal)TimeSpan.TicksPerMinute:0.#}分钟")
    };

    // 返回原任务的成本只按剩余投入和重新收心计算。原来对完整任务的报价、收益样本保持原义。
    private ActionValue CostOfReturning(Criterion criterion, ActionValue full, ResumptionView view, long now,
        ReflectionMoment? reflection)
    {
        int cost = EffortCost(criterion, Budget(view.Remaining, reflection)) + Reentry(_profile.Engagement!.Resumption!, now - view.At);
        return full with { EffortTicks = view.Remaining, Cost = cost, Net = full.Net + full.Cost - cost };
    }
}
