// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：按原行动与主观情境学习长期预期和习惯，仅在真正交付结果的窗口提交。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 每种实际做法只保留一个完成预期，三种主观情境各有一条独立习惯曲线。
    // 前者回答“我预计能否做成”，后者回答“在这种情况下我是否常常这样做”。
    private sealed record Routine(string Context, int Strength, long Since, long Practiced);
    private sealed record Lesson(Step Step, int Attempts, int Successes, int Estimate, long At,
        int Failures, long RetryAt, Routine[] Routines, YieldMemory? Yield = null);
    private sealed record Intentions(PersonalGoal[] Goals, Lesson[] Lessons, LearningEvent? Update,
        PurposeMoment? Last, long RestUntil, Sequence[] Paths, Exploration? Trial, bool Exploring, Unrelieved[] Checks,
        string? RestNeed = null, bool ReviewPending = false, ReturnObservation? Received = null,
        Diversion[]? Diversions = null)
    {
        internal static Intentions Empty => new([], [], null, null, 0, [], null, false, []);
        internal bool Resting(string need, long now) => now < RestUntil && RestNeed == need;
        internal bool PutAside(Grounding item, long now) =>
            Diversions?.Any(d => d.Until > now && d.Item == Identify(item)) == true;
    }

    private static bool ValidPolicy(PlanningPolicy p) =>
        p.FormAt is >= 20 and <= 100 && p.SettleAt >= 0 && p.SettleAt < p.FormAt &&
        p.ReviewMinutes is >= 5 and <= 1440 && p.HorizonDays is >= 1 and <= 30 &&
        p.PracticeMinutes is >= 1 and <= 1440 && p.MemoryDays is >= 2 and <= 90;

    private static string Context(Affect feeling, NeedLevel[] levels) =>
        feeling.Arousal >= NarrowAt ? "Activated" : levels.Any(l => l.Felt >= 50) ? "Uneasy" : "Steady";

    private bool Remembered(Lesson lesson, long now) =>
        now - lesson.At < _profile.Planning!.MemoryDays * TimeSpan.TicksPerDay;

    private int Confidence(Lesson lesson, long now) =>
        50 + Fade(lesson.Estimate - 50, now - lesson.At, _profile.Planning!.MemoryDays * 1440);

    private int Habit(Lesson lesson, string context, long now) =>
        lesson.Routines.FirstOrDefault(r => r.Context == context) is { } routine
            ? Fade(routine.Strength, now - routine.Since, _profile.Planning!.MemoryDays * 1440) : 0;

    private Lesson? FindLesson(Intentions state, Grounding option, long now) =>
        FindLesson(state, new Step(option.Option.Phrase, Identify(option)), now);

    private Lesson? FindLesson(Intentions state, Step step, long now) =>
        state.Lessons.FirstOrDefault(l => l.Step == step && Remembered(l, now));

    // 预判调用此方法只生成一份临时副本。只有真实窗口连同记忆联想成功提交后才生效。
    // 让位后可能已经做过其他事。习惯归到最初决定时的情境，效果作用在现在的需要上。
    private Inner Learn(Inner received, Outcome result, NeedLevel[] before, long now, Attribution? attributed)
    {
        var prior = result.Origin?.Moment ?? received.Last ?? throw new InvalidOperationException("个人结果缺少原决定的主观情境。");
        var state = received.Intentions ?? Intentions.Empty;
        if (!result.Attempted)
        {
            if (result.Success) throw new InvalidOperationException("未尝试的做法没有成功结果。");
            var blocked = new LearningEvent(prior.Turn, result.Decided, result.Settled, result.Step.Phrase,
                "NotStarted", 0, 0, false);
            return received with { Intentions = state with { Update = blocked, Trial = null } };
        }

        var policy = _profile.Planning!;
        var old = FindLesson(state, result.Step, now);
        int confidence = old is null ? 50 : Confidence(old, now);
        int error = (result.Success ? 100 : 0) - confidence;
        int estimate = confidence + error / 2;
        int failures = result.Success ? 0 : Math.Min(7, (old?.Failures ?? 0) + 1);
        long retry = result.Success ? 0 : End(now, (5L << (failures - 1)) * TimeSpan.TicksPerMinute);

        string cue = Context(prior.Feeling, prior.Needs);
        var routines = old?.Routines ?? [];
        var practiced = routines.SingleOrDefault(r => r.Context == cue);
        bool useful = DirectCriterion(result.Lane, result.Option) is null || attributed?.Advanced == true;
        bool reinforce = result.Success && useful && (practiced is null ||
            result.Decided - practiced.Practiced >= policy.PracticeMinutes * TimeSpan.TicksPerMinute);
        // 连续操作仍是可靠性的证据。短时间连做不会反复强化习惯，也不会刷新它的衰退起点。
        if (reinforce || (!result.Success || attributed is { Advanced: false }) && practiced is not null)
        {
            int value = old is null ? 0 : Habit(old, cue, now);
            int strength = reinforce ? value + (100 - value) * 28 / 100 : value / 2;
            var changed = new Routine(cue, strength, now, reinforce ? result.Decided : practiced!.Practiced);
            routines = [.. routines.Where(r => r.Context != cue), changed];
        }
        var learned = new Lesson(result.Step, checked((old?.Attempts ?? 0) + 1),
            checked((old?.Successes ?? 0) + (result.Success ? 1 : 0)), estimate, now, failures, retry, routines,
            attributed?.Memory ?? old?.Yield);
        Lesson[] retained = [.. state.Lessons.Where(l => l.Step != result.Step && Remembered(l, now)).TakeLast(31), learned];
        int relief = before.Sum(l => l.Internal) - Levels(received, now).Sum(l => l.Internal);
        var update = new LearningEvent(prior.Turn, result.Decided, result.Settled, result.Step.Phrase,
            result.Success ? "Succeeded" : "Failed", error, relief, reinforce);

        // 只有尝试时已经存在的相关目标能获得进度。帮助其他目标的准备工作也可留下记录，
        // 但是否缓解由真正的压力另行判断，不根据步骤数推定目标完成。
        var goals = state.Goals.Select(goal =>
        {
            if (!Pursued(goal) || goal.Until <= result.Settled ||
                result.Origin is { } origin && !origin.Goals.Any(g => g.Need == goal.Need && g.Born == goal.Born && Pursued(g)) ||
                !_links[result.Lane].Any(link =>
                _profile.Needs[link.Need].Key == goal.Need && link.Option is not null &&
                (link.Option == result.Option || link.Option == result.Prepares))) return goal;
            return result.Success ? goal with { Progress = checked(goal.Progress + 1) } :
                goal with { Setbacks = checked(goal.Setbacks + 1) };
        }).ToArray();
        var experiences = state with { Lessons = retained, Goals = goals, Update = update, Received = attributed?.Report };
        // 插入的任务与原任务的前半段没有相邻因果关系。
        return received with { Intentions = result.Origin is null ? LearnSequence(experiences, result, before, now)
            : experiences with { Trial = null, Exploring = false } };
    }

    private LearnedApproach[] Learned(Intentions state, string context, long now) =>
        state.Lessons.Where(l => Remembered(l, now)).Select(l =>
        {
            var id = l.Step.Link!;
            return new LearnedApproach(id.Source, id.Topic, id.Key, id.Target, l.Step.Phrase, l.Attempts,
                l.Successes, Confidence(l, now), Habit(l, context, now), l.At, l.RetryAt);
        }).ToArray();

    [Query("purpose", Description = "核对本人当前的经验投影、最近目标与计划调整"), Export]
    private MindPurpose Purpose(PluginQueryContext ctx)
    {
        long now = ctx.Now.Ticks;
        var inner = ctx.States.Get(_inner);
        if (_profile.Planning is null || inner.Intentions is not { } state) return new(now, [], null);
        string context = Context(inner.Emotion.At(now), Levels(inner, now));
        return new(now, Learned(state, context, now), state.Last);
    }
}
