// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：在清理队首前固定尝试结果，按最新状态生成只读处理建议。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Activity;

internal sealed partial class Engine
{
    /// <summary>仅向所属控制者展示判定。未知编号和无权查看的活动使用同一返回值。</summary>
    internal HandoffView Handoff(PluginQueryContext ctx, long id) =>
        _store.Find(ctx.States, id) is { } p && p.Controller == ctx.Caller
            ? new(p.Id, p.Revision, Next(p), p.Queue.FirstOrDefault()?.Step.StepId, p.Attempt?.Key, p.Last)
            : new(0, 0, "Hidden", null, null, null);

    /// <summary>不凭业务码猜测错误来源。已停排与待核账优先于普通业务交接，建议不改变编辑权限。</summary>
    private static string Next(Plan p) => p switch
    {
        { Phase: Phase.Closed } => "Closed",
        { Wake.State: "Blocked" } => "OperatorReview",
        { Reason: "PendingCheck" or "Unconfirmed" } => "Reconcile",
        { Reason: "ConfirmResume" } or { Reason: "Resources", ResourceBlock: "DecisionDenied" } => "ReviewAuthority",
        { Reason: "Resources", ResourceBlock: "NotAvailable" } => "RepairOrRecheck",
        { Reason: "NeedDM" } => "PlanNext",
        { Reason: "NeedDecision", Last.Stage: "Authority" } => "ReviewAuthority",
        { Reason: "NeedDecision", Last.Stage: "Technical" or "SessionFailed" } => "RepairOrRecheck",
        // 只有建门失败才属于对象错误，主动要求选择的段也可能合法返回同名业务码。
        { Reason: "NeedDecision", Stop.Kind: StopKind.WaitFact, Last.Stage: "Done" or "Completed" } => "RepairOrRecheck",
        { Reason: "NeedDecision" } => "ReviewChoice",
        _ => "Wait"
    };

    /// <summary>从同一草稿捕获队首、尝试和判定时刻。调用方必须显式提供属于本次的引用。</summary>
    private Plan Record(PluginTransactionContext ctx, Plan p, string stage, string code, string? receipt,
        bool checking = false)
    {
        var step = p.Queue[0].Step;
        var attempt = p.Attempt ?? throw new InvalidOperationException("判定缺少原尝试。");
        var outcome = new OutcomeView(step.StepId, step.ActionKey, attempt.Key, stage, code, receipt, ctx.Now.Ticks);
        // 取得主动会话不证明已参与。程序失败和未决尝试仅由控制者核对。
        if (stage is "Done" or "Accepted" or "Completed")
            _feedback?.Publish(ctx, p.Id, outcome, checking ? $"Confirmed{stage}" : stage);
        return p with { Last = outcome };
    }
}
