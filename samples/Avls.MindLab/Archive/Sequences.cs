// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：从相邻的本人实际行动中学习可能的间接路径，缺少结果、仅仅看见和事后猜测都不成立。
// ============================================================================

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    private sealed record Exploration(string Need, long Born, Step First, long Until);
    private sealed record Sequence(string Need, Step First, Step Next, int Times, long At, long PauseUntil);

    // 当前主导方向没有看到任何直接办法，才允许把这次选择当作探索。
    // 连同歧义的做法也计入“已经见过”，避免把消歧错认成某个行为打开了新出路。
    private bool CanExplore(PersonalGoal? goal, string route, List<Grounding> options)
    {
        if (goal is null || route is not ("Await" or "Learned")) return false;
        foreach (var item in options)
        {
            int lane = Array.FindIndex(_lanes, l => l.Port.Source == item.Source && l.Port.Topic == item.Topic);
            if (_links[lane].Any(l => _profile.Needs[l.Need].Key == goal.Need && l.Option == item.Option.Key))
                return false;
        }
        return true;
    }

    // 两端的做法必须仍被本人记得。替换或遗忘其中一端，也会失去以它为依据的联想。
    private Sequence[] AvailablePaths(Intentions state, long now) =>
        state.Paths.Where(p => now - p.At < _profile.Planning!.MemoryDays * TimeSpan.TicksPerDay &&
            FindLesson(state, p.First, now) is not null && FindLesson(state, p.Next, now) is not null).ToArray();

    // 先在尚无手段时真正做成一件事。紧接着的一轮必须亲自选择并做成另一件事，
    // 且第二步确实减轻了原来那个目标的内在压力。跨过复盘周期、另一轮或目标到期均中断联系。
    private Intentions LearnSequence(Intentions state, Outcome result, NeedLevel[] before, long now)
    {
        var prior = state.Last!;
        var focus = state.Goals.SingleOrDefault(g => g.Need == prior.Focus && Pursued(g) && now < g.Until);
        var paths = AvailablePaths(state, now);
        if (focus is null || !result.Success) return state with { Paths = paths, Trial = null };
        var step = result.Step;
        long pause = End(now, _profile.Planning!.ReviewMinutes * TimeSpan.TicksPerMinute);
        var previous = state.Trial;
        if (previous is not null && previous.Need == focus.Need && previous.Born == focus.Born &&
            now < previous.Until && previous.First != step && _links[result.Lane].Any(link =>
                link.Option == result.Option && (link.Relief > 0 ||
                    state.Received is { Relief: > 0 } change && change.Need == focus.Need) &&
                before[link.Need].Internal > 0 &&
                _profile.Needs[link.Need].Key == focus.Need))
        {
            bool Matches(Sequence p) => p.Need == focus.Need && p.First == previous.First && p.Next == step;
            int times = paths.SingleOrDefault(Matches)?.Times ?? 0;
            var learned = new Sequence(focus.Need, previous.First, step, checked(times + 1), now, 0);
            paths = [.. paths.Where(p => !Matches(p)).TakeLast(7), learned];
        }

        Exploration? trial = null;
        if (state.Exploring)
        {
            long limit = End(result.Decided, _profile.Planning.ReviewMinutes * TimeSpan.TicksPerMinute);
            if (now < limit) trial = new(focus.Need, focus.Born, step, Math.Min(focus.Until, limit));
            // 做过一次就先看效果。没有看见下一步，不能把刚才的探索当成可以循环刷新的可靠办法。
            paths = paths.Select(p => p.Need == focus.Need && p.First == step ? p with { PauseUntil = pause } : p).ToArray();
        }
        return state with { Paths = paths, Trial = trial };
    }
}
