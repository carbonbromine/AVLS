// ============================================================================
// 模块分层：Domain / Dm（Avls.Life.Dm）
// 文件职责：按原尝试分别管理有限的暂停安排。原授权不重复发放，前台可以独立决策，实际控制始终经过 Activity。
// ============================================================================

using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind;

namespace Avls.Life.Dm;

public sealed partial class DmPlugin
{
    private sealed record Reservation(Pending Task, long Revision, string SessionId, long SessionVersion,
        long Effective, long Expected, long FinishBy, long LatestStart);
    private sealed record PauseCheck(Reservation Item, HandoffView State, string Kind, bool Ended = false);
    private sealed record RetainedInput(long OperationKey);
    private sealed record ResumeInput(long Turn, ActionPulse Pulse);
    private sealed record LossInput(long OperationKey, long Turn, string Reason);
    private readonly StateRef<Reservation[]> _shelf = StateRef.Define<Reservation[]>("shelf", []);

    private Decision? DecisionOf(PluginQueryContext ctx, Pending task) =>
        ctx.States.Get(_decisions).SingleOrDefault(d => d.Id == task.Decision);

    private void RemoveDecision(PluginTransactionContext ctx, string decision) =>
        ctx.States.Set(_decisions, ctx.States.Get(_decisions).Where(d => d.Id != decision).ToArray());

    // 即使临时工作早已换了多个键，这一条交接仍须逐项吻合同一个活动、授权、业务会话和投入。
    private PauseCheck? CheckPause(PluginQueryContext ctx)
    {
        // 任一项失效时先处理它，不能让排在前面的有效任务遮住另一项。相同时间按原尝试键稳定排序。
        // 每次核对只释放一个原安排，下一次重读其余证据。互不相关的终态分开提交和记录。
        var held = ctx.States.Get(_shelf);
        if (held.Length == 0) return null;
        return held.Select(x => CheckPause(ctx, x))
            .OrderBy(c => c.Kind == "Held" ? 2 : c.Kind == "Unknown" ? 1 : 0)
            .ThenBy(c => c.Item.LatestStart).ThenBy(c => c.Item.Task.Key).First();
    }

    private PauseCheck CheckPause(PluginQueryContext ctx, Reservation item)
    {
        var p = item.Task;
        var state = ctx.ActivityHandoff(p.Id);
        PauseCheck Unknown() => new(item, state, "Unknown");
        if (state.ActivityId != p.Id || state.Last is not { StepId: "act" } last ||
            last.ActionKey != p.Action || last.OperationKey != p.Key || last.ReceiptRef != item.SessionId ||
            DecisionOf(ctx, p) is not { Remaining: 0, Revoked: false } decision ||
            decision.ExpiresAtTicks < item.FinishBy) return Unknown();

        // 宿主可直接把时钟推进过业务截止点。只有原键的失败凭据可以释放已经自行收尾的会话。
        if (last.Stage == "SessionFailed" && state.Next == "RepairOrRecheck" && state.Revision > item.Revision)
            return new(item, state, ctx.Now.Ticks >= item.FinishBy ? "Expired" : "Changed", true);
        if (state.Next != "Wait" || last.Stage != "Running" || state.CurrentKey != p.Key ||
            state.CurrentStepId != "act" || state.Revision != item.Revision) return Unknown();
        var progress = ctx.ActivityStatus(p.Id);
        if (progress.Phase != Phase.Paused || progress.Revision != item.Revision || progress.OperationKey != p.Key ||
            progress.Participation is not { Engaged: false, Passive: false, Effort: { } effort } participation ||
            effort.Effective != item.Effective || effort.Expected != item.Expected ||
            participation.FinishBy != item.FinishBy || participation.SessionVersion != item.SessionVersion) return Unknown();
        if (ctx.Now.Ticks > item.LatestStart) return new(item, state, "Expired");
        return new(item, state, ctx.Query(new("lc.mind.retained"), new RetainedInput(p.Key)).Result.GetBoolean()
            ? "Held" : "Changed");
    }

