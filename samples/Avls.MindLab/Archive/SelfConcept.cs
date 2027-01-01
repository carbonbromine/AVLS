// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：将长期看重的方向和对新旧方法的倾向用于真实选择，只表达本人有依据的自我认识。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 候选与实际消费分开。确认前后两次看见的竞争条件可能不同，首次表态才有原取舍依据。
    private sealed record IdentityUse(IdentityMoment? Used, string? Confirmed = null, IdentityMoment? Proposed = null);
    private readonly StateRef<IdentityUse> _selfUse = StateRef.Define<IdentityUse>("identity_use", new(null));

    [Query("identity", Description = "核对本人形成的价值取向、原取舍及长期认识"), Export]
    private IdentityView ReadIdentity(PluginQueryContext ctx)
    {
        long now = ctx.Now.Ticks;
        return new(now, Positions(ctx, now), ctx.States.Get(_selfUse).Used,
            ctx.States.Get(_watch).Current?.Choice, RecentChoices(ctx, now));
    }

    private IdentityExperience[] RecentChoices(PluginReadContext ctx, long now) =>
        _profile.Identity is { } policy ? ctx.States.Get(_choices)
            .Where(e => now - e.At < policy.MemoryDays * TimeSpan.TicksPerDay).ToArray() : [];

    private void AcceptIdentity(PluginTransactionContext ctx, Window window)
    {
        // 只有实际消费才推进表达节奏。被撤销的窗口不会吞掉下一次自我反思的机会。
        if (window.Identity is not { } used) return;
        var before = ctx.States.Get(_selfUse);
        var prior = before.Used;
        var item = window.Focus.Confirmation;
        var proposal = item is not null && prior?.Turn == used.Turn - 1 ? prior : null;
        ctx.States.Set(_selfUse, new(used, item?.Option.Phrase, proposal));
        if (window.Values is { } values)
        {
            var earlier = proposal is null ? null : ctx.States.Get(_valueUse).Last;
            var proposed = earlier is not null && item is not null ? IdentifyTrade(earlier, item.Option.Phrase) : null;
            ctx.States.Set(_valueUse, new(values, item?.Option.Phrase, proposed));
        }
    }

    // 处于强烈唤起或明确的迫切不适时，以当下感受为准。单靠求急不能断言平时的价值取舍。
    private static bool Overwhelmed(Affect mood, NeedLevel[] needs) =>
        mood.Arousal >= NarrowAt || needs.Any(n => n.Felt >= 80);

    private IdentityMoment? ConsiderIdentity(PluginReadContext ctx, long turn, bool watching, Affect mood,
        NeedLevel[] levels, SelfPosition[]? positions)
    {
        if (positions is null) return null;
        long now = ctx.Now.Ticks;
        bool guarded = Overwhelmed(mood, levels);
        string voice = guarded || _profile.Identity!.Influence == 0 ? "" :
            DescribeIdentity(ctx.States.Get(_selfUse).Used, positions, now);
        return new(turn, now, watching, guarded, positions, [], voice);
    }

    // 冲突优先，其次是稳定认识变化，最后才是近期印象。只陈述已发生的取舍，
    // 不能把一种手段没做成说成不再在意这个方向，也不能替本人重写出生时的身份。
    private string DescribeIdentity(IdentityMoment? last, SelfPosition[] positions, long now)
    {
        // 新证据令既有倾向回退时，先允许本人意识到松动，不能等到彻底反向才说自己在变。
        bool Reconsidered(SelfPosition p) => p.Shift is { } change &&
            Math.Abs(change.After) < Math.Abs(change.Before) && now - change.At < RecentLife;

        int Priority(SelfPosition axis)
        {
            var old = last?.Positions.Single(p => p.Value == axis.Value);
            bool refresh = old is null || last!.Guarded || now - last.At >= RecentLife;
            if (axis.Tension && (refresh || !old!.Tension)) return 6;
            if (Reconsidered(axis) && (refresh || old!.Shift != axis.Shift)) return 5;
            if (axis.Core == 0 && axis.Recent == 0 && Math.Abs(axis.Chosen - axis.Passed) < 2) return 0;
            if (axis.Value is not null && axis.Core <= 0 && axis.Recent <= 0 && axis.Chosen <= axis.Passed &&
                !axis.Tension) return 0;
            if (axis.Core != 0 && (refresh || old!.Core != axis.Core)) return 4;
            if (axis.Recent != 0 && (refresh || Math.Sign(axis.Recent) != Math.Sign(old!.Recent) ||
                old.Tension != axis.Tension)) return 3;
            if (axis.Value is null && axis.Passed >= axis.Chosen + 2 &&
                (refresh || old!.Passed < old.Chosen + 2)) return 2;
            if (axis.Chosen >= axis.Passed + 2 && (refresh || old!.Chosen < old.Passed + 2)) return 2;
            return 0;
        }

        var next = positions.Select(p => (Axis: p, Rank: Priority(p))).Where(x => x.Rank > 0)
            .OrderByDescending(x => x.Rank).ThenByDescending(x => Math.Abs(x.Axis.Applied))
            .ThenBy(x => x.Axis.Value, StringComparer.Ordinal).FirstOrDefault().Axis;
        if (next is null) return "";
        if (next.Value is null)
        {
            if (next.Tension)
                return next.Recent > 0 ? "我原来觉得熟悉的办法更稳妥，最近试试别的也有收获。我可能在变。"
                    : "我原先挺愿意试新办法，最近倒是熟悉的做法帮到了我。";
            if (Reconsidered(next))
                return next.Shift!.Before > 0 ? "我以前总惦记着试点新的，现在也开始体会到老办法的好处。"
                    : "我以前更信赖老办法。换过几次之后，我觉得新路子也值得一试。";
            if (next.Core != 0)
                return next.Core > 0 ? "这些日子，只要还有选择，我常愿意试一试不熟悉的办法。"
                    : "这些日子，有几条路可走时，我常愿意用自己熟悉的办法。";
            if (next.Recent != 0)
                return next.Recent > 0 ? "最近试试不熟悉的做法，也确实帮到了我。"
                    : "最近沿用熟悉的办法，确实帮到了我。";
            return next.Chosen > next.Passed ? "我发现自己有几回明明有熟悉的办法，还是想试点别的。先看看效果吧。"
                : "明明有机会试点新的，我还是常常沿用熟悉的办法。也许我比想象中更求稳。";
        }

        string wish = _values.Single(v => v.Key == next.Value).Wish;
        // 张力也可能只来自初始偏重。它允许本人表达原先的想法，不能据此讲述未发生的往事。
        if (next.Tension)
            return next.Recent < 0 ? $"我原先看重“{wish}”，最近先顾别的也有收获。也许该重新想想轻重。"
                : $"我原来没把“{wish}”看得那么重，最近先顾它却有了收获。";
        if (Reconsidered(next))
            return next.Shift!.Before > 0 ? $"过去我常把“{wish}”放在前面。近来几次先顾别的也有收获，我有些改观了。"
                : $"过去我常把“{wish}”留到后面。这样权衡过几次，我开始觉得它也很重要。";
        if (next.Core > 0 && next.Anchor < 0)
            return $"我原来没那么看重“{wish}”，后来不止一次优先顾它，确实也有收获。";
        if (next.Core > 0) return $"这些日子，我反复把“{wish}”放在前面。这好像是我一直看重的事。";
        if (next.Recent > 0) return $"最近权衡轻重时，我先顾过“{wish}”，也确实有些收获。我想记住这一点。";
        return $"最近我常先顾着“{wish}”。这是一直在意，还是碰巧这样选，我还说不准。";
    }

    // 自我偏好只在有分量的需要间参与竞争，不能改变本人感到的压力、身体事实或达标条件。
    private int PriorityShift(IdentityMoment? self, int need, NeedLevel level) =>
        self is { Guarded: false } && level.Strength >= MinimumIdentityPressure ? ValueShift(self.Positions, need) : 0;
}
