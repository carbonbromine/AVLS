// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：按有限回忆、时间遗忘、干扰和重新唤回选择未完事务。遗忘不撤销业务或授权。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 只保留同一原尝试最近考虑过的一个具体机会。没有实际改做别的事便返回，
    // 可以修正下一次“停下来就能立刻做它”的估计，不能据此把该机会记成一次失败。
    private sealed record Reversal(Hint Alternative, long At, int Pressure, int Count);
    private readonly StateRef<long> _lastAttempt = StateRef.Define("last_attempt", 0L);

    private Reversal? RecordReversal(PluginReadContext ctx, Suspended held)
    {
        var action = held.Original;
        if (Portfolio is null || ctx.States.Get(_lastAttempt) != action.Operation ||
            action.Considered is not { } other || held.AlternativePressure is not { } pressure ||
            ctx.Now.Ticks - held.View.At >= RecentLife) return null;
        int count = action.Reversal is { } previous && previous.Alternative == other &&
            ctx.Now.Ticks - previous.At < RecentLife ? Math.Min(4, previous.Count + 1) : 1;
        return new(other, ctx.Now.Ticks, pressure, count);
    }

    private sealed record DecisionSlot(PortfolioDecision? Value);
    private readonly StateRef<DecisionSlot> _consideration = StateRef.Define<DecisionSlot>("consideration", new(null));
    private readonly StateRef<ResumptionView[]> _transitions = StateRef.Define<ResumptionView[]>("transitions", []);

    [Query("portfolio", Description = "只读复核未完进度、当前记忆竞争与上次真正消费的窗口"), Export]
    private PortfolioView PendingWork(PluginQueryContext ctx)
    {
        if (Portfolio is null) return new(ctx.Now.Ticks, 0, [], null, []);
        var items = ctx.States.Get(_pause).Pending;
        var attention = ctx.States.Get(_attention);
        long now = ctx.Now.Ticks;
        var state = ReceiveOutcome(ReadInner(ctx), now);
        int width = FocusWidth(state, attention, now);
        var ranked = Rank(ctx, items, attention, state, Levels(state, now), now, width);
        return new(now, Portfolio?.Capacity ?? 0, ranked ?? [], ctx.States.Get(_consideration).Value,
            ctx.States.Get(_transitions));
    }

    private int FocusWidth(Inner state, Attention attention, long now)
    {
        int width = Math.Min(attention.Width, _profile.Breadth);
        return width > 1 && state.Emotion.At(now).Arousal >= NarrowAt ? width - 1 : width;
    }

    // 只使用本人已经感受到的需要。一个对象即使能同时服务多种需要，也不能靠重复关联抬高权重。
    private int Concern(Grounding ground, NeedLevel[] levels)
    {
        int lane = Array.FindIndex(_lanes, l => l.Port.Source == ground.Source && l.Port.Topic == ground.Topic);
        return _links[lane].Where(l => l.Option is not null && (l.Option == ground.Option.Key || l.Option == ground.Option.Prepares))
            .Select(l => levels[l.Need].Strength * l.Weight / 100).DefaultIfEmpty().Max();
    }

    // 衰减按逻辑时间闭式计算。每次真实复述稍微延长保持时间，其他已消费的决定带来干扰。
    // 读取次数、宿主分段、模型调用耗时和无表态的本地观察均不计入。
    private static int Strength(Suspended item, PortfolioPolicy policy, long now)
    {
        long half = policy.RetentionMinutes * TimeSpan.TicksPerMinute *
            (4 + Math.Min(item.View.Reminders, 4)) / 4;
        long elapsed = Math.Max(0, now - item.RecalledAt);
        return (int)((Int128)(100 - item.Interference * 4) * half / ((Int128)half + elapsed));
    }

    // 不能依靠那个已经记不住的截止点把自己唤醒。回忆线索可以来自另一次真实感知或本人主动回想。
    private long? NextReturn(Suspended[] items, long earliest)
    {
        long? next = null;
        foreach (var item in items)
        {
            if (item.View.Due is not { } due) continue;
            long at = Math.Max(earliest, due);
            if (at > item.View.LatestStart || Portfolio is { } policy && Strength(item, policy, at) < policy.RecallThreshold)
                continue;
            if (next is null || at < next) next = at;
        }
        return next;
    }

    // 只有本人上一次实际见过的组合才有提前复核。成员已失效、重新搁置或已经遗忘都不能借旧建议唤醒。
    private long? ScheduleReview(PluginReadContext ctx, Suspended[] items, long earliest)
    {
        if (items.Length < 2 || Portfolio is not { } policy ||
            ctx.States.Get(_consideration).Value is not { ReviewAt: { } check } last) return null;
        long when = Math.Max(earliest, check);
        foreach (var step in last.Order)
        {
            if (items.SingleOrDefault(x => x.View.OperationKey == step.OperationKey) is not { } item ||
                item.View.Pauses != last.Ranked.Single(x => x.Work.OperationKey == step.OperationKey).Work.Pauses ||
                when > item.View.LatestStart || Strength(item, policy, when) < policy.RecallThreshold) return null;
        }
        return when;
    }

    private PendingThought[]? Rank(PluginReadContext ctx, Suspended[] items, Attention a, Inner state, NeedLevel[] needs,
        long now, int width)
    {
        if (Portfolio is not { } policy) return null;
        var rule = _profile.Engagement!.Resumption!;
        var thoughts = new List<PendingThought>(items.Length);
        var schedule = ScheduleReview(ctx, items, now) == now ? ctx.States.Get(_consideration).Value?.Order : null;
        foreach (var item in items)
        {
            var view = item.View;
            var original = item.Original.Item;
            int pressure = Concern(original, needs);
            int strength = Strength(item, policy, now);
            bool dormant = strength < policy.RecallThreshold;
            bool confirm = a.Question is { } q && q.Turn == a.Serial && now < q.Until &&
                (q.Proposal.Item == original || q.Proposal.Follow == original);
            bool recall = a.Recall && (a.Subject is null || a.Subject.Source == original.Source &&
                a.Subject.Topic == original.Topic && a.Subject.Phrase == view.Phrase);
            bool renewed = pressure >= 60 && pressure >= item.Pressure + 15;
            string cue = confirm ? "Confirm" : recall ? "Recall" :
                schedule?.Any(s => s.OperationKey == view.OperationKey) == true ? "Schedule" : renewed ? "Need" :
                !dormant && view.Due <= now ? "Due" : "";
            long slack = Math.Max(0, view.LatestStart - now);
            long delay = Math.Max(0, now - view.At);
            long margin = rule.BufferSeconds * TimeSpan.TicksPerSecond;
            int urgency = (int)((Int128)60 * view.Remaining / ((Int128)view.Remaining + Math.Max(0, slack - margin)));
            int reentry = Reentry(rule, delay);
            int waiting = (int)Math.Min(20, Math.Max(0, now - item.RecalledAt) / TimeSpan.TicksPerMinute);
            int intent = state.Intentions?.Goals.Any(g => g.Status == "Pursuing" && now < g.Until &&
                g.Need == item.Need) == true ? 8 : 0;
            int priority = pressure / 2 + urgency + Math.Clamp(item.Value, -30, 40) + strength / 5 +
                waiting + intent - reentry;
            thoughts.Add(new(view, item.RecalledAt, item.Interference, strength, pressure, urgency, item.Value,
                reentry, intent, priority, dormant, cue, false));
        }

        // 未进入回忆的项不能靠排在较早的截止时间挤入叙述。已展示的紧邻确认和明确回想优先。
        int slots = Math.Min(width, policy.RecallWidth);
        var ordered = thoughts.OrderByDescending(x => x.Cue == "Confirm")
            .ThenByDescending(x => x.Cue == "Recall" && x.Dormant)
            .ThenByDescending(x => x.Cue.Length != 0)
            .ThenByDescending(x => x.Priority).ThenBy(x => x.Work.LatestStart)
            .ThenBy(x => x.Work.FromTurn).ToArray();
        for (int i = 0; i < ordered.Length && slots > 0; i++)
        {
            var x = ordered[i];
            if (now > x.Work.LatestStart || x.Dormant && x.Cue.Length == 0) continue;
            ordered[i] = x with { Recalled = true };
            slots--;
        }
        return ordered;
    }

    // 只核销该窗口真的提到的回忆。落选的到期项保留自己的时间，下次重新竞争。
    private void AcknowledgePortfolio(PluginTransactionContext ctx, PauseState state, PortfolioDecision decision,
        ReflectionMoment? reflection)
    {
        ctx.States.Set(_consideration, new(decision));
        var last = state.Last;
        var pending = state.Pending.Select(item =>
        {
            var v = item.View;
            if (!decision.Reminded.Contains(v.OperationKey))
                return item with { Interference = Math.Min(12, item.Interference + 1) };
            var thought = decision.Ranked.Single(x => x.Work.OperationKey == v.OperationKey);
            int count = checked(v.Reminders + 1);
            ReviewRecall(ctx, item, thought);
            var view = v with { Reminders = count, Due = ReturnAt(ctx.Now.Ticks, v.LatestStart, count, reflection) };
            if (last?.OperationKey == v.OperationKey) last = view;
            return item with { View = view, RecalledAt = ctx.Now.Ticks, Interference = 0, Pressure = thought.Pressure };
        }).ToArray();
        ctx.States.Set(_pause, new(pending, last, ""));
    }
}
