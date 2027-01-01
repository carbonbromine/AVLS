// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：合并当前需要、已核实的计划、紧迫性、惯性和习惯化，限制注意竞争与重新定向的范围。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    private sealed record Selection(Candidate[] Ranked, int Width, Inner? State, PendingThought[]? Thoughts = null,
        SelfPosition[]? Positions = null);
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
        if (!Motivated) return new(BasicOrder(available, attention), attention.Width, null);

        // 预判只处理副本。正式开窗或在办观察时才把真正注意到的感受写回。
        var state = ReceiveOutcome(ReadInner(ctx), when);
        var needs = Levels(state, when);
        var mood = state.Emotion.At(when);
        var positions = _profile.Identity is null ? null : Positions(ctx, when);
        bool personal = positions is not null && !Overwhelmed(mood, needs);
        var knowledge = state.Intentions;
        string context = Context(mood, needs);
        var purpose = knowledge?.Goals.SingleOrDefault(g => g.Status is "Pursuing" or "Waiting" &&
            g.Until > when && !knowledge.Resting(g.Need, when));
        var task = CurrentTask(ctx.States.Get(_board), when);
        var revisit = ctx.States.Get(_revisit);
        var suspended = ctx.States.Get(_pause).Pending;
        int width = FocusWidth(state, attention, when);
        var thoughts = Rank(ctx, suspended, attention, state, needs, when, width);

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

            var options = AvailableWhileHeld(_lanes[i], t, suspended, thoughts);
            int interest = 0, commitment = 0, acquired = int.MinValue;
            foreach (var link in _links[i])
            {
                if (link.Option is not null && !options.Any(o => o.Key == link.Option ||
                    _profile.Planning is not null && o.Prepares == link.Option)) continue;
                // 同一主题能服务多个需要时只取最相关的一项，避免靠重复声明刷分。
                int appeal = needs[link.Need].Strength;
                // 已有关注才受价值牵引。紧急、逾期和澄清队列沿用原先的优先级。
                if (personal && priority == "Normal" && appeal >= MinimumIdentityPressure)
                    appeal = Math.Clamp(appeal + ValueShift(positions!, link.Need) / 2, 0, 100);
                interest = Math.Max(interest, appeal * link.Weight / 125);
                if (purpose?.Need == needs[link.Need].Key && link.Option is not null)
                    commitment = Math.Max(commitment, 14);
            }
            foreach (var option in options)
            {
                var ground = new Grounding(port.Source, port.Topic, t.Version, t.Until, option);
                commitment = Math.Max(commitment, ReturnAttention(suspended, ground, when, thoughts));
                var lesson = knowledge is null ? null : FindLesson(knowledge, ground, when);
                if (revisit.Alternative?.Matches(ground) == true && revisit.Live(when))
                    commitment = Math.Max(commitment, 28);
                if (knowledge?.PutAside(ground, when) != true &&
                    task is { Paused: false, Left.Length: > 0 } && SameStep(task.Left[0], ground) &&
                    (task.AutoNeed is null || purpose?.Need == task.AutoNeed &&
                        !Deferred(ground, lesson, aims, when) && !Ineffective(knowledge, task.AutoNeed, ground, when)))
                    commitment = Math.Max(commitment, 32);
                if (aims.Any(a => a.Due <= when && when < a.Until && IsSame(a, ground)))
                    commitment = Math.Max(commitment, 24);
                if (knowledge is not null)
                {
                    // 长期判断限定到本人认得的同一对象。一个陌生做法不会继承旁边做法的好坏名声。
                    int bias = lesson is null ? 0 : (Confidence(lesson, when) - 50) / 2 +
                        Habit(lesson, context, when) / 5 - (lesson.RetryAt > when ? 20 : 0);
                    acquired = Math.Max(acquired, bias);
                }
            }

            int familiar = old.Seen < 0 ? 0 : Fade(old.Familiarity, when - old.Seen, 10);
            int continuity = holding ? Fade(_profile.Persistence, when - t.Shown, 2) : 0;
            int history = _profile.Planning is null ? Math.Clamp(old.Expectation.At(when, 45), -24, 24) :
                acquired == int.MinValue ? 0 : acquired;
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
        NoticeAlternative(attention, order, width, when, suspended, thoughts);
        return new(order, width, state, thoughts, positions);
    }
}
