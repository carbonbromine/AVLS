// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：从需要、情感、已见机会和本人经验形成有期限的目标，并安排可核销的复盘时刻。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    private static bool Pursued(PersonalGoal g) => g.Status is "Pursuing" or "Waiting" or "Background";

    private static long NextReview(Inner inner, long earliest)
    {
        if (inner.Intentions is not { } state) return long.MaxValue;
        // 最后一项目标在开窗时可能已经到期。即使原提醒随目标一起退场，尚未消费的复盘仍须保留。
        if (state.ReviewPending) return earliest;
        long at = state.RestUntil > 0 ? state.RestUntil : long.MaxValue;
        foreach (var goal in state.Goals)
        {
            if (Pursued(goal)) at = Math.Min(at, Math.Min(goal.ReviewAt, goal.Until));
            else if (goal.Status == "Expired" && goal.ReviewAt > 0) at = Math.Min(at, goal.ReviewAt);
        }
        return Math.Max(at, earliest);
    }

    // 对已在追求的目标，先在本轮计划快照里展示提前量。本人还没有使用该窗口时，
    // 调度仍保留原时间。消费时采用同一开窗时刻，等待角色回答不能把提前量吃掉。
    private static PersonalGoal[] ProposedReviews(PersonalGoal[] goals, ReflectionMoment? reflection)
    {
        if (reflection is null) return goals;
        long limit = End(reflection.At, reflection.ReviewMinutes * TimeSpan.TicksPerMinute);
        return goals.Select(g => Pursued(g) && g.ReviewAt > limit ? g with { ReviewAt = limit } : g).ToArray();
    }

    // 复盘已发生的依据是本人确实消费了包含目标的观察。重复查询、网络中断、旧窗作废不会推迟检查点。
    private void AcknowledgeReview(PluginTransactionContext ctx, Window window)
    {
        var inner = ctx.States.Get(_inner);
        if (inner.Intentions is not { } state || state.Last?.Turn != window.Number)
            throw new InvalidOperationException("目标复盘与当前轮次不符。");
        int minutes = window.Reflection?.ReviewMinutes ?? _profile.Planning!.ReviewMinutes;
        long due = End(ctx.Now.Ticks, minutes * TimeSpan.TicksPerMinute);
        var goals = ProposedReviews(state.Goals, window.Reflection).Select(g => Pursued(g) && g.ReviewAt <= window.Opened
            ? g with { ReviewAt = Math.Min(g.Until, due) } : g).ToArray();
        ctx.States.Set(_inner, inner with { Intentions = state with { Goals = goals, ReviewPending = false } });
    }

    // 强激活时更看重迫切压力。有把握时更愿意做准备或容忍等待；受挫时更偏向已经见效的办法。
    // 即使目前没有可选做法，强烈或持续的需要仍能成为长期追求。
    private static int GoalScore(NeedLevel need, Affect feeling, Approach? best)
    {
        int strength = need.Strength;
        int urgency = feeling.Arousal * (strength - 50) / 400;
        int valence = feeling.Valence < 0 ? -feeling.Valence * strength / 500 :
            feeling.Valence * (100 - strength) / 600;
        int agency = best is null || best.Preparation ? feeling.Control / 8 : feeling.Control / 16;
        int experience = best is null ? 0 : (best.Confidence - 50) / 4 + (best.Deferred ? -12 : 4);
        return Math.Clamp(strength + urgency + valence + agency + experience, 0, 150);
    }

    // 每项需要至多一条追求。轮号与需要共同标记一段独立历史，缓解后再次出现不会继承旧进度。
    private PersonalGoal[] FormGoals(Intentions state, Inner inner, MindMoment moment, Approach?[] best,
        GoalReading[] readings, ReflectionMoment? reflection, IdentityMoment? self, ValueFrame? values)
    {
        var policy = _profile.Planning!;
        long now = moment.At;
        long review = End(now, (reflection?.ReviewMinutes ?? policy.ReviewMinutes) * TimeSpan.TicksPerMinute);
        List<PersonalGoal> goals = [];
        for (int i = 0; i < moment.Needs.Length; i++)
        {
            var need = moment.Needs[i];
            // 只外推自身会自然积累的需要。看得到一项准备工作时，未来压力才影响此刻的投入意愿。
            int forecast = InternalLevel(inner.Drives[i], i, review) * _profile.Needs[i].Importance / 100;
            int immediate = Math.Clamp(GoalScore(need, moment.Feeling, best[i]) + PriorityShift(self, i, need) +
                Pull(values, need.Key), 0, 150);
            int advance = best[i] is { Preparation: true, Deferred: false } && forecast >= policy.FormAt
                ? Math.Max(0, forecast - need.Strength) / 2 : 0;
            int score = Math.Min(150, immediate + advance);
            var prior = state.Goals.SingleOrDefault(g => g.Need == need.Key);
            var condition = readings.SingleOrDefault(r => r.Need == need.Key);
            if (prior is not null && Pursued(prior))
            {
                // 到期或压力缓解都不等于业务完成。真实进度只由结果学习更新。
                var revised = prior with { Current = need.Strength, Score = score, Forecast = forecast };
                if (now >= prior.Until) goals.Add(revised with { Status = "Expired", ReviewAt = review });
                else if (condition?.State == "Met") goals.Add(revised with { Status = "Achieved", ReviewAt = 0 });
                else if (condition is null && need.Strength <= policy.SettleAt)
                    goals.Add(revised with { Status = "Eased", ReviewAt = 0 });
                else goals.Add(revised with { Status = "Background" });
                continue;
            }
            // 已知满足条件时不重复设立同一目标。证据失效只保留历史，不能把未知误当成失守。
            bool standing = prior?.Status is "Achieved" or "Unverified";
            if (condition?.State == "Met" || standing && condition?.State == "Unknown")
            {
                if (standing) goals.Add(prior! with { Status = condition.State == "Met" ? "Achieved" : "Unverified",
                    Current = need.Strength, Score = score, Forecast = forecast });
                continue;
            }
            if (prior is { Status: "Expired" } && now < prior.ReviewAt)
            {
                goals.Add(prior);
                continue;
            }
            // 曾经亲自追求过的持续目标，重新确认出现缺口后另起一段，不继承旧步数和期限。
            if (!standing && (need.Strength <= policy.SettleAt || score < policy.FormAt)) continue;
            long until = End(now, policy.HorizonDays * TimeSpan.TicksPerDay);
            goals.Add(new(need.Key, moment.Turn, now, until, Math.Min(until, review), need.Strength,
                need.Strength, score, 0, 0, "Background", forecast, !standing && immediate < policy.FormAt));
        }

        // 先根据需要形成目标，再在已经成立且可比较的追求间权衡当下机会。
        WeighOpportunities(goals, best, readings, state, now);
        // 维持承诺有一定好处。复盘时与替代目标重新比较，过去的偏好不永久锁定一个结果。
        var focus = goals.Where(Pursued).OrderBy(g => state.Resting(g.Need, now)).ThenByDescending(g => g.Score +
            (g.Need == state.Last?.Focus && g.ReviewAt > now && state.Update?.Kind != "Interrupted"
                ? _profile.Persistence / 2 : 0))
            .ThenBy(g => g.Since).ThenBy(g => g.Need, StringComparer.Ordinal).FirstOrDefault();
        if (focus is not null)
        {
            int i = Array.FindIndex(moment.Needs, n => n.Key == focus.Need);
            goals[goals.IndexOf(focus)] = focus with
            {
                Status = best[i] is { Deferred: false } && !state.Resting(focus.Need, now) ? "Pursuing" : "Waiting"
            };
        }
        return [.. goals];
    }

    // 不同单位只能比较“本次能弥补多少差距”。以各自最佳做法的平均净值为参照，最多偏移十二分。
    // 不用零填补缺失的数量或成本，也不让暂缓、未知、纯准备或已经达标的选项拉低参照。
    private static void WeighOpportunities(List<PersonalGoal> goals, Approach?[] best, GoalReading[] readings,
        Intentions state, long now)
    {
        var comparable = new List<(int Index, int Net)>();
        foreach (var route in best)
        {
            if (route is not { Deferred: false, Recheck: false, Value: { Delta: not null, EffortTicks: not null } value } ||
                state.Resting(value.Need, now) ||
                !readings.Any(r => r.Need == value.Need && r.State == "Short")) continue;
            int index = goals.FindIndex(g => g.Need == value.Need && Pursued(g));
            if (index >= 0) comparable.Add((index, value.Net));
        }
        int n = comparable.Count;
        if (n < 2) return;
        int total = comparable.Sum(c => c.Net);
        foreach (var (index, net) in comparable)
        {
            int shift = Math.Clamp((net * n - total) / (4 * n), -12, 12);
            var goal = goals[index];
            goals[index] = goal with { Score = Math.Clamp(goal.Score + shift, 0, 150) };
        }
    }

    // 在同一真实窗口形成目标、重排可见步骤并冻结主观文字。绝不从预测分支写工作计划。
    private string Deliberate(PluginTransactionContext ctx, List<Grounding> options, ref long end, PortfolioDecision? frame,
        ReflectionMoment? reflection, SelfPosition[]? positions, bool ordinary,
        out IdentityMoment? self, out ValueFrame? values)
    {
        self = null;
        values = null;
        if (_profile.Planning is null) return "";
        var inner = ctx.States.Get(_inner);
        var moment = inner.Last ?? throw new InvalidOperationException("缺少开窗时的主观评价。");
        var state = inner.Intentions ?? Intentions.Empty;
        long now = moment.At;
        state = state with { Checks = state.Checks.Where(c => StillRelevant(c, state.Goals, now) &&
            HasNotImproved(c, moment.Needs)).ToArray() };
        string cue = Context(moment.Feeling, moment.Needs);
        var paths = AvailablePaths(state, now);
        var readings = ReadCriteria(ctx, state.Goals, now, ref end);
        List<ActionValue> estimates = [];
        self = ConsiderIdentity(ctx, moment.Turn, false, moment.Feeling, moment.Needs, positions);
        var methods = self is null ? null : new MethodReview(moment.Needs, self, [], _profile.Formation is null ? null : []);
        var best = Routes(state, options, cue, now, LiveAims(ctx), paths, readings, estimates,
            ctx.States.Get(_pause).Pending, frame, reflection, methods);
        if (methods is not null) self = methods.Self with { Options = [.. methods.Available] };
        values = WeighValues(ctx, methods, ordinary);
        // 最多提供一条切身的认识。一段具体的两难比同时罗列几个抽象倾向更容易理解。
        if (self is not null && values is { Voice.Length: > 0 }) self = self with { Voice = "" };
        var goals = FormGoals(state, inner, moment, best, readings, reflection, self, values);
        var focus = goals.SingleOrDefault(g => g.Status is "Pursuing" or "Waiting");
        var board = ctx.States.Get(_board);
        var old = CurrentTask(board, now);
        var plan = LeaveRoom(Arrange(state, old, focus, best, moment, reflection), focus, values);
        if (plan.Task is { } task) end = Math.Min(end, task.Until);
        if (focus is not null) end = Math.Min(end, focus.Until);
        bool review = NextReview(inner, now) == now;
        var voice = (values?.Voice ?? "") + (self?.Voice ?? "") + (reflection?.Voice ?? "") +
            Explain(state, goals, focus, plan, review, moment);
        voice += Replan(ctx, moment, options, state, focus, old, plan);
        if (readings.Length != 0)
        {
            var evaluation = new ValueMoment(moment.Turn, now, readings, [.. estimates], state.Received);
            ctx.States.Set(_valuation, evaluation);
            voice += ExplainValue(evaluation, focus, plan.Choice);
        }
        var connections = paths.Select(p => new LearnedPath(p.Need, p.First.Phrase, p.Next.Phrase, p.Times,
            p.At, p.PauseUntil)).ToArray();
        var snapshot = new PurposeMoment(moment.Turn, now, focus?.Need ?? "", cue, ProposedReviews(goals, reflection),
            Learned(state, cue, now), connections, state.Update, plan.Kind,
            plan.Task?.Left.Select(s => s.Phrase).ToArray() ?? [], review, voice);
        ctx.States.Set(_inner, inner with
        {
            Intentions = state with
            {
                Goals = goals, Last = snapshot, Update = null, Received = null,
                RestUntil = state.RestUntil > now ? state.RestUntil : 0,
                Paths = paths, Exploring = CanExplore(focus, plan.Kind, options),
                RestNeed = state.RestUntil > now ? state.RestNeed : null, ReviewPending = review,
                Trial = state.Update is not null ? state.Trial : null
            }
        });
        ctx.States.Set(_board, board with { Task = plan.Task });
        return voice;
    }
}
