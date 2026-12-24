// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：按提交根追加白名单行动，以正时长区间的起点分配确认连续参与变化。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Activity;

/// <summary>只保存已有实际参与的会话。尝试键全实例唯一，和完整活动编号共同防止槽位复用。</summary>
internal sealed record Participation(long ActivityId, long Key, bool Active);

/// <summary>仅在显式装配观察者时注册状态。跨区间数据全部属于当前实例的事务状态。</summary>
internal sealed class Feedback
{
    private readonly string _reader;
    private readonly HashSet<string> _visible;
    private readonly Store _store;
    private readonly StateRef<FeedbackWindow> _window = StateRef.Define<FeedbackWindow>("feedback", new(1, 0, []));
    private readonly StateRef<Participation[]> _previous = StateRef.Define<Participation[]>("participation", []);

    internal Feedback(FeedbackAccess access, Store store, IReadOnlyDictionary<string, ActionBinding> actions)
    {
        _reader = access.Reader;
        _store = store;
        _visible = new(access.ActionKeys, StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(_reader) || _visible.Count == 0 || _visible.Any(k => !actions.ContainsKey(k)))
            throw new ArgumentException("观察者和可见动作清单必须明确且已装配。", nameof(access));
    }

    /// <summary>只有窗口授予读权。私有参与记录仅由正区间演化更新。</summary>
    internal void Register(PluginBuilder builder)
    {
        builder.RegisterState(_window);
        builder.RegisterState(_previous);
        builder.GrantRead(_window, _reader);
        builder.Evolve(Evolve);
    }

    /// <summary>仅使用已捕获的真实尝试，不从后继队首推测提醒或结算归属。</summary>
    internal void Publish(PluginTransactionContext ctx, long id, OutcomeView outcome, string kind)
    {
        if (!_visible.Contains(outcome.ActionKey)) return;
        Append(ctx, [new(0, id, outcome.StepId, outcome.OperationKey, outcome.ActionKey,
            kind, ctx.Now.Ticks, ctx.Now.Ticks)]);
    }

    /// <summary>仅在正区间结束时确认起点的参与状态。同刻试占、暂停后立即恢复都不制造中断。</summary>
    private void Evolve(PluginTransactionContext ctx, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return;
        // 1. 所有参与证据来自同一已提交起点。零点模式仍可有合法投入。
        var before = ctx.States.GetBefore(_previous);
        var grants = ctx.States.GetBefore(_store.Ledger).Allocations;
        List<Participation> next = [];
        List<ActionFact> facts = [];
        foreach (var p in _store.Before(ctx.States))
        {
            if (p.Attempt is not { Passive: false, Token: 0, SessionId: { } session } a) continue;
            var step = p.Queue[0].Step;
            if (!_visible.Contains(step.ActionKey)) continue;
            var old = before.FirstOrDefault(x => x.ActivityId == p.Id && x.Key == a.Key);
            // 根发布前已校验正式分配的提供者、会话键及模式。暂停保留会话，未投入过则没有历史。
            bool active = grants.Any(x => x.Id == p.Id && x.Grant.SessionId == session);
            if (!active && old is null) continue;
            next.Add(new(p.Id, a.Key, active));
            if (old?.Active == active) continue;
            string kind = old is null ? "Started" : active ? "Resumed" : "Interrupted";
            facts.Add(new(0, p.Id, step.StepId, a.Key, step.ActionKey, kind, ctx.BeforeNow.Ticks, ctx.Now.Ticks));
        }
        // 2. 同一边界的变化按完整编号一次追加。已结束会话自动退出，不用定时轮询。
        if (!before.SequenceEqual(next)) ctx.States.Set(_previous, next.ToArray());
        if (facts.Count > 0) Append(ctx, facts);
    }

    /// <summary>从最新草稿续号，保留嵌套调用先写入的记录。仅淘汰最旧项，读者掉线不阻止演化。</summary>
    private void Append(PluginTransactionContext ctx, List<ActionFact> facts)
    {
        var current = ctx.States.Get(_window);
        long high = current.HighWater;
        for (int i = 0; i < facts.Count; i++)
            facts[i] = facts[i] with { Seq = checked(++high) };
        var items = current.Items.Concat(facts).TakeLast(FeedbackWindow.Capacity).ToArray();
        ctx.States.Set(_window, new(items[0].Seq, high, items));
    }
}
