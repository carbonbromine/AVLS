// ============================================================================
// 模块分层：Plugin Layer / Mind 的外部提案接口
// 文件职责：仅声明框架契约与受信调用帧，不允许来源直接指定求解计划或控制行为。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Mind.Sdk;

namespace Avls.Life.Mind.Framework;

public sealed partial class MindPlugin
{
    private readonly ProposalPort? _proposals;
    private ProposalPort Proposals => _proposals ?? throw new InvalidOperationException("未装配外部提案通道");

    [Transaction("propose", Description = "登记当前来源的候选问题"), Export]
    private WriteAck ProposeRequest(PluginTransactionContext ctx, [Description("受限输入")] Proposal request) =>
        Proposals.Apply(ctx, request, Proposals.Ledger.Propose);

    [Transaction("update", Description = "替换本来源的同题修订"), Export]
    private WriteAck UpdateRequest(PluginTransactionContext ctx, [Description("受限输入")] Proposal request) =>
        Proposals.Apply(ctx, request, Proposals.Ledger.Update);

    [Transaction("withdraw", Description = "撤回本人的一份支持"), Export]
    private WriteAck WithdrawRequest(PluginTransactionContext ctx, [Description("受限输入")] Withdrawal request) =>
        Proposals.Apply(ctx, request, Proposals.Ledger.Withdraw);

    [Transaction("material", Description = "登记本来源获准的材料"), Export]
    private WriteAck MaterialRequest(PluginTransactionContext ctx, [Description("受限输入")] Sdk.Material request) =>
        Proposals.Apply(ctx, request, Proposals.Ledger.Material);

    [Transaction("invalidate", Description = "推进本人材料的失效水位"), Export]
    private WriteAck InvalidateRequest(PluginTransactionContext ctx, [Description("受限输入")] Invalidation request) =>
        Proposals.Apply(ctx, request, Proposals.Ledger.Invalidate);

    [Transaction("suggest", Description = "登记受限的参考提示"), Export]
    private WriteAck SuggestRequest(PluginTransactionContext ctx, [Description("受限输入")] Suggestion request) =>
        Proposals.Apply(ctx, request, Proposals.Ledger.Suggest);

    [Query("problem_status", Description = "读取获准提案的粗粒度阶段"), Export]
    private StatusView ReadStatus(PluginQueryContext ctx, [Description("授权定位")] ReadKey request) =>
        Proposals.Ledger.Status(Proposals.Current(ctx), ctx.Caller, request, ctx.Now.Ticks);

    [Query("problem_result", Description = "读取仍可披露的有效结论"), Export]
    private ResultView ReadResult(PluginQueryContext ctx, [Description("授权定位")] ReadKey request) =>
        Proposals.Ledger.Result(Proposals.Current(ctx), ctx.Caller, request, ctx.Now.Ticks);

    [Query("context", Description = "读取限定的单项上下文"), Export]
    private ContextView ReadContext(PluginQueryContext ctx, [Description("授权定位")] ContextKey request) =>
        Proposals.Ledger.Context(Proposals.Current(ctx), ctx.Caller, request, ctx.Now.Ticks);

    // 仅装配给受信宿主管理者。普通插件即使九项全部获准也没有此执行权。
    [Transaction("disable_source", Modes = Access.Execute, Description = "停用指定来源的提案及投影"), Export]
    private bool DisableSource(PluginTransactionContext ctx, [Description("停用主体")] string principal) =>
        Proposals.Disable(ctx, principal, "all");

    [Transaction("restrict_source", Modes = Access.Execute, Description = "单独停止主体读或写"), Export]
    private bool RestrictSource(PluginTransactionContext ctx, [Description("受限主体")] string principal,
        [Description("停读或停写")] string mode) =>
        mode is "read" or "write" && Proposals.Disable(ctx, principal, mode);
}
