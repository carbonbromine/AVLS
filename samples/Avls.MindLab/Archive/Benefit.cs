// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：比较行动前后本人重新感到的不适，让反复做成但未见缓解的手段暂时让位。
// ============================================================================

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 只跟踪同一段追求最近一种未见好转的办法。到期、换目标或看到好转就释放。
    private sealed record Unrelieved(string Need, long Born, Step Method, int Signal, int Felt, long Until, bool Repeated);

    private static bool StillRelevant(Unrelieved item, PersonalGoal[] goals, long now) =>
        now < item.Until && goals.Any(g => g.Need == item.Need && g.Born == item.Born && Pursued(g) && now < g.Until);

    // 真实完成能提高“做得成”的预期。能否解决原来的不适，需要本人在结果交付时
    // 再次注意到同一来源、同一主题的新版本。没有感知不能推断成没有好转。
    private Inner CompareBenefit(Inner inner, Candidate[] chosen, long now)
    {
        // 中途还做过别的事时，接回那一刻的感觉不能替代最初的对照。计量收益仍按原键处理。
        if (inner.Intentions is not { Update.Kind: "Succeeded" } state || inner.Last is not { } prior ||
            prior.Turn != state.Update.FromTurn) return inner;
        long interval = _profile.Planning!.ReviewMinutes * TimeSpan.TicksPerMinute;
        if (now - state.Update.Decided >= interval) return inner;
        var step = state.Lessons[^1].Step;
        var id = step.Link!;
        int lane = Array.FindIndex(_lanes, l => l.Port.Source == id.Source && l.Port.Topic == id.Topic);
        var remaining = state.Checks.Where(c => StillRelevant(c, state.Goals, now)).ToList();
        foreach (var effect in _links[lane].Where(l => l.Option == id.Key && l.Relief == 0))
        {
            var before = prior.Needs[effect.Need];
            var goal = state.Goals.SingleOrDefault(g => g.Need == before.Key && Pursued(g) && now < g.Until);
            if (goal is null || before.Felt <= 0) continue;
            foreach (var item in chosen)
            {
                var trace = item.Trace;
                var port = _lanes[item.Index].Port;
                if (trace.Shown >= 0 || trace.Received < state.Update.Settled ||
                    !prior.Selected.Any(w => w.Source == port.Source && w.Topic == port.Topic)) continue;
                var sensation = _links[item.Index].SingleOrDefault(l => l.Need == effect.Need && l.Option is null);
                if (sensation is null) continue;
                int felt = -inner.History[item.Index].Tone * sensation.Weight / 100;
                if (felt != before.Felt) continue;

                // 多条线路同时描述同一不适时，每个结果至多比较一次。
                var last = remaining.SingleOrDefault(c => c.Need == goal.Need);
                remaining.RemoveAll(c => c.Need == goal.Need);
                int current = -trace.Tone * sensation.Weight / 100;
                if (current >= felt)
                    remaining.Add(new(goal.Need, goal.Born, step, item.Index, current, End(now, interval),
                        last?.Method == step && last.Signal == item.Index));
                break;
            }
        }
        return inner with { Intentions = state with { Checks = [.. remaining] } };
    }

    // 外界好转也可以解除这个暂缓条件。没有已核实行动时不为好转归功。
    private static bool HasNotImproved(Unrelieved check, NeedLevel[] needs) =>
        needs.Any(n => n.Key == check.Need && n.Felt >= check.Felt);

    private static bool Ineffective(Intentions? state, string need, Grounding item, long now) =>
        state is not null && state.Checks.Any(c => c.Repeated && c.Need == need &&
            SameStep(c.Method, item) && StillRelevant(c, state.Goals, now));
}
