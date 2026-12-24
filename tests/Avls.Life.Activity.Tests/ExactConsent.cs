// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：在测试控制者保存未决问题，按真实展示与业务确认签发一次精确决定。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.Life.Activity.Tests;

/// <summary>单角色脚本以展示尝试键作为问题编号，保存完整进展，禁止重新解释旧答复。</summary>
internal sealed record PendingQuestion(HandoffView? Progress, ShownFare? Shown, bool Resolved);

internal sealed partial class Dm
{
    private readonly StateRef<PendingQuestion> _question = StateRef.Define<PendingQuestion>("question_state",
        new(null, null, false));

    [Transaction("question", Modes = Access.Execute, Description = "为已展示且仍待决定的报价提问"), Export]
    private long Question(PluginTransactionContext ctx, [Description("活动编号")] long activityId)
    {
        var progress = ctx.ActivityHandoff(activityId);
        var shown = ctx.States.Get<ShownFare>("trip.shown");
        var prior = ctx.States.Get(_question);
        if (progress.Next != "ReviewChoice" || progress.Last is not { ActionKey: "display", Stage: "Done" } last ||
            last.OperationKey != shown.OperationKey || shown.Offer is not { Destination: "hospital", Vehicle: "standard",
                Pricing: "fixed", Amount: 3000 } fare || fare.Id != last.ReceiptRef || ctx.Now.Ticks >= fare.Until ||
            prior.Shown?.OperationKey >= shown.OperationKey) return 0;
        ctx.States.Set(_question, new(progress, shown, false));
        return shown.OperationKey;
    }

    [Transaction("answer", Modes = Access.Execute, Description = "消费原问题的一次脚本答复"), Export]
    private bool Answer(PluginTransactionContext ctx, [Description("原问题编号")] long questionId,
        [Description("明确脚本结果")] string answer)
    {
        // 1. 迟到答复不能消耗另一个问题。拒绝和暂缓也结束本轮。
        var q = ctx.States.Get(_question);
        if (q.Resolved || q.Progress is not { } progress || q.Shown is not { } shown ||
            shown.OperationKey != questionId) return false;
        ctx.States.Set(_question, q with { Resolved = true });
        // 2. 先重看本活动，再由业务方检查其他活动是否替换了当前报价。
        if (answer != "可以" || progress != ctx.ActivityHandoff(progress.ActivityId) ||
            shown != ctx.States.Get<ShownFare>("trip.shown")) return false;
        return ctx.Invoke(new("auth.sign"), new { shown }).Result.GetBoolean();
    }
}

internal sealed partial class Decisions
{
    [Transaction("sign", Description = "为刚才看过并确认的固定总价签发一次许可"), Export]
    private bool Sign(PluginTransactionContext ctx, [Description("受限展示")] ShownFare shown)
    {
        if (ctx.Caller != "dm" || shown.Offer is not { Destination: "hospital", Vehicle: "standard",
                Pricing: "fixed", Amount: 3000 } fare || !ctx.Query(new("trip.verify"), new { shown }).Result.GetBoolean())
            return false;
        string id = $"exact_{fare.Id}";
        var decisions = ctx.States.Get(_decisions);
        if (decisions.Any(d => d.Id == id)) return false;
        ctx.States.Set(_decisions, [.. decisions, new(id, ctx.Caller,
            [new("pickup_exact", fare.Id, fare.Amount, "home")], fare.Until, 1)]);
        return true;
    }

    [Query("issued", Description = "核对是否确实签发过新许可"), Export]
    private int Issued(PluginQueryContext ctx) =>
        ctx.States.Get(_decisions).Count(d => d.Id.StartsWith("exact_", StringComparison.Ordinal));
}
