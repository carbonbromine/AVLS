// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：在同一视图预测可思考时刻，与真实开窗共用意识、反馈、证据寿命和挂心事项的判定。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    [Query("wake", Description = "只预测下一次思考机会，不开窗或写入记忆"), Export]
    private Awakening Wake(PluginQueryContext ctx)
    {
        var a = ctx.States.Get(_attention);
        return NextOpening(ctx, a, Math.Max(ctx.Now.Ticks, a.ReadyAt), out _, out _);
    }

    // 手动开窗在当前时刻检验，自主预测还要考虑最短间隔。只预测动因，不把未来的候选当成已注意。
    private Awakening NextOpening(PluginReadContext ctx, Attention a, long earliest,
        out Selection selection, out Aim[] aims, bool inAction = false, bool reminders = true)
    {
        selection = new([], 0, null);
        aims = [];
        long now = ctx.Now.Ticks;
        if (a.Width == 0) return new("Unconscious", null);
        if (a.Active is { } window && now < window.Until) return new("Window", now);
        if (earliest == long.MaxValue) return new("EndOfTime", null);

        // 1. 按最早可思考时刻检验半开寿命。反馈即使已经没有原对象也要交付。
        aims = LiveAims(ctx);
        selection = Select(ctx, a, aims, earliest);
        var ranked = selection.Ranked;
        if (ranked.Any(c => c.Trace is { Shown: < 0, Salience: >= 85 }))
            return new("Urgent", earliest);
        if (a.Feedback is not null) return new("Feedback", earliest);
        var pause = ctx.States.Get(_pause);
        if (!inAction && pause.Notice.Length > 0) return new("Resumption", earliest);
        if (NewFocus(selection) is { } fresh && (fresh.Weight?.Priority == "Overdue" ||
            ArrivedInFocus(ctx, a, aims, selection, earliest)))
            return new(fresh.Weight?.Priority == "Overdue" ? "Reorient" : "NewImpression", earliest);

        // 2. 打算即使失去对应机会也能独立唤回。主动回顾必须至少还有一条当时仍能看到的线索。
        long reminder = long.MaxValue;
        foreach (var aim in reminders ? aims : [])
        {
            long due = Math.Max(earliest, aim.Due);
            if (due < aim.Until) reminder = Math.Min(reminder, due);
        }
        long revisit = Math.Max(earliest, a.Revisit);
        if (!ranked.Any(c => c.Trace.Until > revisit)) revisit = long.MaxValue;
        long next = Math.Min(reminder, revisit);
        string cause = reminder <= revisit ? "Reminder" : "Revisit";
        if (reminders && NextReturn(pause.Pending, earliest) is { } back && back <= next)
            (cause, next) = ("Return", back);
        if (reminders && ScheduleReview(ctx, pause.Pending, earliest) is { } joint && joint <= next)
            (cause, next) = ("Schedule", joint);
        if (selection.State is { } inner)
        {
            // 3. 暂未进入注意的新刺激只在下一次有竞争机会时唤醒，避免围绕同一落选项频繁开窗。
            long lastUnseen = 0;
            foreach (var c in ranked.Where(c => c.Trace.Shown < 0))
            {
                lastUnseen = Math.Max(lastUnseen, c.Trace.Until);
                long due = Math.Max(earliest, ReconsiderAt(c.Trace));
                if (due < c.Trace.Until && due < next) (cause, next) = ("Reorient", due);
            }
            long pressure = NextPressure(inner, earliest);
            if (pressure < next) (cause, next) = ("Need", pressure);
            // 在办期间可以重新感知，但核销长期目标复盘需要正常规划窗口。
            long review = inAction ? long.MaxValue : NextReview(inner, earliest);
            if (review < next) (cause, next) = ("GoalReview", review);

            // 4. 原焦点消失或注意宽度恢复，可能让短命线索赶在消失前进入注意。
            // 只检查有界的一组真实变化，不按时间轮询，也不写入任何待办。
            if (lastUnseen > earliest && next > earliest)
            {
                var boundaries = ranked.Select(c => c.Trace.Until).Append(RecoveryAt(inner, a))
                    .Where(t => earliest < t && t < next && t < lastUnseen).Distinct().Order();
                foreach (long boundary in boundaries)
                {
                    if (NewFocus(Select(ctx, a, aims, boundary)) is not null)
                        return new("NewImpression", boundary);
                }
            }
        }
        return next == long.MaxValue ? new("Quiet", null) : new(cause, next);
    }

    private static Candidate? NewFocus(Selection selection) =>
        selection.Ranked.Take(selection.Width).FirstOrDefault(c => c.Trace.Shown < 0);

    // 外部恰好把时钟停在某一刻，不应使正在逐渐消退的惯性突然变成新刺激。
    // 未满等待期的弱信号只有在上一次真实竞争机会已经入选，才可以单独唤醒。
    // 有反馈或到期打算等独立动因时仍按本轮实际时刻重排。
    private bool ArrivedInFocus(PluginReadContext ctx, Attention a, Aim[] aims, Selection current, long when)
    {
        if (current.State is not { Last: { } last } state) return true;
        long at = Math.Max(last.At, a.ReadyAt);
        long recovery = RecoveryAt(state, a);
        if (recovery <= when) at = Math.Max(at, recovery);
        foreach (var lane in _lanes)
        {
            var trace = ctx.States.Get(lane.Slot);
            at = Math.Max(at, trace.Received);
            if (trace.Until <= when) at = Math.Max(at, trace.Until);
        }
        return at >= when || NewFocus(Select(ctx, a, aims, at)) is not null;
    }

    // 激活度的整数线性衰减首次低于收窄阈值的准确刻度。身体本来就只能兼顾一项时不增加动因。
    private long RecoveryAt(Inner state, Attention attention)
    {
        var pulse = state.Emotion.Arousal;
        if (pulse.Value < NarrowAt || Math.Min(attention.Width, _profile.Breadth) <= 1) return long.MaxValue;
        long distance = pulse.Value - NarrowAt + 1;
        long elapsed = (distance * ArousalMinutes * TimeSpan.TicksPerMinute + pulse.Value - 1) / pulse.Value;
        return End(pulse.Since, elapsed);
    }
}
