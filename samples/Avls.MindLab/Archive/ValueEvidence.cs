// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：从本人原有机会和真实投入核对两难经历，并对已成形的个人原则提供只读投影。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 澄清只可能确认一项原机会。冻结它与当时真正放下的一方，不复制整份旧快照，
    // 不在确认前分配尝试键。其他选择仍按新窗口的真实条件重新归因。
    private sealed record TradeCandidate(long Turn, long At, ValueOption Chosen, ValueOption Foregone, long? Claim);
    private sealed record ValueUse(ValueFrame? Last, string? Confirmed, TradeCandidate? Proposed);
    private readonly StateRef<ValueUse> _valueUse = StateRef.Define<ValueUse>("value_use", new(null, null, null));
    private readonly StateRef<PrincipleTrack[]> _principles = StateRef.Define<PrincipleTrack[]>("principles", []);
    private readonly StateRef<ValueEvidence[]> _trades = StateRef.Define<ValueEvidence[]>("value_trades", []);

    private PrincipleTrack[] ProjectPrinciples(PluginReadContext ctx, long now) =>
        ctx.States.Get(_principles).Select(p => p.At(_profile.Identity!, now))
            .Where(p => p.Origin is not null || p.Open is not null || p.Past.Length > 0).ToArray();

    private ValueEvidence[] RecentTrades(PluginReadContext ctx, long now) =>
        ctx.States.Get(_trades).Where(t => now - t.At < _profile.Identity!.MemoryDays * TimeSpan.TicksPerDay).ToArray();

    [Query("values", Description = "核对本人现在的原则、在办取舍和实际后果"), Export]
    private ValueState ReadValues(PluginQueryContext ctx)
    {
        long now = ctx.Now.Ticks;
        if (_profile.Formation is null) return new(now, [], null, []);
        return new(now, ProjectPrinciples(ctx, now).Select(p => p.Describe()).ToArray(),
            ctx.States.Get(_watch).Current?.Trade, RecentTrades(ctx, now));
    }

    [Query("value_decision", Description = "核对本人最近一次决定使用的原始权衡条件"), Export]
    private ValueDecision ReadValueDecision(PluginQueryContext ctx) => new(ctx.States.Get(_valueUse).Last);

    // 以需要而非展示文字识别一对方向，左右只是存储次序。多个同等有力的方向不能任挑一个归因。
    private ValueTrade? BindTrade(PluginReadContext ctx, Grounding item, long key, long turn)
    {
        if (_profile.Formation is null) return null;
        var use = ctx.States.Get(_valueUse);
        if (use.Last is not { Watching: false } used || used.Turn != turn)
            throw new InvalidOperationException("缺少本人权衡过的原始窗口。");
        if (used.Guarded) return null;
        var choice = use.Confirmed == item.Option.Phrase ? use.Proposed : IdentifyTrade(used, item.Option.Phrase);
        return choice is null ? null :
            new(choice.Turn, choice.At, turn, key, choice.Chosen, choice.Foregone, choice.Claim);
    }

    private static TradeCandidate? IdentifyTrade(ValueFrame original, string phrase)
    {
        if (original.Guarded || original.Watching) return null;
        var chosen = original.Options.SingleOrDefault(o => o.Phrase == phrase);
        if (chosen is null) return null;
        // 先按另一需要的最有力机会比较，不能拿同一需要较弱的旁路来制造势均力敌。
        var others = original.Options.Where(o => o.Need != chosen.Need).GroupBy(o => o.Need)
            .Select(g => g.OrderByDescending(o => o.Pressure).ThenBy(o => o.Phrase, StringComparer.Ordinal).First())
            .Where(o => Math.Abs(chosen.Pressure - o.Pressure) <= ComparisonGap &&
                original.Conflicts.Any(c => c.Left == chosen.Need && c.Right == o.Need ||
                    c.Right == chosen.Need && c.Left == o.Need))
            .OrderByDescending(o => o.Pressure).ToArray();
        if (others.FirstOrDefault() is not { } rival ||
            others.Any(o => o.Pressure == rival.Pressure && o.Need != rival.Need)) return null;
        var claim = original.Principles.SingleOrDefault(p => p.Pending?.Need == chosen.Need &&
            (p.Left == rival.Need || p.Right == rival.Need))?.Pending;
        return new(original.Turn, original.At, chosen, rival, claim?.OperationKey);
    }

    private void RememberTrade(PluginTransactionContext ctx, Engagement active, PersonalResult result)
    {
        if (active.Trade is not { } trade || !result.Attempted || result.Voluntary) return;
        long now = ctx.Now.Ticks;
        var (basis, change) = MeaningOfChoice(ctx.States.Get(_inner), trade.Chosen.Need, result.Succeeded, now);
        var (left, right) = string.CompareOrdinal(trade.Chosen.Need, trade.Foregone.Need) < 0
            ? (trade.Chosen.Need, trade.Foregone.Need) : (trade.Foregone.Need, trade.Chosen.Need);
        var tracks = ProjectPrinciples(ctx, now).ToList();
        int at = tracks.FindIndex(p => p.Left == left && p.Right == right);
        long? returned = null;
        // 未核实只有行为证据。未获益的尝试可以反驳已有倾向，不能从零开始产生一个价值判断。
        if (basis != "Unverified" && (at >= 0 || change > 0))
        {
            var prior = at < 0 ? new PrincipleTrack(left, right, []) : tracks[at];
            var next = prior.Note(trade, now, _profile.Formation!.ReturnHours, change > 0, out returned);
            if (at < 0) tracks.Add(next);
            else tracks[at] = next;
            ctx.States.Set(_principles, tracks.OrderBy(p => p.Left, StringComparer.Ordinal)
                .ThenBy(p => p.Right, StringComparer.Ordinal).ToArray());
        }
        ctx.States.Set(_trades, [.. RecentTrades(ctx, now).TakeLast(7), new(trade, now, basis, change, returned)]);
    }
}
