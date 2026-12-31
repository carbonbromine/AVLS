// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Framework）
// 文件职责：只核对本角色单个待审意图、明确许可和最近成功交接，不替 Activity 确认业务执行。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Mind.Framework;

/// <summary>只映射装配时批准的单个无参数动作。意图、实际接纳和会话阶段分别核对。</summary>
/// <param name="mapping">装配时冻结的映射。缺省时不开放决定方入口，也不要求安装活动插件。</param>
/// <param name="approval">可选的外部提案交接凭据，每次读取与批准均检查。</param>
internal sealed class Handoff(ActionMapping? mapping, ProposalApproval? approval = null)
{
    // 仅保存框架符号。意图替换、提交回执和请求序号在同一根内更新，失败时一并回滚。
    private static readonly StateRef<Delivery> _delivery = StateRef.Define("delivery", new Delivery());
    // 空视图不含对象与判断内容。无申请与已过期向决定方返回相同表示。
    private static readonly IntentView Empty = new(0, "", "", 0);
    /// <summary>唯一获准交接的对象，空值使当前实例只观察和推理。</summary>
    internal string? Subject => mapping?.Subject;

    /// <summary>总是注册私有记录，只有配置动作时才向指定决定方开放查询和提交权限。</summary>
    internal void Configure(PluginBuilder builder)
    {
        builder.RegisterState(_delivery);
        if (mapping is null) return;
        ActivityPort.Require(builder);
        builder.Grant("intent", mapping.Authority, Access.Query);
        builder.Grant("permit", mapping.Authority, Access.Invoke);
    }

    /// <summary>在原事务中替换或清空待审项，仅允许绑定对象和精确结论同时匹配的意图。</summary>
    internal void Replace(PluginTransactionContext ctx, IntentView? intent)
    {
        var prior = ctx.States.Get(_delivery);
        var pending = intent is not null && mapping is not null &&
            intent.Subject == mapping.Subject && intent.Conclusion == mapping.RequiredConclusion ? intent : null;
        if (pending != prior.Pending) ctx.States.Set(_delivery, prior with { Pending = pending });
    }

    /// <summary>按当前逻辑时刻复核截止，查询不消费意图，截止瞬间已不可交付。</summary>
    internal IntentView Intent(PluginQueryContext ctx) =>
        ctx.States.Get(_delivery).Pending is { } item && ctx.Now.Ticks < item.ExpiresAt &&
        (approval is null || approval.Valid(ctx, item)) ? item : Empty;

    /// <summary>尚无接纳记录时不访问活动能力。已接纳时只暴露原活动的编号和可见阶段。</summary>
    internal (long Id, string Phase) Current(PluginQueryContext ctx)
    {
        long id = ctx.States.Get(_delivery).ActivityId;
        return (id, id == 0 ? "None" : ActivityPort.Current(ctx, id)?.ToString() ?? "Hidden");
    }

    /// <summary>仅用已绑定决定方提供的许可交付。最近成功回执可以重放，未决业务不另建会话。</summary>
    internal ActivityReceipt Deliver(PluginTransactionContext ctx, long turn, string decisionRef)
    {
        // 1. 先核对直接调用方和输入上限，越权者不得探知最近回执。
        if (mapping is null || mapping.Authority != ctx.Caller || turn <= 0 ||
            string.IsNullOrWhiteSpace(decisionRef) || decisionRef.Length > 64)
            return new(false, "Denied", 0, 0, 0);
        var prior = ctx.States.Get(_delivery);
        // 2. 最近成功命令的重放独立于待审意图的生命周期。相同编号换许可必须报告冲突。
        if (prior.LastTurn == turn)
            return prior.LastDecision == decisionRef
                ? new(true, prior.Code, prior.ActivityId, prior.Revision, prior.RequestNo)
                : new(false, "Conflict", 0, 0, 0);
        // 3. 旧意图或已失效的依据不能发出新安排。上次活动不可见时也不能推定已终结。
        if (Intent(ctx).TurnId != turn) return new(false, "Stale", 0, 0, 0);
        if (prior.ActivityId != 0 && ActivityPort.Current(ctx, prior.ActivityId) != ActivityPort.Phase.Closed)
            return new(false, "AlreadyActive", 0, 0, 0);

        // 4. 只有被接纳的安排推进序号。内层成功仍须随外层根一起提交，不能预先发布结果。
        var result = ActivityPort.Submit(ctx, checked(prior.RequestNo + 1), decisionRef, mapping.ActionKey);
        if (result.Accepted)
            ctx.States.Set(_delivery, new(null, turn, decisionRef, result.ActivityId,
                result.RequestNo, result.Revision, result.Code));
        return result;
    }
}
