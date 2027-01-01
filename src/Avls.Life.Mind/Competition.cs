// ============================================================================
// 模块分层：Domain / Mind（Avls.Life.Mind）
// 文件职责：合并当前需要、已有提醒、紧迫性、惯性和习惯化，只决定哪些线索进入注意。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Mind;

public sealed partial class MindPlugin
{
    private sealed record Selection(Candidate[] Ranked, int Width, Inner? State);
    private const long WaitingLimit = 30 * TimeSpan.TicksPerSecond;

    // 未见线索和熟悉线索分别从送达和上次看见起等待。用应当重新考虑的时刻比较两类逾期，防止
    // 久未回顾的旧环境仅凭更早的送达时间，挤掉已经先到期的新线索。
    private static long ReconsiderAt(Trace trace) => trace.Shown < 0
        ? End(trace.Received, WaitingLimit)
        : End(trace.Shown, 10 * TimeSpan.TicksPerMinute);

    // 所有竞争只改变已有线索的先后。可以更关注某类机会，绝不能凭一项需要制造新的做法。
    private Selection Select(PluginReadContext ctx, Attention attention, Aim[] aims, long when)
    {
        var available = Candidates(ctx, when);
        if (!HasDynamics) return new(BasicOrder(available, attention), attention.Width, null);

        // 预判只处理副本。正式开窗或在办观察时才把真正注意到的感受写回。
        var state = ReceiveOutcome(ReadInner(ctx), when);
        var needs = Levels(state, when);
        var mood = state.Emotion.At(when);
        var task = CurrentTask(ctx.States.Get(_board), when);
        var suspended = ctx.States.Get(_pause).Pending;
        int width = FocusWidth(state, attention, when);

        // 原焦点可能有数项，情绪或身体变化会压缩下一轮的容量。澄清时先保留原问题所指的
        // 有效对象。新强刺激仍能打断，换版、失效、歧义和两项装不下都由实际开窗再次核验。
        bool AboutQuestion(Candidate c)
        {
            if (c.Weight!.Priority != "Clarify" || attention.Question is not { } q ||
                q.Turn != attention.Serial || when >= q.Until) return false;
            var port = _lanes[c.Index].Port;
            bool Binds(Grounding g) => g.Source == port.Source && g.Topic == port.Topic &&
                g.Version == c.Trace.Version && g.Until == c.Trace.Until && c.Trace.Options.Contains(g.Option);
            return Binds(q.Proposal.Item) || q.Proposal.Follow is { } follow && Binds(follow);
        }

        // 把权重拆开记录，方便核验为什么看见了这件事。初次强刺激和有效澄清有独立优先级。
        var order = available.Select(c =>
        {
            int i = c.Index;
            var t = c.Trace;
            var port = _lanes[i].Port;
            var old = state.History[i];
            bool unseen = t.Shown < 0;
            long waited = when - Math.Max(t.Shown, t.Received);
            bool holding = !unseen && attention.Previous.Contains(i);
            string priority = unseen && t.Salience >= 85 ? "Urgent" :
                attention.Clarify && holding ? "Clarify" :
                when >= ReconsiderAt(t) ? "Overdue" : "Normal";

            // 需要、熟悉感、自己留下的提醒只改变能注意到什么，绝不选定下一步。
            var options = AvailableWhileHeld(_lanes[i], t, suspended);
            int interest = 0, commitment = 0;
            foreach (var link in _links[i])
            {
                if (link.Option is not null && !options.Any(o => o.Key == link.Option)) continue;
                interest = Math.Max(interest, needs[link.Need].Strength * link.Weight / 125);
            }
            foreach (var option in options)
            {
                var ground = new Grounding(port.Source, port.Topic, t.Version, t.Until, option);
                if (task is { Paused: false, Left.Length: > 0 } && SameStep(task.Left[0], ground))
                    commitment = Math.Max(commitment, 32);
                if (aims.Any(a => a.Due <= when && when < a.Until && IsSame(a, ground)) ||
                    suspended.Any(p => p.Active.Item == ground && p.Due <= when))
                    commitment = Math.Max(commitment, 24);
            }
            int familiar = old.Seen < 0 ? 0 : Fade(old.Familiarity, when - old.Seen, 10);
            int continuity = holding ? Fade(_profile.Persistence, when - t.Shown, 2) : 0;
            int history = Math.Clamp(old.Expectation.At(when, 45), -24, 24);
            int emotion = (mood.Arousal + Math.Max(0, -mood.Valence) + Math.Max(0, -mood.Control))
                * t.Salience / 700;
            int novelty = (unseen ? 15 : 0) + (int)Math.Min(100, waited / (3 * TimeSpan.TicksPerSecond));
            var weight = new AttentionWeight(port.Source, port.Topic, priority, t.Salience, interest,
                commitment, continuity, familiar, history, emotion, novelty);
            return c with { Score = weight.Score(), Weight = weight };
        }).OrderByDescending(c => c.Weight!.Priority == "Urgent")
          .ThenByDescending(c => c.Weight!.Priority == "Clarify")
          .ThenByDescending(AboutQuestion)
          .ThenByDescending(c => c.Weight!.Priority == "Overdue")
          .ThenBy(c => c.Weight!.Priority == "Overdue" ? ReconsiderAt(c.Trace) : 0)
          .ThenByDescending(c => c.Score).ThenBy(c => c.Index).ToArray();
        return new(order, width, state);
    }
}
