// ============================================================================
// 模块分层：Domain / Mind（Avls.Life.Mind）
// 文件职责：沿真实投递、压力和复查边界观察在办行动。感知、征求表态、结算各有独立生命周期。
// ============================================================================

using System.ComponentModel;
using System.Text;
using Avls.Framework;

namespace Avls.Life.Mind;

public sealed partial class MindPlugin
{
    // 只登记经 Activity 实际占用的原决定。搁置再接回仍是同一次尝试。
    private sealed record Engagement(long FromTurn, long Operation, Grounding Item, long Started, long Checked,
        ActionPulse? Last = null, bool Awaiting = false, bool Stopping = false, bool Reported = false,
        long Away = 0, long? Resumed = null);
    private sealed record WatchState(Engagement? Current);
    private readonly StateRef<WatchState> _watch = StateRef.Define<WatchState>("watch", new(null));

    [Transaction("begin_attempt", Description = "原机会仍有效且有唯一尝试键时登记实际行动"), Export]
    private bool BeginAttempt(PluginTransactionContext ctx, [Description("原做法")] Grounding item,
        [Description("活动发放的尝试键")] long operationKey)
    {
        var a = ctx.States.Get(_attention);
        if (operationKey <= 0 || !IsCurrent(ctx, item) || a.Active is not null ||
            ctx.States.Get(_board).Entries.LastOrDefault()?.Turn != a.Serial ||
            ctx.States.Get(_watch).Current is not null ||
            ctx.States.Get(_pause).Pending.Any(t => t.Active.Operation == operationKey || t.Active.Item == item)) return false;
        ctx.States.Set(_watch, new(new(a.Serial, operationKey, item, ctx.Now.Ticks, ctx.Now.Ticks)));
        return true;
    }

    private void EndEngagement(PluginTransactionContext ctx, PersonalResult result)
    {
        var current = ctx.States.Get(_watch).Current;
        if (current is null && !result.Attempted && !result.Succeeded && !result.Voluntary) return;
        if (current is null || current.Item != result.Item || result.Attempted && current.Operation != result.OperationKey ||
            result.Succeeded && !result.Attempted || current.Stopping != result.Voluntary ||
            result.Voluntary && (!result.Attempted || result.Succeeded))
            throw new InvalidOperationException("反馈与原尝试或中断决定不符。");
        ctx.States.Set(_watch, new(null));
    }

    [Query("watch", Description = "预测在办期间下一次注意或待消费的中断选择"), Export]
    private Awakening Watch(PluginQueryContext ctx, [Description("仅限原行动的参与证据")] ActionPulse pulse) =>
        Checkpoint(ctx, pulse, out _);

