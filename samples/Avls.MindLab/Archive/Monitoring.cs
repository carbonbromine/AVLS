// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：沿真实投递、压力和复查边界观察在办行动。感知、征求表态、结算各有独立生命周期。
// ============================================================================

using System.ComponentModel;
using System.Text;
using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    private sealed record Engagement(long FromTurn, long Operation, Grounding Item, long Started,
        long Checked, ActionPulse? Last = null, bool Awaiting = false, bool Stopping = false,
        Hint? Visible = null, long Reviewed = 0, Hint? Considered = null,
        DecisionMemory? Origin = null, ResumptionView? Returned = null, Reversal? Reversal = null,
        SelfForecast? Forecast = null, IdentityOrigin? Choice = null, ValueTrade? Trade = null);
    private sealed record Diversion(Binding Item, long Until);
    private sealed record WatchState(Engagement? Current, WatchMoment? Last);
    private readonly StateRef<WatchState> _watch = StateRef.Define<WatchState>("watch", new(null, null));

    private void BeginEngagement(PluginTransactionContext ctx, Grounding item, long key)
    {
        if (_profile.Engagement is null) return;
        var turn = ctx.States.Get(_attention).Serial;
        if (ctx.States.Get(_watch).Current is not null || ctx.States.Get(_inner).Last?.Turn != turn)
            throw new InvalidOperationException("在办感知必须绑定唯一的原决定。");
        if (Portfolio is not null) ctx.States.Set(_lastAttempt, key);
        ctx.States.Set(_watch, new(new(turn, key, item, ctx.Now.Ticks, ctx.Now.Ticks,
            Forecast: ForecastSelf(ctx, item, key, turn), Choice: BindChoice(ctx, item, key, turn),
            Trade: BindTrade(ctx, item, key, turn)), null));
    }

    private void EndEngagement(PluginTransactionContext ctx, PersonalResult result)
    {
        if (_profile.Engagement is not { } policy) return;
        var state = ctx.States.Get(_watch);
        if (state.Current is not { } current)
        {
            if (result.Attempted || result.Voluntary) throw new InvalidOperationException("缺少本次参与依据。");
            return;
        }
        if (current.Item != result.Item || result.Attempted && current.Operation != result.OperationKey ||
            current.Stopping != result.Voluntary || result.Voluntary && (!result.Attempted || result.Succeeded))
            throw new InvalidOperationException("行动反馈与本人原来的尝试或中断决定不符。");
        ReviewOutcome(ctx, current, result);
        RememberChoice(ctx, current, result);
        RememberTrade(ctx, current, result);
        LastReturn(ctx, current, result);
        ctx.States.Set(_watch, state with { Current = null });
        if (current.Reviewed > 0)
            ctx.States.Set(_revisit, new(current.FromTurn, current.Reviewed, current.Item.Option.Phrase,
                result.Voluntary, current.Considered, ctx.Now.Ticks));
        if (!result.Voluntary) return;

        // 只影响本人的后续建议。换了名称仍按身份识别，撤销或换版不能靠这里重新取得机会。
        long now = ctx.Now.Ticks;
        var inner = ctx.States.Get(_inner);
        var plans = inner.Intentions!;
        var id = Identify(result.Item);
        Diversion[] held = [.. (plans.Diversions ?? []).Where(d => d.Until > now && d.Item != id).TakeLast(7),
            new(id, End(now, policy.RetryMinutes * TimeSpan.TicksPerMinute))];
        ctx.States.Set(_inner, inner with { Intentions = plans with { Diversions = held } });
    }

    [Query("watch", Description = "预测在办期间下一次注意或待消费的中断选择"), Export]
    private Awakening Watch(PluginQueryContext ctx, [Description("仅限原行动的参与证据")] ActionPulse pulse) =>
        Checkpoint(ctx, pulse, out _);

    private Awakening Checkpoint(PluginReadContext ctx, ActionPulse pulse, out Selection selection)
    {
        selection = new([], 0, null);
        var a = ctx.States.Get(_attention);
        long now = ctx.Now.Ticks;
        if (_profile.Engagement is not { } policy || a.Width == 0 || now == long.MaxValue ||
            ctx.States.Get(_watch).Current is not { } active || active.Operation != pulse.OperationKey ||
            active.Stopping) return new("Quiet", null);
        if (active.Awaiting && active.Last == pulse && a.Active is { Watching: true } window && now < window.Until)
            return new("Reconsider", now);

        // 新出现的强烈刺激和停止投入只受最短认知间隔约束。普通变化合并，防止频繁
        // 换版或外界把长区间切小后造成额外的唤醒。读根时不写入注意或目标。
        long ready = Math.Max(now, a.ReadyAt);
        bool changed = active.Last is { } last
            ? pulse.Engaged != last.Engaged || pulse.CanInterrupt != last.CanInterrupt
            : !pulse.Passive && !pulse.Engaged;
        bool urgent = _lanes.Any(l => ctx.States.Get(l.Slot) is { Shown: < 0, Salience: >= 85 } t &&
            t.Until > ready);
        long ordinary = Math.Max(a.ReadyAt, End(active.Checked, policy.QuietSeconds * TimeSpan.TicksPerSecond));
        // 如果等到普通间隔结束就已来不及再次选择，允许提前竞争。仍须在有限注意内获选，
        // 不可仅凭某条未入选线索的截止点直接向模型暴露其内容或发起中断。
        bool fleeting = ready < ordinary && _lanes.Any(l => ctx.States.Get(l.Slot) is { Shown: < 0, Options.Length: > 0 } t &&
            t.Until > End(ready, _rhythm.MinimumPause.Ticks) && t.Until <= End(ordinary, _rhythm.MinimumPause.Ticks));
        // 最晚仍能接回的机会不应被普通合并间隔吞掉。每个新决定仍服从相邻窗口的最小间隔。
        long gate = changed || urgent || fleeting || active.Awaiting ? a.ReadyAt : ordinary;
        if (pulse.CanInterrupt && NextReturn(ctx.States.Get(_pause).Pending, ready) is { } back)
            gate = Math.Min(gate, Math.Max(back, a.ReadyAt));
        if (pulse.CanInterrupt && ScheduleReview(ctx, ctx.States.Get(_pause).Pending, ready) is { } joint)
            gate = Math.Min(gate, joint);
        long earliest = Math.Max(ready, gate);
        if (earliest == long.MaxValue) return new("Quiet", null);
        long due = Math.Max(earliest, End(active.Checked, policy.ReviewMinutes * TimeSpan.TicksPerMinute));
        // 定期查看是最后的保底。若压力越线、提醒或急讯恰好同刻到达，必须保留真实动因，
        // 否则会按无变化处理并核销这次尚未让本人表态的需要。
        var during = a with { Active = null, Revisit = long.MaxValue, ReadyAt = gate };
        var next = NextOpening(ctx, during, earliest, out selection, out _, inAction: true, reminders: pulse.CanInterrupt);
        if (active.Awaiting) return new("Reassess", earliest);
        if (changed) return new("Participation", earliest);
        if (next.At is { } at && at <= due) return next;
        return new("Progress", due);
    }

    [Transaction("attend", Description = "按原参与证据感受当前情况，必要时开放当前允许的取舍"), Export]
    private WatchMoment AttendDuring(PluginTransactionContext ctx, [Description("原尝试的参与证据")] ActionPulse pulse)
    {
        var state = ctx.States.Get(_watch);
        long now = ctx.Now.Ticks;
        var wake = Checkpoint(ctx, pulse, out var chosen);
        if (wake.At != now || wake.Cause == "Reconsider" || chosen.State is null || state.Current is not { } active ||
            pulse.Effective is < 0 || pulse.Effective > now - active.Started - (active.Returned?.Away ?? 0) || pulse.Effective < active.Last?.Effective ||
            pulse.Passive && (pulse.CanInterrupt || pulse.Engaged))
            throw new InvalidOperationException("途中观察没有对应的真实边界或投入。");
        var a = ctx.States.Get(_attention);
        var selected = chosen.Ranked.Take(chosen.Width).ToArray();
        var inner = Feel(chosen.State, selected, now);
        var levels = Levels(inner, now);
        ctx.States.Set(_inner, Considered(inner, levels));

        // 感受真正进入焦点才写记忆。一次观察既不取代原决定，也不自动授予任何新机会。
        List<Experience> present = [];
        List<Grounding> options = [];
        long end = End(now, 1);
        See(ctx, selected, present, options, ref end, chosen.Thoughts);
        var reflection = ReflectOnSelf(ctx, checked(a.Serial + 1), Context(inner.Emotion.At(now), levels), true);
        var frame = ConsiderReturns(ctx, chosen, options, checked(a.Serial + 1), true, reflection, pulse);
        var memories = ctx.Invoke(new("lc.memory.associate"), new Association([.. present], false))
            .Result.ReadAs<Recollection>();
        var self = ConsiderIdentity(ctx, checked(a.Serial + 1), true, inner.Emotion.At(now), levels, chosen.Positions);
        var comparison = Compare(ctx, active, pulse, inner, levels, options, frame, reflection, self, out var values);
        if (self is not null && values is { Voice.Length: > 0 }) self = self with { Voice = "" };
        var best = comparison.Best;
        // 无变化的定时检查不会反复请模型作相同选择。出现新的竞争办法、倾向跨界、
        // 突发感受、内在压力变化、到期提醒或投入受阻时，把取舍留给本人。
        bool changed = state.Last is { } old && (old.Best?.AtRisk != best?.AtRisk ||
            old.PreferSwitch != comparison.Switch || old.Pause?.Preferred != comparison.Pause?.Preferred);
        bool newStimulus = selected.Any(c => c.Trace.Shown < 0 && c.Trace.Received > active.Started &&
            (c.Trace.Tone != 0 || c.Trace.Options.Length != 0));
        bool ask = pulse.CanInterrupt && (wake.Cause is "Urgent" or "Need" or "Participation" or "Reminder" or "Reassess" or "Return" or "Schedule" ||
            newStimulus || changed || state.Last is null && (comparison.Switch || best?.AtRisk == true));
        long turn = ask ? checked(a.Serial + 1) : 0;
        var policy = _profile.Engagement!;
        var visiblePulse = policy.Resumption is null ? pulse with { FinishBy = null, SessionVersion = null } : pulse;
        var moment = new WatchMoment(turn, active.FromTurn, now, wake.Cause, visiblePulse, chosen.Width,
            selected.Select(c => c.Weight!).ToArray(), inner.Emotion.At(now), comparison.Current, best,
            comparison.Friction, policy.Margin, comparison.Switch, comparison.Voice) { Pause = comparison.Pause };
        var visible = best is null ? null : Hint.From(options.Single(o => o.Option.Phrase == best.Other.Phrase));
        var watching = active with { Checked = now, Last = pulse, Awaiting = ask, Visible = visible };
        ctx.States.Set(_watch, new(watching, moment));

        Window? choice = null;
        if (ask)
        {
            var (lead, rival) = Compete(levels, inner.Last, now);
            var senses = new StringBuilder();
            string feeling = InnerVoice(lead, rival, levels, moment.Feeling, inner.Last);
            if (feeling.Length > 0) senses.AppendLine(feeling);
            DescribeSenses(senses, selected, now);
            var aim = Reminder(LiveAims(ctx), options, now, false);
            string reminder = aim is null ? "" : $"还有一件挂心的事到了该考虑的时候了，我曾想“{aim.Phrase}”。";
            if (frame is null) reminder += RecallDuring(ctx, options);
            else
            {
                var details = new StringBuilder();
                DescribePortfolio(ctx, details, frame, false, ref end);
                reminder += details.ToString().ReplaceLineEndings("\n");
            }
            var recalled = new StringBuilder();
            DescribeHistory(recalled, now, memories.Distant);
            var story = new Narrative(senses.ToString().ReplaceLineEndings("\n"), "",
                recalled.ToString().ReplaceLineEndings("\n"), (values?.Voice ?? "") + (self?.Voice ?? "") +
                (reflection?.Voice ?? "") + comparison.Voice + reminder + "\n",
                moment.Pause is null ? $"现在只决定是否停下。请回答“{ActionChoice.Continue}”或“{ActionChoice.Interrupt}”。" :
                    $"请回答“{ActionChoice.Continue}”、“{ActionChoice.Pause}”或“{ActionChoice.Interrupt}”。");
            choice = new(turn, end, selected.Select(c => c.Index).ToArray(), story, new([], Reminder: aim?.Id ?? 0),
                now, Watching: true, Portfolio: frame, Reflection: reflection, Identity: self, Values: values);
        }
        ctx.States.Set(_attention, a with { Serial = ask ? turn : a.Serial, Active = choice,
            Previous = selected.Select(c => c.Index).ToArray(), ReadyAt = End(now, _rhythm.MinimumPause.Ticks) });
        return moment;
    }

    [Transaction("respond", Description = "仅绑定本次行动复核，不消费普通行动窗口或改动个人计划"), Export]
    private bool Respond(PluginTransactionContext ctx, [Description("本人复核窗口")] long turn,
        [Description("重新读取的参与证据")] ActionPulse pulse, [Description("本次窗口允许的原句")] string choice)
    {
        var a = ctx.States.Get(_attention);
        var state = ctx.States.Get(_watch);
        if (a.Active is not { Watching: true } w || w.Number != turn || w.Until <= ctx.Now.Ticks ||
            state.Current is not { Awaiting: true } active || state.Last?.Turn != turn ||
            !pulse.CanInterrupt || active.Last != pulse) return false;
        if (choice is not (ActionChoice.Continue or ActionChoice.Interrupt or ActionChoice.Pause)) return false;
        var response = active with { Awaiting = false, Stopping = choice == ActionChoice.Interrupt,
            Reviewed = turn, Considered = active.Visible };
        AcknowledgeReturn(ctx, w);
        if (choice == ActionChoice.Pause)
        {
            if (!PutOnHold(ctx, response, state.Last, w.Reflection)) return false;
        }
        else
        {
            ctx.States.Set(_watch, state with { Current = response });
        }
        AcceptReflection(ctx, w);
        AcceptIdentity(ctx, w);
        Acknowledge(ctx, w.Focus.Reminder);
        ctx.States.Set(_attention, a with { Active = null });
        return true;
    }
}