    // 先让出正式分配，再从同一草稿读取确认。失败时原表态、原授权、进度和心智均回到提交前。
    private void Pause(PluginTransactionContext ctx, Pending pending, long turn, ActionPulse pulse, HandoffView state)
    {
        var held = ctx.States.Get(_shelf);
        if (held.Length >= ActionAwareness.Maximum || held.Any(x => x.Task.Key == pending.Key || x.Task.Ground == pending.Ground) ||
            pulse.FinishBy is not { } by || !pulse.Engaged ||
            pulse.Effective is not { } saved || pulse.Expected is not { } total || total <= saved ||
            state.Last?.ReceiptRef is not { } session || pulse.SessionVersion is not { } version ||
            by - (total - saved) <= ctx.Now.Ticks)
        {
            ctx.Reject("Stale", "没有得到可保留的原参与证据。");
            return;
        }
        var reply = ctx.ControlActivity(new(Next(ctx), pending.Id, state.Revision, Control.Pause));
        if (!reply.Accepted)
        {
            ctx.Reject("Stale", "暂停未获确认。");
            return;
        }
        var item = new Reservation(pending, reply.Revision, session, version, saved, total, by, by - (total - saved));
        ctx.States.Set(_shelf, [.. held, item]);
        if (CheckPause(ctx, item).Kind != "Held")
        {
            ctx.Reject("Stale", "暂停后的分配或进度与原会话不符。");
            return;
        }
        ctx.States.Set(_held, new(null));
        ctx.States.Set(_review, new(turn, "Paused", pending.Id, pending.Key, pending.Action));
    }

    // 新窗口只能接回这项原工作。中间完成的事情不能变更其截止点、授权次数、目标或尝试键。
    private void Resume(PluginTransactionContext ctx, Reservation parked, long turn, Focus focus, Reading reading)
    {
        var task = parked.Task;
        if (!(focus.Returns?.Contains(task.Ground) ?? (focus.Resumable == task.Ground)) ||
            reading.Route?.Action != task.Action || reading.Quote is not null || reading.Later ||
            CheckPause(ctx, parked).Kind != "Held" ||
            !focus.Items.Contains(task.Ground) || focus.Items.Count(i => i.Option.Phrase == task.Ground.Option.Phrase) != 1)
        {
            ctx.Reject("Stale", "本轮没有唯一可接续的原机会。");
            return;
        }
        var control = ctx.ControlActivity(new(Next(ctx), task.Id, parked.Revision, Control.Resume));
        var status = ctx.ActivityStatus(task.Id);
        if (!control.Accepted || status.Revision != control.Revision || status.OperationKey != task.Key ||
            status.Participation is not { Passive: false, Effort: { } effort } p ||
            effort.Effective != parked.Effective || effort.Expected != parked.Expected)
        {
            ctx.Reject("Stale", "恢复后未能核实原投入。");
            return;
        }
        if (!p.Engaged)
        {
            // 本人想继续，当前容量却不允许。保持原搁置，不能把恢复意愿算成已重新投入。
            var back = ctx.ControlActivity(new(Next(ctx), task.Id, status.Revision, Control.Pause));
            var again = parked with { Revision = back.Revision };
            ctx.States.Set(_shelf, ctx.States.Get(_shelf).Select(x => x.Task.Key == task.Key ? again : x).ToArray());
            if (!back.Accepted || CheckPause(ctx, again).Kind != "Held")
            {
                ctx.Reject("Stale", "恢复受阻，保留原安排。");
                return;
            }
            Reflect(ctx, "眼下腾不出足够的精力接着做，原来的进度还留着。");
            ctx.States.Set(_review, new(turn, "ResumeBlocked", task.Id, task.Key, task.Action));
            return;
        }
        var pulse = new ActionPulse(task.Key, false, true, p.CanInterrupt, effort.Effective, effort.Expected)
            { FinishBy = p.FinishBy, SessionVersion = p.SessionVersion };
        if (p.FinishBy != parked.FinishBy || p.SessionVersion != parked.SessionVersion || status.Phase != Phase.Running ||
            !ctx.Invoke(new("lc.mind.resume"), new ResumeInput(turn, pulse)).Result.GetBoolean())
        {
            ctx.Reject("Stale", "恢复已经失效。");
            return;
        }
        ctx.States.Set(_held, new(task with { Follow = reading.Follow ?? task.Follow }));
        ctx.States.Set(_shelf, ctx.States.Get(_shelf).Where(x => x.Task.Key != task.Key).ToArray());
        ctx.States.Set(_review, new(turn, "Resumed", task.Id, task.Key, task.Action));
    }

