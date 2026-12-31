// ============================================================================
// 模块分层：Domain / 提案与授权（Avls.Life.Mind.Proposals）
// 文件职责：处理提案的进入、完整替换、独立提示序列与撤回，失效和撤回不消耗新建容量。
// ============================================================================

using Avls.Life.Mind.Sdk;

namespace Avls.Life.Mind.Proposals;

/// <summary>每个命令首先校验操作和作用范围，然后才查询本来源的序号。</summary>
public sealed partial class ProposalLedger
{
    /// <summary>首次提交当前通道的新提案，最多四份证据。接收不保证进入正式求解。</summary>
    public (ProposalState State, WriteAck Ack) Propose(ProposalState state, string caller, Proposal request, long now) =>
        Submit(state, caller, request, now, false);

    /// <summary>完整替换本人原提案的下一修订。主题、对象、实例和通道不能更换。</summary>
    public (ProposalState State, WriteAck Ack) Update(ProposalState state, string caller, Proposal request, long now) =>
        Submit(state, caller, request, now, true);

    private (ProposalState, WriteAck) Submit(ProposalState state, string caller, Proposal item, long now, bool update)
    {
        WriteAck Ack(string status) => new(item.ProposalNo, item.Version, status);
        var c = Authorized(state, caller, item.Channel, item.Epoch, update ? "update" : "propose");
        var rule = Rule(c, item.Question);
        if (c is null || rule is null || c.Subject != item.Subject || c.Instance != item.Instance)
            return (state, Ack("Denied"));
        if (now < 0 || item.ProposalNo < 1 || item.Version < 1 || item.Evidence is not { Length: >= 1 and <= 4 } ||
            item.Evidence.Any(e => e is null || e.Revision <= 0)) return (state, Ack("Invalid"));
        var names = item.Evidence.Select(e => e.Alias).ToArray();
        if (!Keys(names, 4) || !rule.Required.All(names.Contains)) return (state, Ack("Invalid"));
        if (names.Except(rule.Required).Except(rule.Optional ?? []).Any()) return (state, Ack("Denied"));

        var old = Find(state, c, item.ProposalNo);
        var mark = Mark(state, c);
        if (old is not null && old.Until <= now || item.ExpiresAt <= now) return (state, Ack("Stale"));
        if (old is not null && item.Version == old.Item.Version)
        {
            var same = update == (item.Version > 1) && (item with { Evidence = old.Item.Evidence }) == old.Item &&
                item.Evidence.SequenceEqual(old.Item.Evidence);
            return (state, Ack(same ? "Recorded" : "Conflict"));
        }
        if (update)
        {
            if (old is null || item.Version < old.Item.Version) return (state, Ack("Stale"));
            if (item.Version - old.Item.Version != 1) return (state, Ack("Gap"));
            if (item.Question != old.Item.Question) return (state, Ack("Denied"));
        }
        else
        {
            if (item.ProposalNo <= mark.High) return (state, Ack("Stale"));
            if (item.Version != 1) return (state, Ack("Gap"));
        }
        if (Resolve(state, c, item, now) is null) return (state, Ack("Stale"));
        // 改编号、调换引用次序或仅延长有效期都没有提供新证据。统一回执不揭示是否已求解。
        if (state.Supports.Any(s => s.Source == caller && s.Until > now &&
            s.Item.Channel == item.Channel && s.Item.Epoch == item.Epoch && s.Item.Question == item.Question &&
            s.Item.Evidence.Length == item.Evidence.Length && s.Item.Evidence.All(item.Evidence.Contains)))
            return (state, Ack("Invalid"));

        // 旧版材料待复核的提案仍可被本人更新，超时后统一腾出槽位。
        var kept = state.Supports.Where(s => s != old && s.Until > now).ToArray();
        if (kept.Length >= 16 || kept.Count(s => s.Source == caller) >= 4) return (state, Ack("Busy"));
        var support = new Support(caller, item with { Evidence = [..item.Evidence] },
            Limit(now, item.ExpiresAt, c.Lifetime), null, null);
        return (state with
        {
            Marks = update ? state.Marks : ReplaceMark(state, mark, mark with { High = item.ProposalNo }),
            Supports = [..kept, support], Generation = checked(state.Generation + 1)
        }, Ack("Recorded"));
    }

