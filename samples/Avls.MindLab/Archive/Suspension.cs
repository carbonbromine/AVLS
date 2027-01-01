// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：分别冻结仍未结算的本人投入。恢复原尝试时只接回归属，不覆盖间隔中形成的新认识。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 原情境用于结算、习惯和收益学习。不能把先前的整份认知状态回滚到现在。
    private sealed record DecisionMemory(MindMoment Moment, long Decided, PersonalGoal[] Goals);
    private sealed record OriginSlot(DecisionMemory? Context);
    // 每个原决定保留在自己的状态值中。不能因为一次有四个丰富的主观情境就挤满单值的字节上限。
    private readonly StateRef<OriginSlot>[] _origins = Enumerable.Range(0, PortfolioPolicy.Maximum)
        .Select(i => StateRef.Define<OriginSlot>($"origin_{i}", new(null))).ToArray();

    private sealed record Suspended(Engagement Original, Tracking Measurement, ResumptionView View,
        int Slot, int Value, string Need, int Pressure, long RecalledAt, int? AlternativePressure,
        int Interference = 0, PauseForecast? Prediction = null);
    private sealed record PauseState(Suspended[] Pending, ResumptionView? Last, string Notice);
    private readonly StateRef<PauseState> _pause = StateRef.Define<PauseState>("pause", new([], null, ""));
    private PortfolioPolicy? Portfolio => _profile.Engagement?.Resumption?.Portfolio;
    private int HoldCapacity => Portfolio?.Capacity ?? 1;

    [Query("room", Description = "核对本人是否还容得下新的未完投入，不公开任何记忆内容"), Export]
    private bool HasRoom(PluginQueryContext ctx) => _profile.Engagement?.Resumption is not null &&
        ctx.States.Get(_pause).Pending.Length < HoldCapacity;

    private void Change(PluginTransactionContext ctx, Suspended[] pending, ResumptionView latest, string notice)
    {
        ctx.States.Set(_pause, new(pending, latest, notice));
        if (Portfolio is not null)
            ctx.States.Set(_transitions, [.. ctx.States.Get(_transitions).TakeLast(15), latest]);
    }

    private void Remove(PluginTransactionContext ctx, Suspended item, ResumptionView latest, string notice = "")
    {
        var state = ctx.States.Get(_pause);
        ctx.States.Set(_origins[item.Slot], new(null));
        Change(ctx, state.Pending.Where(x => x.Slot != item.Slot).ToArray(), latest,
            Portfolio is null || state.Last?.Stage == "Paused" ? notice : state.Notice + notice);
    }

    [Query("resumption", Description = "受信核对本人最近一次让出或接回的实际进度"), Export]
    private ResumptionView ProgressOnHold(PluginQueryContext ctx) =>
        ctx.States.Get(_pause).Last ?? new("None", 0, 0, 0, 0, "", 0, 0, 0, 0, null, 0, 0, 0);

    [Query("retained", Description = "原依据仍在且未被换版。失去意识不等于机会撤回"), Export]
    private bool Retained(PluginQueryContext ctx, [Description("原尝试键")] long operationKey) =>
        ctx.States.Get(_pause).Pending.Any(work => work.Original.Operation == operationKey &&
            StillOffered(ctx, work.Original.Item));

    // 在同根控制请求中保存。后续 Activity 未确实停止分配时，DM 必须连同此次消费一起回滚。
    private bool PutOnHold(PluginTransactionContext ctx, Engagement active, WatchMoment moment,
        ReflectionMoment? reflection)
    {
        var saved = ctx.States.Get(_pause);
        var inner = ctx.States.Get(_inner);
        var board = ctx.States.Get(_board);
        var tracker = ctx.States.Get(_tracking);
        var pulse = moment.Pulse;
        long now = ctx.Now.Ticks;
        if (saved.Pending.Length >= HoldCapacity || moment.Pause is not { } option || moment.At != now ||
            saved.Pending.Any(x => x.Original.Operation == active.Operation || x.Original.Item == active.Item) ||
            option.LatestStart < End(now, _rhythm.MinimumPause.Ticks) || !IsCurrent(ctx, active.Item) ||
            pulse.FinishBy != option.FinishBy || pulse.Effective is not { } done || moment.Current!.Effort is not { } left ||
            tracker.Evidence is not null || tracker.Operation != 0 && tracker.Operation != active.Operation ||
            board.Entries.LastOrDefault() is not { Outcome.Length: 0 } entry ||
            entry.Turn != (active.Returned?.Turn ?? active.FromTurn)) return false;

        // 容量有限的近期流水可能在长时间离开后被淘汰。单独保留原决策时的必要归属。
        var memory = active.Origin ?? new DecisionMemory(inner.Last!, entry.At, inner.Intentions!.Goals);
        if (memory.Moment.Turn != active.FromTurn) return false;
        var prior = active.Returned;
        var record = new ResumptionView("Paused", active.FromTurn, moment.Turn, now, active.Operation,
            active.Item.Option.Phrase, done, left, option.FinishBy, option.LatestStart,
            ReturnAt(now, option.LatestStart, 0, reflection), prior?.Reminders ?? 0, checked((prior?.Pauses ?? 0) + 1),
            prior?.Away ?? 0);
        int slot = Array.FindIndex(_origins, s => ctx.States.Get(s).Context is null);
        if (slot < 0) return false;
        ctx.States.Set(_origins[slot], new(memory));
        var task = new Suspended(active with { Origin = null }, tracker, record, slot, moment.Current!.Net, moment.Current!.Need,
            Concern(active.Item, Levels(inner, now)), now, moment.Best?.Other.Pressure,
            Prediction: Portfolio is null ? null : AnticipatePause(reflection));
        string notice = $"我暂时搁下了“{record.Phrase}”，已经做的部分先保留，还没完成。";
        Change(ctx, [.. saved.Pending, task], record, saved.Notice + notice);
        ctx.States.Set(_tracking, Tracking.Empty);
        ctx.States.Set(_watch, new(null, moment));
        ctx.States.Set(_revisit, new(active.FromTurn, moment.Turn, record.Phrase, false, active.Considered, now));
        var entries = board.Entries.ToArray();
        entries[^1] = entry with { Outcome = notice };
        ctx.States.Set(_board, board with { Entries = entries });
        // 探索关联必须是紧邻的两次实际行动。中途让位切断旧联系，不能借后面的成功补写路径。
        ctx.States.Set(_inner, inner with { Intentions = inner.Intentions! with { Trial = null, Exploring = false } });
        return true;
    }

    [Transaction("resume", Description = "本人再次选择原对象，核对保留读数后恢复对同一次尝试的感知"), Export]
    private bool ResumeWork(PluginTransactionContext ctx, [Description("重新选择的窗口")] long turn,
        [Description("复核后的原参与读数")] ActionPulse pulse)
    {
        long now = ctx.Now.Ticks;
        var a = ctx.States.Get(_attention);
        if (a.Active is not null || a.Serial != turn || !pulse.Engaged ||
            ctx.States.Get(_pause).Pending.SingleOrDefault(x => x.Original.Operation == pulse.OperationKey) is not { } held ||
            ctx.States.Get(_origins[held.Slot]).Context is not { } origin || origin.Moment.Turn != held.View.FromTurn ||
            ctx.States.Get(_watch).Current is not null || ctx.States.Get(_tracking).Operation != 0 ||
            held.View.LatestStart < now || held.Original.Operation != pulse.OperationKey || pulse.Passive ||
            pulse.Effective != held.View.Saved || pulse.Expected - pulse.Effective != held.View.Remaining ||
            !IsCurrent(ctx, held.Original.Item)) return false;

        var record = Leave(held.View, now, "Resumed", turn);
        var reversal = RecordReversal(ctx, held);
        ReviewSwitch(ctx, held, reversal);
        if (Portfolio is not null) ctx.States.Set(_lastAttempt, pulse.OperationKey);
        Remove(ctx, held, record);
        var active = held.Original with
        {
            Origin = origin,
            Last = pulse, Checked = now, Awaiting = false, Stopping = false,
            Visible = null, Considered = null, Reviewed = 0, Returned = record, Reversal = reversal
        };
        ctx.States.Set(_watch, new(active, null));
        if (held.Measurement.Operation != 0)
        {
            // 只承认暂停时已经实测的部分，禁止用中间经过的时间补齐投入。
            ctx.States.Set(_tracking, held.Measurement with { Started = now - record.Saved });
        }
        var inner = ctx.States.Get(_inner);
        ctx.States.Set(_inner, inner with { Intentions = inner.Intentions! with { Trial = null, Exploring = false } });
        return true;
    }

    private static ResumptionView Leave(ResumptionView item, long now, string stage, long turn) =>
        item with { At = now, Turn = turn, Stage = stage, Due = null, Away = checked(item.Away + (now - item.At)) };

    [Transaction("lose_pause", Description = "原任务已确认放弃或失效，单独交付损失，不能覆盖前台结果"), Export]
    private bool LosePause(PluginTransactionContext ctx, [Description("原尝试键")] long operationKey,
        [Description("本人明确放弃的轮号，无主动表态时为零")] long turn,
        [Description("已核对的放弃、换版或过期")] string reason)
    {
        var a = ctx.States.Get(_attention);
        if (ctx.States.Get(_pause).Pending.SingleOrDefault(x => x.Original.Operation == operationKey) is not { } held ||
            reason is not ("Discarded" or "Expired" or "Changed") ||
            (reason == "Discarded" ? turn <= 0 || a.Serial != turn || a.Active is not null : turn != 0)) return false;
        var record = Leave(held.View, ctx.Now.Ticks, reason, turn);
        string why = reason == "Discarded" ? "我决定放弃" : reason == "Expired" ? "我错过了接着做的时间，失去了" :
            "先前的条件已经变化，我没能保留";
        string notice = $"{why}“{record.Phrase}”的进度，这一次没有做完。";
        Remove(ctx, held, record, notice);
        // 原报价在旧进度丢失后仍可能同名同版。即使尚未开确认窗口，也必须让涉及旧进度的
        // 提问失效，不能把“接着做”的确认挪给新任务。无关前台反馈和提问照常交付。
        if (a.Question is { } q && (q.Proposal.Item == held.Original.Item || q.Proposal.Follow == held.Original.Item))
            a = a with { Question = q with { Until = ctx.Now.Ticks }, Clarify = false };
        if (a.Active is not null) a = a with { Active = null, Revisit = ctx.Now.Ticks };
        ctx.States.Set(_attention, a);
        return true;
    }

    private void LastReturn(PluginTransactionContext ctx, Engagement engagement, PersonalResult result)
    {
        if (engagement.Returned is not { } resumed) return;
        var record = resumed with { Stage = result.Succeeded ? "Completed" : result.Voluntary ? "Stopped" : "Failed",
            At = ctx.Now.Ticks };
        var state = ctx.States.Get(_pause);
        Change(ctx, state.Pending, record, state.Notice);
    }
}