    private Awakening Checkpoint(PluginReadContext ctx, ActionPulse pulse, out Selection selection)
    {
        selection = new([], 0, null);
        var a = ctx.States.Get(_attention);
        long now = ctx.Now.Ticks;
        if (_profile.During is not { } policy || a.Width == 0 || now == long.MaxValue ||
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


    [Transaction("attend", Description = "观察原投入和已注意的变化，必要时向本人征求决定"), Export]
    private WatchMoment AttendDuring(PluginTransactionContext ctx, [Description("原参与读数")] ActionPulse pulse)
    {
        long now = ctx.Now.Ticks;
        var wake = Checkpoint(ctx, pulse, out var chosen);
        if (wake.At != now || wake.Cause == "Reconsider" || chosen.State is null ||
            ctx.States.Get(_watch).Current is not { } active ||
            pulse.Effective is < 0 || pulse.Effective > now - active.Started - active.Away ||
            pulse.Effective < active.Last?.Effective || pulse.Passive && (pulse.CanInterrupt || pulse.Engaged))
            throw new InvalidOperationException("途中观察没有对应的真实边界或投入。");
        var a = ctx.States.Get(_attention);
        var selected = chosen.Ranked.Take(chosen.Width).ToArray();
        var inner = Feel(chosen.State, selected, now);
        var levels = Levels(inner, now);
        ctx.States.Set(_inner, Considered(inner, levels));

        // 本轮只有在办表态权。新线索可被记住，不能同时执行其中的新机会。
        List<Experience> present = [];
        List<Grounding> options = [];
        long end = End(now, 1);
        See(ctx, selected, present, options, ref end);
        var memories = ctx.Invoke(new("lc.memory.associate"), new Association([.. present], false))
            .Result.ReadAs<Recollection>();
        bool changed = selected.Any(c => c.Trace.Shown < 0 && c.Trace.Received > active.Started);
        bool ask = pulse.CanInterrupt && (changed ||
            wake.Cause is "Urgent" or "Need" or "Participation" or "Reminder" or "Reassess" or "Return" or "Progress");
        long turn = ask ? checked(a.Serial + 1) : 0;
        var latest = CanRetain(ctx, active, pulse);
        string voice = ProgressWords(active.Item.Option.Phrase, pulse, now, latest);
        var moment = new WatchMoment(turn, active.FromTurn, now, wake.Cause, pulse, chosen.Width,
            selected.Select(c => c.Weight!).ToArray(), inner.Emotion.At(now), Voice: voice)
            { Progress = new(active.Item.Option.Phrase, latest) };
        ctx.States.Set(_watch, new(active with { Checked = now, Last = pulse, Awaiting = ask }));

        Window? choice = null;
        if (ask)
        {
            var (lead, rival) = Compete(levels, inner.Last, now);
            var senses = new StringBuilder();
            string feeling = InnerVoice(lead, rival, levels, moment.Feeling, inner.Last);
            if (feeling.Length > 0) senses.AppendLine(feeling);
            DescribeSenses(ctx, senses, selected, now);
            var aim = Reminder(LiveAims(ctx), options, now, false);
            var status = new StringBuilder(voice).AppendLine();
            DescribeAim(status, now, aim, options);
            DescribeHeld(ctx, status, options, null, ref end, watching: true);
            var recalled = new StringBuilder();
            DescribeHistory(recalled, now, memories.Distant);
            var story = new Narrative(senses.ToString().ReplaceLineEndings("\n"), "",
                recalled.ToString().ReplaceLineEndings("\n"), status.ToString().ReplaceLineEndings("\n"),
                latest is null ? $"现在只决定是否停下。请回答“{ActionChoice.Continue}”或“{ActionChoice.Interrupt}”。" :
                    $"请回答“{ActionChoice.Continue}”、“{ActionChoice.Pause}”或“{ActionChoice.Interrupt}”。");
            choice = new(turn, end, selected.Select(c => c.Index).ToArray(), story, new([], Reminder: aim?.Id ?? 0),
                now, Watching: true, MayPause: latest is not null);
        }
        ctx.States.Set(_attention, a with { Serial = ask ? turn : a.Serial, Active = choice,
            Previous = selected.Select(c => c.Index).ToArray(), ReadyAt = End(now, _rhythm.MinimumPause.Ticks) });
        return moment;
    }

    // 使用可确认的投入与相对时间。避免把预估当成承诺，或把其他可能性排出先后顺序。
    private static string ProgressWords(string phrase, ActionPulse pulse, long now, long? latest)
    {
        string status = pulse.Passive ? "正在等待" : pulse.Engaged ? "正在进行" : "目前没能继续";
        string effort = pulse.Effective is { } done ? $"已经投入{Duration(done)}。" : "";
        if (pulse.Expected - pulse.Effective is > 0 and var remaining)
            effort += $"估计还需投入{Duration(remaining)}。";
        if (latest is { } last) effort += $"可以暂时保留进度。若之后一直能投入，最迟约在{Duration(last - now)}内接回。";
        return $"“{phrase}”{status}。" + effort;
    }

    private static string Duration(long ticks) => ticks < TimeSpan.TicksPerMinute
        ? FormattableString.Invariant($"{ticks / TimeSpan.TicksPerSecond}秒")
        : FormattableString.Invariant($"{ticks / TimeSpan.TicksPerMinute}分{ticks / TimeSpan.TicksPerSecond % 60}秒");

    [Transaction("respond", Description = "只接受本人对仍有效的原参与状态的表态"), Export]
    private bool Respond(PluginTransactionContext ctx, [Description("本次复核")] long turn,
        [Description("实际参与状态")] ActionPulse pulse, [Description("本人选择")] string choice)
    {
        var a = ctx.States.Get(_attention);
        if (a.Active is not { Watching: true } w || w.Number != turn || w.Until <= ctx.Now.Ticks ||
            ctx.States.Get(_watch).Current is not { Awaiting: true } active || !pulse.CanInterrupt || active.Last != pulse ||
            choice is not (ActionChoice.Continue or ActionChoice.Interrupt or ActionChoice.Pause)) return false;
        AcknowledgeReturn(ctx, w);
        if (choice == ActionChoice.Pause)
        {
            if (!w.MayPause || !PutOnHold(ctx, active, pulse)) return false;
        }
        else ctx.States.Set(_watch, new(active with { Awaiting = false, Stopping = choice == ActionChoice.Interrupt }));
        Acknowledge(ctx, w.Focus.Reminder);
        ctx.States.Set(_attention, a with { Active = null });
        return true;
    }
}
