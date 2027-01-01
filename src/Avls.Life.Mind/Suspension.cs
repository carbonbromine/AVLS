// ============================================================================
// 模块分层：Domain / Mind（Avls.Life.Mind）
// 文件职责：记得未完的投入与最晚接回时刻。保留、恢复与解除资源都由 DM 核对 Activity。
// ============================================================================

using System.ComponentModel;
using System.Text;
using Avls.Framework;

namespace Avls.Life.Mind;

public sealed partial class MindPlugin
{
    private sealed record Suspended(Engagement Active, long At, long Latest, long? Due, int Reminders);
    private sealed record PauseState(Suspended[] Pending, string Notice);
    private readonly StateRef<PauseState> _pause = StateRef.Define<PauseState>("pause", new([], ""));

    [Query("room", Description = "是否还有位置记住另一份进度"), Export]
    private bool Room(PluginQueryContext ctx) => HasRoom(ctx);

    private bool HasRoom(PluginReadContext ctx) =>
        ctx.States.Get(_pause).Pending.Length < (_profile.During?.Capacity ?? 0);

    [Query("retained", Description = "原进度还在且提供者没有撤回或换版"), Export]
    private bool Retained(PluginQueryContext ctx, [Description("原尝试键")] long operationKey) =>
        ctx.States.Get(_pause).Pending.Any(work => work.Active.Operation == operationKey &&
            StillOffered(ctx, work.Active.Item));

    // 在 DM 发出控制请求前后都会复核。只有确实能保留的进度才进入叙述。
    private long? CanRetain(PluginQueryContext ctx, Engagement active, ActionPulse pulse)
    {
        if (!HasRoom(ctx) || !pulse.CanInterrupt || !pulse.Engaged || pulse.Passive || active.Reported ||
            pulse.FinishBy is not { } by || pulse.SessionVersion is not > 0 || by > active.Item.Until ||
            pulse.Effective is not > 0 || pulse.Expected - pulse.Effective is not (> 0 and var remaining) ||
            !IsCurrent(ctx, active.Item)) return null;
        long latest = by - remaining;
        return latest >= End(ctx.Now.Ticks, _rhythm.MinimumPause.Ticks) ? latest : null;
    }

    private bool PutOnHold(PluginTransactionContext ctx, Engagement active, ActionPulse pulse)
    {
        var state = ctx.States.Get(_pause);
        var board = ctx.States.Get(_board);
        if (CanRetain(ctx, active, pulse) is not { } latest ||
            state.Pending.Any(p => p.Active.Operation == active.Operation || p.Active.Item == active.Item) ||
            board.Entries.LastOrDefault() is not { Outcome.Length: 0 } entry ||
            entry.Turn != (active.Resumed ?? active.FromTurn)) return false;
        long now = ctx.Now.Ticks;
        var work = new Suspended(active, now, latest, ReturnAt(now, latest, 0), 0);
        string notice = $"我暂时搁下了“{active.Item.Option.Phrase}”，还没有做完。";
        ctx.States.Set(_pause, new([.. state.Pending, work], notice));
        ctx.States.Set(_watch, new(null));
        var entries = board.Entries.ToArray();
        entries[^1] = entry with { Outcome = notice };
        ctx.States.Set(_board, board with { Entries = entries });
        return true;
    }

    [Transaction("resume", Description = "本人重新选择相同的进度，核对期间的投入没有凭空增加"), Export]
    private bool ResumeWork(PluginTransactionContext ctx, [Description("本轮决定")] long turn,
        [Description("实际接回读数")] ActionPulse pulse)
    {
        long now = ctx.Now.Ticks;
        var a = ctx.States.Get(_attention);
        var state = ctx.States.Get(_pause);
        if (a.Active is not null || a.Serial != turn || !pulse.Engaged || pulse.Passive ||
            state.Pending.SingleOrDefault(x => x.Active.Operation == pulse.OperationKey) is not { } held ||
            ctx.States.Get(_watch).Current is not null || held.Latest < now || held.Active.Last is not { } original ||
            pulse.Effective != original.Effective || pulse.Expected != original.Expected ||
            pulse.FinishBy != original.FinishBy || pulse.SessionVersion != original.SessionVersion ||
            !IsCurrent(ctx, held.Active.Item)) return false;
        ctx.States.Set(_pause, state with { Pending = state.Pending.Where(x => x != held).ToArray() });
        ctx.States.Set(_watch, new(held.Active with { Checked = now, Awaiting = false, Last = pulse,
            Away = checked(held.Active.Away + (now - held.At)), Resumed = turn }));
        return true;
    }

