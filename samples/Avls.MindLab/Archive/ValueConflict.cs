// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：用当时的有力机会唤起个人原则，合并相反拉力，给后续再选择留出空间。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 偏向只在两端都仍然有意义时出现。兼顾只提高刚才实际让步的那一方，
    // 没有欠下的事情时则略向压力更大的一方倾斜。过于悬殊的需要依原规则处理。
    private ValueConflict Conflict(ValueOption left, ValueOption right, PersonalPrinciple? rule,
        int influence, SelfPosition[] positions)
    {
        int pull = 0;
        string reason = "Open";
        if (rule is { Origin: not null } && (rule.Priority != 0 || rule.Care > 0))
        {
            pull = rule.Priority * 3;
            reason = "Priority";
            if (rule.Care > 0)
            {
                if (rule.Pending is { } claim)
                {
                    pull += (claim.Need == left.Need ? 5 : -5) * rule.Care;
                    reason = "Return";
                }
                else
                {
                    pull += (left.Pressure - right.Pressure) * rule.Care / 8;
                    reason = "Balance";
                }
            }
            if (rule.Reconsidering)
            {
                pull /= 2;
                reason = "Reconsider";
            }
        }
        // 同一次取舍也可能进入普通自我认识。两边已经一增一减的同向习得偏移取较小者，
        // 只补足新原则超过它的分量。保留天生偏重，不能仅因一边很在意就认定另一边也已让步。
        var a = Stance(left.Need, positions);
        var b = Stance(right.Need, positions);
        int proposal = Math.Clamp(pull, -12, 12) * influence / 100;
        int sign = Math.Sign(proposal);
        int shared = Math.Min(sign * (a.Applied - a.Anchor), sign * (b.Anchor - b.Applied));
        int overlap = sign * Math.Clamp(shared, 0, Math.Abs(proposal));
        return new(left.Need, right.Need, left.Pressure, right.Pressure, rule?.Origin?.Last,
            reason, a.Applied - b.Applied, proposal, overlap, proposal - overlap);
    }

    private (int Applied, int Anchor) Stance(string need, SelfPosition[] positions)
    {
        int id = _valueOf[Array.FindIndex(_profile.Needs, n => n.Key == need)];
        return id < 0 ? (0, 0) : (positions[id].Applied, positions[id].Anchor);
    }

    private ValueFrame? WeighValues(PluginReadContext ctx, MethodReview? methods, bool ordinary,
        string? underway = null)
    {
        if (methods?.Trades is not { } options || _profile.Formation is not { } policy) return null;
        var self = methods.Self;
        var learned = ProjectPrinciples(ctx, self.At).Select(p => p.Describe()).ToArray();
        var active = options.GroupBy(o => o.Need).Select(g => g.OrderByDescending(o => o.Pressure).First())
            .OrderBy(o => o.Need, StringComparer.Ordinal).ToArray();
        List<ValueConflict> conflicts = [];
        for (int i = 0; i < active.Length; i++)
        for (int j = i + 1; j < active.Length; j++)
        {
            var a = active[i];
            var b = active[j];
            if (Math.Abs(a.Pressure - b.Pressure) > ComparisonGap ||
                self.Watching && a.Need != underway && b.Need != underway) continue;
            var known = learned.SingleOrDefault(r => r.Left == a.Need && r.Right == b.Need);
            conflicts.Add(Conflict(a, b, known, policy.Influence, self.Positions));
        }

        // 多个方向竞争同一个需要时，取各有效关系拉力的均值。相反的主张可以抵消。
        // 每个需要在同一冲突中最多出现一次，不能用多报同类做法放大影响。
        List<ValueAdjustment> net = [];
        foreach (var option in active)
        {
            var related = conflicts.Where(c => c.Reason != "Open" &&
                (c.Left == option.Need || c.Right == option.Need)).ToArray();
            if (related.Length == 0) continue;
            int Orient(ValueConflict c, int amount) => c.Left == option.Need ? amount : -amount;
            bool divided = related.Any(c => c.Prior * c.Proposed < 0) ||
                related.Any(c => Orient(c, c.Proposed) > 0) && related.Any(c => Orient(c, c.Proposed) < 0);
            int change = related.Sum(c => Orient(c, c.Shift)) / related.Length;
            // 共同遵守原来的人格影响上限，不能靠开通新通道绕过。
            int prior = Stance(option.Need, self.Positions).Applied;
            net.Add(new(option.Need, related.Length, Math.Clamp(prior + change, -24, 24) - prior, divided));
        }
        var frame = new ValueFrame(self.Turn, self.At, self.Watching, self.Guarded, learned,
            [.. options], [.. conflicts], [.. net], null, "");
        if (policy.Influence == 0 || self.Guarded || conflicts.Count == 0 || !ordinary && !self.Watching)
            return frame;
        return RecognizeValues(frame, ctx.States.Get(_valueUse).Last);
    }

    private static int Pull(ValueFrame? frame, string need) =>
        frame?.Adjustments.SingleOrDefault(a => a.Need == need)?.Points ?? 0;

    // 保留人的明确计划。只有本人正在考虑自动安排连续重复的同一种手段，
    // 有过兼顾经验或仍有分歧时才缩短承诺，另一项仍须重新选择。
    private Arrangement LeaveRoom(Arrangement proposed, PersonalGoal? focus, ValueFrame? frame)
    {
        if (frame is null || _profile.Formation?.Influence == 0 || focus is null ||
            proposed is not { Kind: "Repeat", Task: { AutoNeed: not null, Left.Length: > 1 } plan,
                Choice: { } first }) return proposed;
        string need = focus.Need;
        if (!frame.Options.Any(o => o.Need == need && o.Phrase == first.Item.Option.Phrase)) return proposed;
        bool both = frame.Conflicts.Any(c => (c.Left == need || c.Right == need) &&
            c.Reason is "Return" or "Balance" && frame.Principles.Any(p => p.Origin?.Last == c.Principle &&
                p.Care * _profile.Formation!.Influence >= 50));
        if (!both && !frame.Adjustments.Any(p => p.Need == need && p.Divided)) return proposed;
        return proposed with
        {
            Kind = "LeaveRoom",
            Task = plan with { Left = [plan.Left[0]], Last = "这回先做一次，之后看看另一件事还来不来得及。" }
        };
    }
}
