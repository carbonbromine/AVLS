// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：只比较当下还要付出的时间和仍可得到的效果，估计继续投入会耽误什么。
// ============================================================================

using System.Text;
using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    private sealed record Comparison(Prospect Current, Opportunity? Best, int Friction, bool Switch, string Voice,
        PauseOption? Pause);

    // 与日常规划共用做法、预期效果、经验、目标差距和资格判断。这里只把已投入的部分
    // 从预计总时长中去掉。已经经过的逻辑时长可能包含等待、睡眠，不能直接相减。
    private Comparison Compare(PluginTransactionContext ctx, Engagement action, ActionPulse pulse,
        Inner inner, NeedLevel[] needs, List<Grounding> options, PortfolioDecision? frame,
        ReflectionMoment? reflection, IdentityMoment? self, out ValueFrame? values)
    {
        long now = ctx.Now.Ticks;
        var policy = _profile.Engagement!;
        var state = inner.Intentions!;
        long end = long.MaxValue;
        var readings = ReadCriteria(ctx, state.Goals, now, ref end);
        var mood = inner.Emotion.At(now);
        string context = Context(mood, needs);
        var paths = AvailablePaths(state, now);
        var aims = LiveAims(ctx);
        var pending = ctx.States.Get(_pause).Pending;
        // 途中只比较当前工作与此刻重新看清的机会。原行动只作为继续投入的一端，
        // 不影响发起时的证据，也不会把一次途中复核算成重新选择。
        ValueFrame? live = null;
        if (_profile.Formation is not null && self is not null)
        {
            var methods = new MethodReview(needs, self, [], []);
            var working = Identify(action.Item);
            List<Grounding> visible = [action.Item, .. options.Where(o => Identify(o) != working &&
                o.Until > End(now, _rhythm.MinimumPause.Ticks))];
            Routes(state, visible, context, now, aims, paths, readings, [], pending, frame, reflection, methods);
            var doing = methods.Trades!.SingleOrDefault(o => o.Phrase == action.Item.Option.Phrase);
            live = WeighValues(ctx, methods, false, doing?.Need);
        }
        values = live;

        // 预计投入已经用完而会话仍在进行，说明先前的预报不再可靠。不能把剩余时间
        // 当成零而抹掉等待损失，也不能由 Mind 猜测已经做完。
        long? Remaining(long? forecast) => (pulse.Expected ?? forecast) is { } total &&
            pulse.Effective is { } used && used < total ? total - used : null;

        Prospect? Estimate(Grounding item, bool underway)
        {
            var paused = pending.SingleOrDefault(x => x.Original.Item == item);
            var routes = Routes(state, [item], context, now, aims, paths, readings, [], pending, frame, reflection);
            var candidates = new List<Prospect>();
            for (int i = 0; i < needs.Length; i++)
            {
                if (routes[i] is not { } route ||
                    !underway && (route.Deferred || state.Resting(needs[i].Key, now))) continue;
                var value = route.Value;
                var rule = _criteria.SingleOrDefault(c => c.Rule.Need == needs[i].Key);
                var condition = readings.SingleOrDefault(r => r.Need == needs[i].Key);
                int subjective = Math.Max(0, GoalScore(needs[i], mood, route) + PriorityShift(self, i, needs[i]) +
                    Pull(live, needs[i].Key));
                int pressure = Math.Min(100, subjective + ScheduleBias(frame, paused));
                long? time = value?.EffortTicks ?? item.Option.Estimate?.EffortTicks;
                if (underway) time = Remaining(time);
                else if (paused?.Original.Item == item) time = paused.View.Remaining;

                // 主观条件未知时只保留定性动机。可量化的收益先以可信度折算，
                // 只在本人的有用范围内计算，目标已达到时不能把重复劳动当成额外收益。
                int relevance = Math.Clamp(route.Score - route.Confidence + 50, 0, 100);
                int benefit = value?.Delta is not null && condition?.Value is not null
                    ? value.Benefit * value.Confidence * (50 + pressure) / 10000
                    : pressure * relevance * route.Confidence / 10000;
                if (condition?.State == "Met") benefit = 0;
                // 未知耗时留空，另记有限不确定性，避免当成已确认的瞬时操作。
                int risk = (value?.Risk ?? 0) + (time is null ? 4 : 0);
                int price = rule?.Rule.TimeWeight ?? 24;
                int cost = Budget(time, reflection) is { } ticks ? (int)((Int128)ticks * price / ((Int128)ticks + 30 * TimeSpan.TicksPerMinute)) : 0;
                if (!underway && paused?.Original.Item == item)
                    cost += Reentry(policy.Resumption!, now - paused.View.At);
                candidates.Add(new(item.Option.Phrase, needs[i].Key, pressure, benefit, cost, risk,
                    benefit - cost - risk, time));
            }
            return candidates.OrderByDescending(p => p.Net).ThenBy(p => p.Need, StringComparer.Ordinal).FirstOrDefault();
        }

        long? remaining = Remaining(action.Item.Option.Estimate?.EffortTicks);
        var current = Estimate(action.Item, true) ?? new(action.Item.Option.Phrase, "", 0, 0, 0, 0, 0, remaining);
        bool stalled = !pulse.Passive && !pulse.Engaged;
        int friction = policy.SwitchCost + Fade(_profile.Persistence / 2, now - action.Started, 4);
        // 没有进度预报或当前停滞时只估到下一个复查点，不宣称已经知道完成时间。
        long wait = current.Effort ?? policy.ReviewMinutes * TimeSpan.TicksPerMinute;
        if (stalled) wait = Math.Max(wait, policy.ReviewMinutes * TimeSpan.TicksPerMinute);
        long ready = End(now, _rhythm.MinimumPause.Ticks);
        // 同一替代项的已知折返已在本次等待损失中折算。一般性顾虑不重复处罚，也不拖延已知会错过的机会。
        int Cost(bool expires, int? reversals) => friction + (expires || reversals is not null || stalled
            ? 0 : reflection?.SwitchCaution ?? 0);
        var alternatives = new List<Opportunity>();
        foreach (var group in options.GroupBy(g => g.Option.Phrase, StringComparer.Ordinal))
        {
            if (group.Count() != 1) continue;
            var other = group.First();
            if (Identify(other) == Identify(action.Item) || other.Until <= ready ||
                Estimate(other, false) is not { Net: > 0 } alternative) continue;
            // 能等到完成的选择只损失“延迟满足”那部分；窗口先关闭时才损失整个可得净值。
            // 越紧迫的需要越难等待。同一时刻只能做一件，取最大单项损失，不能累加互斥机会。
            // 已经搁置的同一件事可能比长期可见的原机会更早失去继续的可能。
            var returning = pending.SingleOrDefault(x => x.Original.Item == other);
            long until = returning is null ? other.Until : End(returning.View.LatestStart, 1);
            if (until <= ready) continue;
            bool expires = current.Effort.HasValue && !stalled && until <= End(now, wait);
            long patience = (1 + (100 - alternative.Pressure) / 4) * TimeSpan.TicksPerMinute;
            int loss = expires ? alternative.Net :
                (int)((Int128)alternative.Net * wait / ((Int128)wait + patience));
            // 同一尝试反复让位却从未转去做别的事，说明立即兑现这条替代机会的把握较低。
            // 等待损失随未兑现次数递减。新机会、显著增强的压力和真实时限危机不受旧经验拖累。
            int? reversals = null;
            if (!expires && action.Reversal is { } history && history.Alternative.Matches(other) &&
                now - history.At < RecentLife && alternative.Pressure < history.Pressure + 15)
            {
                reversals = history.Count;
                loss /= history.Count + 1;
            }
            alternatives.Add(new(alternative, until, expires, loss, loss - current.Net - Cost(expires, reversals))
                { Reversals = reversals });
        }
        // 各自比较保留与直接放弃。较短的替代事项有时最值得先做，即使它的推迟损失略低。
        var choice = alternatives.Select(o => (Offer: o, Pause: ConsiderPause(ctx, action, pulse, current, o, reflection,
                options.Single(g => g.Option.Phrase == o.Other.Phrase))))
            .OrderByDescending(c => Math.Max(c.Offer.Advantage, c.Pause?.Advantage ?? int.MinValue))
            .ThenByDescending(c => c.Offer.AtRisk).ThenBy(c => c.Offer.Until)
            .ThenBy(c => c.Offer.Other.Phrase, StringComparer.Ordinal).FirstOrDefault();
        var best = choice.Offer;
        var pause = best is null ? ConsiderPause(ctx, action, pulse, current, null, reflection) : choice.Pause;
        bool prefer = pause?.Preferred == true || best is not null && best.Advantage > policy.Margin;
        int applied = best is null ? friction : Cost(best.AtRisk, best.Reversals);
        return new(current, best, applied, prefer, DescribeTrade(current, pulse, best, prefer, stalled, pause, now), pause);
    }

    private static string DescribeTrade(Prospect current, ActionPulse pulse, Opportunity? best, bool prefer,
        bool stalled, PauseOption? pause, long now)
    {
        var words = new StringBuilder($"我正在“{current.Phrase}”。");
        if (pulse.Effective is > 0 and var used)
            words.Append(pulse.Passive ? "已经过了" : "已经投入了").Append(Duration(used)).Append('。');
        if (stalled) words.Append("我现在没法继续投入，等下去还不知要多久。");
        if (current.Effort is > 0 and var left)
            words.Append(pulse.Passive ? "估计还要等" : "估计还需投入").Append(Duration(left)).Append('。');
        else words.Append("我对还要多久没把握。");
        if (best is not null)
        {
            words.Append("此刻还想到“").Append(best.Other.Phrase).Append("”");
            if (best.Other.Effort is > 0 and var duration) words.Append("，估计要用").Append(Duration(duration));
            if (best.Other.Effort is null) words.Append("，要花多久还不清楚");
            words.Append('。');
            if (best.Reversals is not null)
                words.Append("上次我也想到过这件事，可搁下手里的事后又接了回来，没换成别的事。这次也未必马上就会去做。");
            if (best.AtRisk) words.Append("按现在的进度，做完再去可能就赶不上了。");
            else if (best.DelayCost > 0) words.Append("等手里的事结束再处理，得多忍耐一阵。");
            else words.Append("我觉得稍后再考虑也来得及。");
        }
        if (!pulse.CanInterrupt) words.Append("我现在无法主动中止这件事。");
        else if (pause is not null)
        {
            words.Append(PauseWords(pause, now));
            words.Append(pause.Preferred ? "我想先搁下，稍后回来。" :
                prefer ? "我更想放弃这一次，重新安排。" : "我更倾向于继续手头的事。");
        }
        else
        {
            words.Append("中途停下会丢掉这次尚未做完的进度，换件事也得重新收心。");
            words.Append(prefer ? "权衡过后，我更想先停下来重新安排。" : "权衡过后，我更倾向于把手里的事情做完。");
        }
        return words.ToString();
    }
}