    [Transaction("lose_pause", Description = "只有实际解除进度才能告知本人已失去它"), Export]
    private bool LosePause(PluginTransactionContext ctx, [Description("原尝试键")] long operationKey,
        [Description("明确放弃的轮号，非本人放弃时为零")] long turn, [Description("已核实的原因")] string reason)
    {
        var a = ctx.States.Get(_attention);
        var state = ctx.States.Get(_pause);
        if (state.Pending.SingleOrDefault(x => x.Active.Operation == operationKey) is not { } held ||
            reason is not ("Discarded" or "Expired" or "Changed") ||
            (reason == "Discarded" ? turn <= 0 || a.Serial != turn || a.Active is not null : turn != 0)) return false;
        string why = reason == "Discarded" ? "我放弃了" : reason == "Expired" ? "我错过了接回时刻，失去了" :
            "先前条件变化，我没能保留";
        string notice = state.Notice + $"{why}“{held.Active.Item.Option.Phrase}”的进度。";
        ctx.States.Set(_pause, new(state.Pending.Where(x => x != held).ToArray(), notice));
        // 不能把当时对“接着做”的确认移给一个同名的新任务。
        if (a.Question is { } q && (q.Proposal.Item == held.Active.Item || q.Proposal.Follow == held.Active.Item))
            a = a with { Question = q with { Until = ctx.Now.Ticks }, Clarify = false };
        if (a.Active is not null) a = a with { Active = null, Revisit = ctx.Now.Ticks };
        ctx.States.Set(_attention, a);
        return true;
    }

    private static bool SameLane(Suspended p, Lane lane) =>
        p.Active.Item.Source == lane.Port.Source && p.Active.Item.Topic == lane.Port.Topic;

    private static Possibility[] AvailableWhileHeld(Lane lane, Trace trace, Suspended[] held)
    {
        if (!lane.Port.RetainsSlot || held.Length == 0) return trace.Options;
        var here = held.Where(p => SameLane(p, lane)).ToArray();
        return here.Length == 0 ? trace.Options : trace.Options.Where(o => here.Any(h =>
            h.Active.Item.Version == trace.Version && h.Active.Item.Until == trace.Until && h.Active.Item.Option == o)).ToArray();
    }

    // 提醒逐渐稀疏。错过的提醒只提示一次，既不排出执行顺序，也不能延长业务时限。
    private long? ReturnAt(long now, long latest, int seen) => now >= latest ? null :
        Math.Min(latest, End(now, _profile.During!.RemindMinutes * TimeSpan.TicksPerMinute * (1L << Math.Min(3, seen))));

    private static long? NextReturn(Suspended[] pending, long earliest) => pending
        .Where(w => w.Due.HasValue && earliest <= w.Latest).Select(w => (long?)Math.Max(earliest, w.Due!.Value)).Min();

    private void AcknowledgeReturn(PluginTransactionContext ctx, Window window)
    {
        if (window.Focus.Confirmation is not null) return;
        var state = ctx.States.Get(_pause);
        if (state.Notice.Length == 0 && !state.Pending.Any(x => x.Due <= window.Opened)) return;
        var pending = state.Pending.Select(x => x.Due <= window.Opened ? x with
        {
            Reminders = x.Reminders + 1, Due = ReturnAt(ctx.Now.Ticks, x.Latest, x.Reminders + 1)
        } : x).ToArray();
        ctx.States.Set(_pause, new(pending, ""));
    }

    private Grounding[]? DescribeHeld(PluginReadContext ctx, StringBuilder story, List<Grounding> options,
        Grounding? confirming, ref long end, bool watching = false)
    {
        var state = ctx.States.Get(_pause);
        if (confirming is not null)
        {
            // 语义核对只再次展示原提议。这里保留其接续资格，不重复提示、不授予其他搁置事项。
            // 原版机会必须仍在本次所见中。DM 还会在实际接回时复查原键、会话版本和有效工时。
            var pending = state.Pending.SingleOrDefault(h => h.Active.Item == confirming);
            if (pending is null || pending.Latest < ctx.Now.Ticks || !options.Contains(confirming) ||
                options.Count(o => o.Option.Phrase == confirming.Option.Phrase) != 1) return null;
            end = Math.Min(end, End(pending.Latest, 1));
            return [confirming];
        }
        if (state.Notice.Length > 0) story.AppendLine(state.Notice);
        long now = ctx.Now.Ticks;
        List<Grounding> returns = [];
        foreach (var held in state.Pending)
        {
            var g = held.Active.Item;
            bool shown = options.Contains(g) && options.Count(x => x.Option.Phrase == g.Option.Phrase) == 1;
            if (held.Latest < now || !shown && !(held.Due <= now)) continue;
            end = Math.Min(end, End(held.Latest, 1));
            story.Append($"我搁下的“{g.Option.Phrase}”最迟约在{Duration(held.Latest - now)}内接回。");
            if (!shown) story.Append("现在能否接上还不清楚。");
            else if (!watching)
            {
                returns.Add(g);
                story.Append($"再选它表示接着做。若决定放弃进度，可以说“{ActionChoice.DiscardFor(g.Option.Phrase)}”。");
            }
            story.AppendLine();
        }
        return returns.Count == 0 ? null : [.. returns];
    }
}
