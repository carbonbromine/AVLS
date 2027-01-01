// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：用当下可唯一辨认的机会为主导目标安排条件性步骤，保护本人明确作出的计划编辑。
// ============================================================================

using System.Text;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    private sealed record Approach(Grounding Item, bool Preparation, int Relief, int Confidence,
        int Habit, bool Deferred, int Score, bool Indirect = false, ActionValue? Value = null, bool Recheck = false);
    private sealed record MethodReview(NeedLevel[] Needs, IdentityMoment Self, List<IdentityOption> Available,
        List<ValueOption>? Trades);
    private sealed record Arrangement(Project? Task, string Kind, Approach? Choice);

    private static bool Deferred(Grounding item, Lesson? lesson, Aim[] aims, long now) =>
        lesson?.RetryAt > now || aims.Any(a => a.HoldUntilReminder && a.Shown == 0 && a.Due > now && IsSame(a, item));

    // 只在真实入选的集合中找手段。不能把从前见过的文字、计划余项或将来可能获得的资格当成机会。
    private Approach?[] Routes(Intentions state, List<Grounding> options, string context, long now, Aim[] aims,
        Sequence[] paths, GoalReading[] readings, List<ActionValue> estimates, Suspended[] pending,
        PortfolioDecision? frame, ReflectionMoment? reflection, MethodReview? review = null)
    {
        var routes = _profile.Needs.Select(_ => new List<Approach>()).ToArray();
        foreach (var group in options.GroupBy(g => g.Option.Phrase, StringComparer.Ordinal))
        {
            if (group.Count() != 1) continue;
            var item = group.First();
            int lane = Array.FindIndex(_lanes, l => l.Port.Source == item.Source && l.Port.Topic == item.Topic);
            var lesson = FindLesson(state, item, now);
            int confidence = lesson is null ? 50 : Confidence(lesson, now);
            if (reflection is not null)
                confidence = Calibrate(Temper(confidence), ExpectedEffort(item, lesson, now), reflection);
            int habit = lesson is null ? 0 : Habit(lesson, context, now);
            var paused = pending.SingleOrDefault(x => x.Original.Item == item);
            bool returning = paused is not null;
            bool deferred = Deferred(item, lesson, aims, now) || state.PutAside(item, now) ||
                returning && now == paused!.View.At;
            foreach (var link in _links[lane])
            {
                if (link.Option is null) continue;
                bool prepare = link.Option == item.Option.Prepares;
                if (!prepare && link.Option != item.Option.Key) continue;
                // 可行性和个人习惯会影响选择，间接准备有折扣，同一对象可能同时有直接与间接意义。
                int score = link.Weight + confidence - 50 + habit / 4 - (prepare ? 25 : 0);
                bool rest = deferred || Ineffective(state, _profile.Needs[link.Need].Key, item, now);
                ActionValue? value = null;
                bool recheck = false;
                if (!prepare && _criteria.SingleOrDefault(c => c.Need == link.Need && c.Lane == lane) is { } criterion)
                {
                    var reading = readings.Single(r => r.Need == criterion.Rule.Need);
                    value = Evaluate(criterion, item, reading, lesson, confidence, now, reflection);
                    if (returning) value = CostOfReturning(criterion, value, paused!.View, now, reflection);
                    estimates.Add(value);
                    // 已经按完成预期折算收益，不再为“容易完成”额外加一次分。无量化先验时保留旧判断。
                    score = link.Weight + habit / 4 + value.Net + (value.Delta is null ? confidence - 50 : 0);
                    // 二值变化一旦落空，整数回归可能要到记忆过期才离开零。若当下仍有正向依据，
                    // 至少等一个复盘间隔，再将一次试探列为最后选择。不能抹掉旧样本或凭空预付收益。
                    recheck = !rest && reading.State == "Short" && value is { Delta: 0, Samples: > 0 } &&
                        item.Option.Estimate?.Delta is { } quote && quote * criterion.Direction > 0 &&
                        lesson is not null && now - lesson.At >= _profile.Planning!.ReviewMinutes * TimeSpan.TicksPerMinute;
                    rest |= reading.State == "Met" ||
                        !recheck && value.Delta is { } delta && delta * criterion.Direction <= 0;
                }
                if (returning && value is null)
                    score -= Reentry(_profile.Engagement!.Resumption!, now - paused!.View.At);
                score += ScheduleBias(frame, paused);
                routes[link.Need].Add(new(item, prepare, prepare ? 0 : link.Relief, confidence, habit, rest, score,
                    Value: value, Recheck: recheck));
            }
            foreach (var path in paths.Where(p => p.PauseUntil <= now && SameStep(p.First, item)))
            {
                int index = Array.FindIndex(_profile.Needs, n => n.Key == path.Need);
                int score = confidence + habit / 4 + Math.Min(5, path.Times) * 4;
                routes[index].Add(new(item, true, 0, confidence, habit, deferred, score, Indirect: true));
            }
        }
        if (review is not null)
            CompareMethods(routes, state, review, readings, pending);
        return routes.Select(list => list.OrderBy(a => a.Deferred).ThenBy(a => a.Recheck)
            .ThenBy(a => a.Indirect).ThenByDescending(a => a.Score)
            .ThenBy(a => a.Preparation).ThenBy(a => a.Item.Source, StringComparer.Ordinal)
            .ThenBy(a => a.Item.Topic, StringComparer.Ordinal).ThenBy(a => a.Item.Option.Key, StringComparer.Ordinal)
            .ThenBy(a => a.Item.Option.Target, StringComparer.Ordinal).FirstOrDefault()).ToArray();
    }

    // 与个人便签共用一个 Project。长期目标记住为什么要做，工作计划只保存有依据的近端步骤。
    private Arrangement Arrange(Intentions state, Project? old, PersonalGoal? focus, Approach?[] best, MindMoment moment,
        ReflectionMoment? reflection)
    {
        if (old is { Paused: true } || old is { AutoNeed: null } && Mode(old) != "finished")
            return new(old, old.Paused ? "Paused" : "Personal", null);
        if (focus is null) return new(old is { AutoNeed: null } ? old : null, "NoGoal", null);
        if (state.Resting(focus.Need, moment.At)) return new(null, "Rest", null);

        int index = Array.FindIndex(_profile.Needs, n => n.Key == focus.Need);
        var need = _profile.Needs[index];
        var choice = best[index];
        Project Make(Step[] steps, string note) =>
            new(need.Wish, steps, focus.Progress, false, focus.Until, note, focus.Need);
        if (choice is null || choice.Deferred)
            return new(Make([], ""), choice is null ? "Await" : "RetryLater", null);

        int count = 1;
        if (choice.Item.Option.Repeatable && choice.Value?.Repetitions is > 0 and var times)
            count = (int)Math.Min(6L, times);
        else if (choice.Item.Option.Repeatable && choice.Relief > 0)
        {
            // 将加权上限反解为仍算缓解的最大整数压力。只预想已知可重复的做法，前景变动后重算。
            int limit = (100 * (_profile.Planning!.SettleAt + 1) - 1) / need.Importance;
            int missing = Math.Max(0, moment.Needs[index].Internal - limit);
            count = Math.Clamp((missing + choice.Relief - 1) / choice.Relief, 1, 6);
        }
        Step first = new(choice.Item.Option.Phrase, Identify(choice.Item));
        // 本人写定、暂停的事项在函数开头就已原样返回。只有自己的暂拟长计划可以缩短。
        // 保留原目标差距，下一步的收益和是否值得继续仍需重新核实。
        if (reflection is not null && count > 1)
        {
            var effort = ExpectedEffort(choice.Item, FindLesson(state, choice.Item, moment.At), moment.At);
            int shift = reflection.Adjustment(effort is null ? Completion : TimedCompletion);
            if (shift <= -8 || effort is not null && reflection.Reserve >= 12)
                return new(Make([first], "我想先做一次，看实际结果再排后面。"), "OneStep", choice);
        }
        string kind = choice.Recheck ? "Recheck" : choice.Indirect ? "Learned" :
            choice.Preparation ? "Prepare" : count > 1 ? "Repeat" : "Direct";
        string note = choice.Recheck ? "以前没有见到起色。隔了一阵，可以再试一次，看这回是否有用。" :
            choice.Indirect ? "以前做过这件事后碰到过转机，这回未必也行。" :
            choice.Preparation ? "先做准备，是否有后续机会还要看实际情况。" :
            count > 1 ? "可能要分几次投入，每次都要重新看条件和效果。" : "";
        return new(Make(Enumerable.Repeat(first, count).ToArray(), note), kind, choice);
    }

    // 不替本人作出决定。这里只描述当前关心的方向、已经经历的反馈以及下一项有依据的可能做法。
    private string Explain(Intentions state, PersonalGoal[] goals, PersonalGoal? focus, Arrangement plan, bool review,
        MindMoment moment)
    {
        string Wish(string key) => _profile.Needs.Single(n => n.Key == key).Wish;
        var words = new StringBuilder();
        if (review) words.Append("该重新想想这段时间的安排了。");
        if (state.Last is { Focus.Length: > 0 } last && goals.SingleOrDefault(g => g.Need == last.Focus) is { } prior)
        {
            if (prior.Status == "Eased") words.Append("之前想").Append(Wish(prior.Need)).Append("的心情缓和了。");
            else if (prior.Status == "Expired") words.Append("原先给自己留的时间到了，先放一放。");
            else if (prior.Status == "Background") words.Append("先把原来在意的事搁一搁。");
        }
        if (state.Update is { } update)
        {
            if (update.Kind == "NotStarted") words.Append("上次没有真正试过，还不能判断这办法管不管用。");
            else if (update.Kind == "Interrupted") words.Append("刚才是我自己停下的，现在要按眼前的情况重新安排。");
            else if (update.Kind == "Failed") words.Append("上一次没做成，我对那个办法没那么有把握了。");
            else if (update.Relief > 0) words.Append("上回那次确实让我少挂心了一些。");
        }
        if (focus is not null && plan.Kind != "Rest")
        {
            if (state.Checks.Any(c => c.Need == focus.Need && c.Repeated))
                words.Append("同一个办法做成了几次，还是不舒服，我想换个办法。");
            if (focus.Anticipated && focus.Born == moment.Turn)
                words.Append("再过一阵可能就要着急了，趁现在先做些准备。");
            words.Append("这段时间我打算").Append(Wish(focus.Need)).Append('。');
        }
        if (plan.Choice is { } choice)
        {
            // 自信也可能来自个人倾向。只有该做法本身的经历足够支持时，才能用过去时说出来。
            var own = FindLesson(state, choice.Item, moment.At);
            int learned = own is null ? 50 : Confidence(own, moment.At);
            if (choice.Habit >= 55) words.Append("这种时候我常会想到这个办法。");
            else if (choice.Confidence >= 70) words.Append(learned >= 70 ? "以前有做成的经验。" : "我觉得有些把握。");
            else if (choice.Confidence < 40) words.Append(learned < 40 ? "以往试得不太顺利。" : "我心里还有些没底。");
            words.Append("我可以考虑“").Append(choice.Item.Option.Phrase).Append("”。").Append(plan.Task!.Last);
        }
        else if (plan.Kind == "Await") words.Append("眼下还没想到合适的办法，等有机会再看。");
        else if (plan.Kind == "RetryLater") words.Append("之前的办法先缓缓，看看有没有别的路。");
        else if (plan.Kind == "Rest") words.Append("刚放下手里的安排，过一阵子再想。");
        else if (plan.Kind == "Personal" && plan.Task!.Last.Length > 0)
            words.Append("手里的计划遇了阻碍，我可以自己重排余下的步骤。");
        return words.ToString();
    }
}
