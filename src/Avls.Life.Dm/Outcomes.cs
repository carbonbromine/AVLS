// ============================================================================
// 模块分层：Domain / Dm（Avls.Life.Dm）
// 文件职责：核对 Activity 交接与真实尝试，区分接纳、持续、失败、未知和终结。
// ============================================================================

using Avls.Framework;
using Avls.Life.Activity;

namespace Avls.Life.Dm;

public sealed partial class DmPlugin
{
    [Query("inspect", Description = "读取调度侧的最近一次判定"), Export]
    private Review Inspect(PluginQueryContext ctx) => ctx.States.Get(_review);

    // 两个核对入口都可能触发业务方拒绝释放。整根回滚，保留在办关系，等待受信侧复核。
    [Transaction("prepare", Modes = Access.Execute, Consumable = true, Description = "核对在办安排后按需开窗"), Export]
    private bool Prepare(PluginTransactionContext ctx)
    {
        if (!SettlePause(ctx) || CheckPause(ctx) is { Kind: not "Held" }) return false;
        Settle(ctx);
        DiscardStale(ctx);
        if (ctx.States.Get(_held).Pending is not { } pending)
            return ctx.Invoke(new("lc.mind.open")).Result.GetBoolean();
        var current = ctx.States.Get(_review);
        if (current.Stage is "OperatorReview" or "Unconfirmed") return false;
        var check = Assess(ctx, pending, current);
        var wake = During(ctx, pending, check);
        if (wake?.At != ctx.Now.Ticks) return false;
        return wake.Cause == "Reconsider" || SenseAction(ctx).Moment is { Turn: > 0 };
    }

    [Transaction("reconcile", Modes = Access.Execute, Consumable = true, Description = "单独核对安排，不提前编码新经历"), Export]
    private Review Reconcile(PluginTransactionContext ctx)
    {
        if (!SettlePause(ctx)) return ctx.States.Get(_review) with { Stage = "OperatorReview" };
        Settle(ctx);
        DiscardStale(ctx);
        return ctx.States.Get(_review);
    }

    // 预测与写入使用同一判定。外部只能读取建议，不能提供判定、回执或阶段作为结算输入。
    private sealed record Assessment(HandoffView State, Review Report, bool Release, long? Deadline = null);

    private Assessment Assess(PluginQueryContext ctx, Pending pending, Review report)
    {
        var state = ctx.ActivityHandoff(pending.Id);
        var last = state.Last;
        Review Note(string stage) => report with
            { Stage = stage, OperationKey = pending.Key > 0 ? pending.Key : state.CurrentKey ?? last?.OperationKey ?? 0 };

        // 1. 未确认、失去视野和需人工干预都不能自动换键。保持在办关系，供后续只读复核。
        if (state.Next is "Hidden" or "Reconcile" or "OperatorReview" ||
            last is not null && (last.StepId != "act" || last.ActionKey != pending.Action ||
                pending.Key > 0 && last.OperationKey != pending.Key))
        {
            return new(state, Note(state.Next == "OperatorReview" ? "OperatorReview" : "Unconfirmed"), false);
        }
        // 一名角色只有一个前台位置。若尚未开始就因硬条件卡住，继续占住它可能使角色
        // 永远无法选择解除障碍的动作。已实际开始的会话则等待提供者按投入或超时结算。
        bool blocked = state.Next == "Wait" && last is null && pending.Key == 0 &&
            ctx.ActivityStatus(pending.Id) is { Phase: Phase.Waiting, Reason: "Resources" };
        // 启动和持续参与都受原委托约束。即使暂时没有资源获配，驱动也须在委托失效时回来核对。
        // 已经受理的被动过程由提供方持有，只能等原键结果，不能把委托到期当作已撤销订单。
        long? deadline = last?.Stage == "Accepted" ? null : DecisionOf(ctx, pending) is { } d
            ? Math.Min(d.ExpiresAtTicks, pending.Ground.Until) : ctx.Now.Ticks;
        if (!blocked && state.Next == "Wait" && (deadline is null || ctx.Now.Ticks < deadline))
            return new(state, Note(last?.Stage ?? "Waiting"), false, deadline);

        // 2. 收到关闭仍须核对真实执行的同一步、原键和明确完成阶段。技术失联绝不能变成成功。
        bool success = state.Next == "Closed" && pending.Key > 0 && last?.Stage is "Done" or "Completed";
        bool stopped = state.Next == "Closed" && pending.Key > 0 && last is { Stage: "Interrupted", Code: "Voluntary" };
        return new(state, Note(success ? "Completed" : stopped ? "Stopped" : blocked ? "Blocked" :
            state.Next == "ReviewChoice" ? "Declined" : "Interrupted"), true);
    }

    // 仅处理本控制者提交的单步安排。写入前在事务草稿上重新核对，不能信任先前的查询结果。
    private void Settle(PluginTransactionContext ctx)
    {
        if (ctx.States.Get(_held).Pending is not { } pending) return;
        var check = Assess(ctx, pending, ctx.States.Get(_review));
        if (!check.Release)
        {
            ctx.States.Set(_review, check.Report);
            return;
        }
        var state = check.State;
        if (state.Next != "Closed")
        {
            // 当前只有一个有限步骤。释放已失败或已过期的后续安排，绝不声称被动订单已撤销。
            var cancel = ctx.ControlActivity(new(Next(ctx), pending.Id, state.Revision, Control.Withdraw));
            if (!cancel.Accepted)
            {
                ctx.States.Set(_review, check.Report with { Stage = "OperatorReview" });
                return;
            }
        }

        // 3. 先关闭安排再释放授权。对角色仅描述自己实际经历的结果，隐藏技术原因及内部编号。
        ctx.States.Set(_held, new(null));
        RemoveDecision(ctx, pending.Decision);
        ctx.States.Set(_review, check.Report);
        bool success = check.Report.Stage == "Completed";
        bool blocked = check.Report.Stage == "Blocked";
        bool stopped = check.Report.Stage == "Stopped";
        bool attempted = pending.Key > 0 && state.Last?.OperationKey == pending.Key;
        string phrase = pending.Ground.Option.Phrase;
        bool reconsider = !_routes[(pending.Ground.Source, pending.Ground.Topic, pending.Ground.Option.Key)].QuotedText;
        Reflect(ctx, stopped ? $"我决定中断“{phrase}”，这次已经停下，没有做完。" :
            success ? $"我做完了“{phrase}”这件事。" : blocked ? $"现在腾不出精力来“{phrase}”，还没有开始。" :
            $"我没能完成“{phrase}”，得看看现在的情况。", result: new(pending.Ground, success, reconsider, pending.Follow,
                Attempted: attempted, OperationKey: attempted ? pending.Key : 0, Voluntary: stopped));
    }
}
