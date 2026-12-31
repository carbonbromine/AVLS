// ============================================================================
// 模块分层：Plugin Layer / 提案调度适配
// 文件职责：托管角色账本和私有唤醒，在原有时钟派发中按真实材料快照调用计划器。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind.Planning;
using Avls.Life.Mind.Proposals;
using Avls.Life.Mind.Sdk;

namespace Avls.Life.Mind.Framework;

/// <summary>宿主明确选择的提案规则、派发间隔与答案有效时长。</summary>
/// <param name="Ledger">只持有冻结配置的账本，动态数据全部保存在当前角色状态。</param>
/// <param name="Delay">一次准入或后续派发之间的最小正间隔。</param>
/// <param name="ResultLifetime">输出可用的最长模拟时间，仍受所有依赖的最早截止约束。</param>
/// <param name="Administrator">可选的受信宿主，只能停用现有主体，无法自授新权。</param>
/// <param name="Action">默认不产生意图。配置时须同时指定独立的动作映射与审批方结论读权。</param>
/// <param name="ValidUntil">受信宿主按材料、结论和模拟刻度计算独占的到期点。只能缩短答案有效期。</param>
public sealed record ProposalOptions(ProposalLedger Ledger, TimeSpan Delay, TimeSpan ResultLifetime,
    string? Administrator = null, ProposalAction? Action = null,
    Func<ProposalWork, string, long, long>? ValidUntil = null);

internal sealed class ProposalPort
{
    private readonly ProposalOptions _options;
    private readonly ISnapshotReasoner _planner;
    private readonly ReminderClock _clock;
    internal ProposalApproval? Approval { get; }

    internal ProposalPort(ProposalOptions options, IReasoner planner, ReminderClock clock, ActionMapping? action)
    {
        if (planner is not ISnapshotReasoner typed || options.Delay.Ticks < 1 || options.ResultLifetime.Ticks < 1 ||
            options.Ledger is null || !options.Ledger.AcceptsTopics(typed.AcceptsInput) ||
            options.Administrator is { } admin && (string.IsNullOrWhiteSpace(admin) || admin.Length > 64))
            throw new ArgumentException("提案需要合法的快照规划器、输入、代次和正时限。", nameof(options));
        _planner = typed;
        _clock = clock;
        _options = options;
        if (options.Action is { } binding)
            Approval = new(binding, action ?? throw new ArgumentException("缺少独立行为映射"), this);
    }

    internal ProposalLedger Ledger => _options.Ledger;

    internal void Configure(PluginBuilder builder)
    {
        ProposalStore.Register(builder);
        foreach (var (operation, caller) in Ledger.Grants)
            builder.Grant(operation, caller, operation is "problem_status" or "problem_result" or "context"
                ? Access.Query : Access.Invoke);
        if (_options.Administrator is string admin)
        {
            builder.Grant("disable_source", admin, Access.Execute);
            builder.Grant("restrict_source", admin, Access.Execute);
        }
        Approval?.Configure(builder);
    }

    internal ProposalState Current(PluginQueryContext ctx) => ProposalStore.Read(ctx.States);
    internal int Pending(PluginQueryContext ctx) => Ledger.Pending(Current(ctx), ctx.Now.Ticks);

    internal WriteAck Apply<T>(PluginTransactionContext ctx, T request,
        Func<ProposalState, string, T, long, (ProposalState State, WriteAck Ack)> change)
    {
        var previous = Current(ctx);
        var (next, ack) = change(previous, ctx.Caller, request, ctx.Now.Ticks);
        if (!ReferenceEquals(previous, next)) Save(ctx, previous, next);
        return ack;
    }

    internal bool Disable(PluginTransactionContext ctx, string principal, string mode)
    {
        if (ctx.Caller != _options.Administrator) return false;
        var previous = Current(ctx);
        var next = Ledger.Disable(previous, principal, ctx.Now.Ticks, mode);
        if (ReferenceEquals(previous, next)) return false;
        Save(ctx, previous, next);
        return true;
    }

    private void Save(PluginTransactionContext ctx, ProposalState previous, ProposalState state, bool afterStep = false)
    {
        ProposalStore.Commit(ctx.States, previous, state);
        var (pending, review) = Ledger.Schedule(state, ctx.Now.Ticks);
        _clock.PlanProposals(ctx, pending > 0, _options.Delay.Ticks, afterStep, review);
    }

    internal void Dispatch(PluginTransactionContext ctx, StateRef<DecisionBook> book, int budget, Handoff handoff)
    {
        long now = ctx.Now.Ticks;
        var state = Current(ctx);
        var work = Ledger.Next(state, now);
        if (work is null)
        {
            Save(ctx, state, state, true);
            return;
        }
        var result = _planner.Evaluate(work.Topic, work.Subject, work.Inputs, now, budget);
        if (result.Cost < 0 || result.Cost > budget || result.Calls is < 0 or > 32 ||
            string.IsNullOrWhiteSpace(result.Status) || result.Status.Length > 64 ||
            result.Conclusion is null || result.Conclusion.Length > 64)
            result = new("InvalidResult", "", 0, 0);
        var until = now + Math.Min(long.MaxValue - now, _options.ResultLifetime.Ticks);
        if (result.Status == "Resolved" && _options.ValidUntil is { } boundary)
            until = Math.Min(until, boundary(work, result.Conclusion, now));
        var next = Ledger.Complete(state, work, result.Status == "Resolved" ? result.Conclusion : null, now, until);
        Save(ctx, state, next, true);
        // 监督视图只记工作量，不经原有 LastConclusion 泄露私有投影或冒用感知许可。
        var old = ctx.States.Get(book);
        Approval?.Consider(ctx, next, work, checked(old.Turns + 1), handoff);
        ctx.States.Set(book, old with
        {
            Turns = checked(old.Turns + 1), Calls = checked(old.Calls + result.Calls),
            Spent = checked(old.Spent + result.Cost), Subject = work.Subject,
            Status = result.Status, Conclusion = ""
        });
    }
}
