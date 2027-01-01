// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：提醒与机会分开。惦记旧事能引发一次观察，只有再次进入有限注意才有接续的选择。
// ============================================================================

using System.Text;
using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 先按个人间隔想起，此后逐渐拉开。临近时限提前一次提醒，仍忽略时留到最后可用边界。
    private long? ReturnAt(long now, long latest, int seen, ReflectionMoment? reflection = null)
    {
        if (now >= latest) return null;
        var policy = _profile.Engagement!.Resumption!;
        long interval = (long)policy.RemindMinutes * TimeSpan.TicksPerMinute * (1 << Math.Min(3, seen));
        // 只缩短下一次实际安排的间隔。不能把已遗忘的内容变成定时强制唤醒，也不能延长授权。
        if (reflection is { Earlier: > 0 })
            interval = Math.Max(_rhythm.MinimumPause.Ticks, interval * (100 - reflection.Earlier) / 100);
        long caution = Math.Max(_rhythm.MinimumPause.Ticks, policy.BufferSeconds * TimeSpan.TicksPerSecond);
        long before = latest - caution;
        return Math.Min(End(now, interval), before > now ? before : latest);
    }

    // 必须真正消费相应的主观窗口。查询、重复开窗、换版或服务迟到都不后移提醒。
    private void AcknowledgeReturn(PluginTransactionContext ctx, Window window)
    {
        var state = ctx.States.Get(_pause);
        if (window.Portfolio is { } frame)
        {
            AcknowledgePortfolio(ctx, state, frame, window.Reflection);
            return;
        }
        // 普通窗口展示当前通知。途中仅交付已经失去的旧事项，提交前保留，原样重读不重复消费。
        if (state.Notice.Length != 0 && (!window.Watching || state.Pending.Length == 0))
        {
            state = state with { Notice = "" };
            ctx.States.Set(_pause, state);
        }
        if (state.Pending is not [var held] || held.View.Due is not { } due || window.Opened < due) return;
        int seen = checked(held.View.Reminders + 1);
        var view = held.View with { Reminders = seen, Due = ReturnAt(ctx.Now.Ticks, held.View.LatestStart, seen) };
        ctx.States.Set(_pause, state with { Pending = [held with { View = view }], Last = view });
    }

    // 仍可以看见环境与报价。只收窄互相排斥的做法，不改写提供者原本的版本和选项。
    private static Possibility[] AvailableWhileHeld(Lane lane, Trace trace, Suspended[] held, PendingThought[]? thoughts)
    {
        if (held.Length == 0) return trace.Options;
        var here = held.Where(x => x.Original.Item.Source == lane.Port.Source &&
            x.Original.Item.Topic == lane.Port.Topic).ToArray();
        if (here.Length == 0) return trace.Options;
        // 忘记原进度也不能把同一工作当作新工作再开一份。没有独占位置的端口仍可提供其他选择。
        return trace.Options.Where(option =>
        {
            var task = here.SingleOrDefault(x => x.Original.Item.Version == trace.Version &&
                x.Original.Item.Until == trace.Until && x.Original.Item.Option == option);
            if (task is null) return !lane.Port.RetainsSlot;
            return thoughts is null || thoughts.Any(t => t.Work.OperationKey == task.View.OperationKey && t.Recalled);
        }).ToArray();
    }

    // 只有已想起的原身份和原版本得到注意牵引。它仍可能输给新的强刺激或明确的澄清。
    private int ReturnAttention(Suspended[] held, Grounding item, long now, PendingThought[]? thoughts)
    {
        var task = held.SingleOrDefault(x => x.Original.Item == item);
        if (task is null || now > task.View.LatestStart) return 0;
        if (thoughts is not null)
        {
            var thought = thoughts.Single(t => t.Work.OperationKey == task.View.OperationKey);
            if (!thought.Recalled) return 0;
            return Math.Clamp(thought.Priority / 3 + (thought.Cue.Length > 0 ? 24 : 0), 0, 70);
        }
        long left = task.View.LatestStart - now;
        long buffer = _profile.Engagement!.Resumption!.BufferSeconds * TimeSpan.TicksPerSecond;
        if (left <= buffer) return 48;
        return task.View.Due <= now ? 36 : 0;
    }

    private static string TimeLeft(ResumptionView view, long now)
    {
        long slack = view.LatestStart - now;
        string when = slack <= 0 ? "得立刻接上才有希望做完。" : $"最多还能耽搁{Duration(slack)}。";
        return $"已做{Duration(view.Saved)}，还需投入{Duration(view.Remaining)}。" + when;
    }

    private Grounding? DescribeReturn(PluginReadContext ctx, StringBuilder story, List<Grounding> options,
        bool confirmation, ref long end)
    {
        var state = ctx.States.Get(_pause);
        if (state.Notice.Length != 0) story.AppendLine(state.Notice);
        long now = ctx.Now.Ticks;
        if (state.Pending is not [var held] || now > held.View.LatestStart) return null;
        var view = held.View;
        end = Math.Min(end, End(view.LatestStart, 1));
        bool visible = options.Contains(held.Original.Item) && options.Count(o => o.Option.Phrase == view.Phrase) == 1;
        if (!visible)
        {
            if (view.Due <= now) story.AppendLine($"我还惦记着搁下的“{view.Phrase}”，眼下还没看清能否接着做。");
            return null;
        }
        story.Append($"“{view.Phrase}”上次只做了一部分。").Append(TimeLeft(view, now));
        story.Append($"现在再选“{view.Phrase}”就是接着做，不能另开一份。");
        if (!confirmation) story.Append($"若要彻底丢掉这一份进度，可以单独说“{ActionChoice.Discard}”。");
        story.AppendLine();
        return held.Original.Item;
    }

    private string RecallDuring(PluginReadContext ctx, List<Grounding> options)
    {
        long now = ctx.Now.Ticks;
        var state = ctx.States.Get(_pause);
        // 后台失效后，前台可能在下一次普通开窗前再次搁置。先在已有的复核窗口交付损失，
        // 不单独索取一次模型回答，也不能让新搁置的通知覆盖尚未交付的那一条。
        if (state.Pending is not [var held]) return state.Notice;
        if (now > held.View.LatestStart || held.View.Due > now || held.View.Due is null) return "";
        bool seen = options.Contains(held.Original.Item) && options.Count(o => o.Option.Phrase == held.View.Phrase) == 1;
        return $"我又想起搁置的“{held.View.Phrase}”。" +
            (seen ? TimeLeft(held.View, now) : "现在还没看清能否回去接着做。");
    }
}