    // 放弃是独立的本人控制协议，不能从自然语言片段或猜测的序号推断。多项时即使只看见一项也须点名。
    private void Discard(PluginTransactionContext ctx, long turn, string input, Focus focus, Accepted[] log)
    {
        var text = Statement(input);
        var selected = focus.Returns is { } choices
            ? choices.SingleOrDefault(g => ActionChoice.DiscardFor(g.Option.Phrase) == text)
            : text == ActionChoice.Discard ? focus.Resumable : null;
        if (selected is null || focus.Confirmation is not null || !focus.Items.Contains(selected) ||
            focus.Items.Count(o => o.Option.Phrase == selected.Option.Phrase) != 1 ||
            ctx.States.Get(_shelf).SingleOrDefault(x => x.Task.Ground == selected) is not { } item ||
            CheckPause(ctx, item) is not { Kind: "Held" } check || !EndPause(ctx, check, turn, "Discarded"))
        {
            ctx.Reject("Stale", "只能放弃本轮已辨认的搁置事项。");
            return;
        }
        ctx.States.Set(_log, [.. log.TakeLast(15), new(turn, input, null)]);
    }

    private bool SettlePause(PluginTransactionContext ctx)
    {
        var check = CheckPause(ctx);
        if (check is null || check.Kind == "Held") return true;
        return check.Kind != "Unknown" && EndPause(ctx, check, 0, check.Kind);
    }

    private bool EndPause(PluginTransactionContext ctx, PauseCheck check, long turn, string reason)
    {
        var task = check.Item.Task;
        var result = ctx.ControlActivity(new(Next(ctx), task.Id, check.State.Revision,
            check.Ended ? Control.Withdraw : Control.ReleasePaused));
        if (!result.Accepted) return false;
        var closed = ctx.ActivityHandoff(task.Id);
        if (closed.Next != "Closed" || closed.Last is not { } last || last.OperationKey != task.Key ||
            last.ReceiptRef != check.Item.SessionId ||
            (check.Ended ? last.Stage != "SessionFailed" : last is not { Stage: "Interrupted", Code: "Relinquished" }) ||
            !ctx.Invoke(new("lc.mind.lose_pause"), new LossInput(task.Key, turn, reason)).Result.GetBoolean())
            throw new InvalidOperationException("搁置事项与原会话的终态不符。");

        ctx.States.Set(_shelf, ctx.States.Get(_shelf).Where(x => x.Task.Key != task.Key).ToArray());
        RemoveDecision(ctx, task.Decision);
        // 失去进度后，同一选项的语义已由“接续”变成“新建”。不能把旧问句交给下次解释。
        if (ctx.States.Get(_unclear).Items.Contains(task.Ground))
            ctx.States.Set(_unclear, new(0, 0, "", []));
        // 另一项前台活动可能正等待本人回答或刚好完成，绝不能用后台事件覆盖其交接。
        if (ctx.States.Get(_held).Pending is null)
            ctx.States.Set(_review, new(turn, reason, task.Id, task.Key, task.Action));
        return true;
    }
}