    /// <summary>仅撤回指定来源、通道、代次与编号的支持，不能按对象清空其余来源。</summary>
    public (ProposalState State, WriteAck Ack) Withdraw(ProposalState state, string caller, Withdrawal request,
        long now)
    {
        WriteAck Ack(string status) => new(request.ProposalNo, request.Version, status);
        var c = Authorized(state, caller, request.Channel, request.Epoch, "withdraw");
        if (c is null) return (state, Ack("Denied"));
        if (now < 0 || request.ProposalNo < 1 || request.Version < 1) return (state, Ack("Invalid"));
        var mark = Mark(state, c);
        if (mark.Last == request) return (state, Ack("Recorded"));
        var old = Find(state, c, request.ProposalNo);
        if (old is null || old.Until <= now || request.Version < old.Item.Version) return (state, Ack("Stale"));
        if (request.Version == old.Item.Version) return (state, Ack("Conflict"));
        if (request.Version - old.Item.Version != 1) return (state, Ack("Gap"));
        return (state with
        {
            Supports = state.Supports.Where(x => x != old).ToArray(),
            Marks = ReplaceMark(state, mark, mark with { Last = request }),
            Generation = checked(state.Generation + 1)
        }, Ack("Recorded"));
    }

    /// <summary>接受当前提案版本的标准化建议，序号独立于提案修订，不直接触发求解。</summary>
    public (ProposalState State, WriteAck Ack) Suggest(ProposalState state, string caller, Suggestion request,
        long now)
    {
        WriteAck Ack(string status) => new(request.ProposalNo, request.Version, status);
        var c = Authorized(state, caller, request.Channel, request.Epoch, "suggest");
        if (c is null) return (state, Ack("Denied"));
        if (now < 0 || request.ProposalNo < 1 || request.Version < 1 || request.Sequence < 1 ||
            request.Importance is < 0 or > 100 || request.Urgency is < 0 or > 100) return (state, Ack("Invalid"));
        var old = Find(state, c, request.ProposalNo);
        if (old is null || old.Until <= now || old.Item.Version != request.Version ||
            Resolve(state, c, old.Item, now) is null) return (state, Ack("Stale"));
        var hint = new Hint(request.Sequence, request.Importance, request.Urgency);
        var previous = old.Hint?.Sequence ?? 0;
        if (hint.Sequence == previous) return (state, Ack(hint == old.Hint ? "Recorded" : "Conflict"));
        if (hint.Sequence < previous) return (state, Ack("Stale"));
        if (hint.Sequence - previous != 1) return (state, Ack("Gap"));
        return (state with
        {
            Supports = state.Supports.Select(s => s == old ? s with { Hint = hint } : s).ToArray(),
            Generation = checked(state.Generation + 1)
        }, Ack("Recorded"));
    }

    private static Support? Find(ProposalState state, ProposalChannel c, long no) =>
        state.Supports.FirstOrDefault(s => s.Source == c.Source && s.Item.Channel == c.Channel &&
            s.Item.Epoch == c.Epoch && s.Item.ProposalNo == no);

    private static SourceMark Mark(ProposalState state, ProposalChannel c) =>
        state.Marks.FirstOrDefault(m => m.Source == c.Source && m.Channel == c.Channel && m.Epoch == c.Epoch)
            ?? new(c.Source, c.Channel, c.Epoch, 0, null);

    private static SourceMark[] ReplaceMark(ProposalState state, SourceMark old, SourceMark next) =>
        [..state.Marks.Where(m => m != old), next];
}
