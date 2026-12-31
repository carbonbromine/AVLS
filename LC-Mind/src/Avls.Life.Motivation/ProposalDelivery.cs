// ============================================================================
// 模块分层：Domain / 外部动机与问题形成插件（Avls.Life.Motivation）
// 文件职责：把局部候选映射为受限的提案命令，独立处理同题、换题、撤回和有限退避。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind.Sdk;

namespace Avls.Life.Motivation;

internal static class ProposalDelivery
{
    // 旧题失去依据时先撤回来源支持。明确被拒绝的撤回不能伪装成成功。
    internal static MotiveState Close(PluginTransactionContext ctx, MotiveBinding binding, MotiveState state)
    {
        state = state with { Question = "", Pending = null };
        if (state.Active is not { } active) return state with { Status = "NoDifference" };
        if (!binding.CanWithdraw) return state with { Status = "WithdrawalUnavailable" };
        var request = new Withdrawal(active.Channel, active.Epoch, active.ProposalNo, checked(active.Version + 1));
        var ack = ctx.Invoke(new("lc.mind.withdraw"), new WithdrawArgs(request)).Result.ReadAs<WriteAck>();
        if (ack.ProposalNo != request.ProposalNo || ack.Version != request.Version)
            throw new InvalidOperationException("撤回回执标识与请求不一致。");
        return ack.Status switch
        {
            "Recorded" => state with { Active = null, Withdrawn = checked(state.Withdrawn + 1), Status = ack.Status },
            "Stale" => state with { Active = null, Status = ack.Status },
            _ => state with { Status = ack.Status }
        };
    }

    internal static MotiveState Apply(PluginTransactionContext ctx, MotiveBinding binding,
        MotiveState state, QuestionChoice choice, long expiresAt)
    {
        if (!double.IsFinite(choice.Drive) || choice.Question is null || choice.Question.Length > 64 ||
            choice.Evidence is null || choice.Evidence.Length > 4 ||
            choice.Question.Length > 0 && choice.Evidence.Length == 0 ||
            choice.Evidence.Any(e => e is null || string.IsNullOrWhiteSpace(e.Alias) ||
                e.Alias.Length > 64 || e.Revision <= 0)) return state with { Status = "InvalidRule" };
        state = state with { Drive = choice.Drive };
        if (choice.Question.Length == 0) return Close(ctx, binding, state);

        // 合法变更不能用更新入口换题，原题仍有效且未获撤回权时不增发另一题。
        if (state.Active is { } old && old.Question != choice.Question)
        {
            state = Close(ctx, binding, state);
            if (state.Active != null) return state;
        }
        state = state with { Question = choice.Question };
        if (!binding.CanPropose) return state with { Status = "LocalOnly" };
        if (state.Active is { } current)
        {
            if (current.ExpiresAt == expiresAt && current.Evidence.SequenceEqual(choice.Evidence))
                return state with { Status = "Unchanged" };
            if (!binding.CanUpdate) return state with { Status = "UpdateUnavailable" };
        }
        var request = new Proposal(binding.Channel, binding.Epoch,
            state.Active?.ProposalNo ?? checked(binding.FirstProposalNo + state.Submitted),
            checked((state.Active?.Version ?? 0) + 1), binding.Subject, binding.Instance, choice.Question,
            [.. choice.Evidence], expiresAt);
        return Send(ctx, state, request, 0);
    }

    internal static MotiveState Retry(PluginTransactionContext ctx, MotiveState state, PendingDelivery pending)
    {
        state = state with { Pending = null };
        if (pending.Item.ExpiresAt <= ctx.Now.Ticks) return state with { Status = "Stale", Active = null };
        return Send(ctx, state, pending.Item, pending.Attempt);
    }

    private static MotiveState Send(PluginTransactionContext ctx, MotiveState state, Proposal item, int attempt)
    {
        bool first = item.Version == 1;
        var target = first ? "lc.mind.propose" : "lc.mind.update";
        var ack = ctx.Invoke(new(target), new ProposalArgs(item)).Result.ReadAs<WriteAck>();
        if (ack.ProposalNo != item.ProposalNo || ack.Version != item.Version)
            throw new InvalidOperationException("提案回执标识与请求不一致。");
        state = state with { Status = ack.Status };
        if (ack.Status == "Recorded")
            return state with
            {
                Active = item,
                Submitted = checked(state.Submitted + (first ? 1 : 0)),
                Updated = checked(state.Updated + (first ? 0 : 1))
            };

        // 忙碌不推进提案水位，退避一、二、四模拟秒。后续新事实替换当前待发内容，旧提醒按序号作废。
        if (ack.Status != "Busy" || attempt >= 3 || state.Last is not { } latest) return state;
        long delay = TimeSpan.TicksPerSecond << attempt;
        if (item.ExpiresAt - ctx.Now.Ticks <= delay) return state;
        long sequence = latest.Sequence;
        var batch = ctx.TryScheduleBatch(new ScheduleItem("retry", ctx.Now + TimeSpan.FromTicks(delay),
            new { sequence, attempt = attempt + 1 }));
        return batch.Status == BatchStatus.Accepted
            ? state with { Pending = new(item, attempt + 1, ctx.BindReservation(batch.Work[0])) }
            : state;
    }
}
