// ============================================================================
// 模块分层：Domain / 提案与授权（Avls.Life.Mind.Proposals）
// 文件职责：查询只构造受限视图，读取不会推进版本、刷新期限或消费反馈。
// ============================================================================

using Avls.Life.Mind.Sdk;

namespace Avls.Life.Mind.Proposals;

/// <summary>按读取者、别名与操作定位记录。隐藏未授权对象，不用响应差异透露其存在。</summary>
public sealed partial class ProposalLedger
{
    private ProjectionGrant? Grant(ProposalState state, string caller, string alias, string operation) =>
        state.Disabled.Contains(caller) || state.ReadBlocked.Contains(caller) ? null :
        _projections.FirstOrDefault(g => g.Reader == caller && g.Alias == alias &&
            g.Operation == operation && !state.Disabled.Contains(g.Source));

    private static bool Matches(Support s, ProjectionGrant g, ReadKey key) =>
        s.Source == g.Source && s.Item.Channel == g.Channel &&
        s.Item.ProposalNo == key.ProposalNo && s.Item.Version == key.Version;

    /// <summary>状态权限只显示本来源目标版本的粗略阶段，不返回答案或关闭原因。</summary>
    public StatusView Status(ProposalState state, string caller, ReadKey key, long now)
    {
        var grant = Grant(state, caller, key.Alias, "problem_status");
        if (grant is null) return new("Hidden");
        if (state.Supports.Any(s => Matches(s, grant, key)))
        {
            var group = Groups(state, now).FirstOrDefault(g => g.Members.Any(m => Matches(m.Support, grant, key)));
            return new(group is null || group.Finished ? "Closed" : "Pending");
        }
        var withdrawn = state.Marks.Any(m => m.Source == grant.Source && m.Channel == grant.Channel &&
            m.Last?.ProposalNo == key.ProposalNo && m.Last.Version - 1 == key.Version);
        return new(withdrawn ? "Closed" : "Hidden");
    }

    /// <summary>仅当所用全部材料和授权投影都允许披露时返回白名单结论。</summary>
    public ResultView Result(ProposalState state, string caller, ReadKey key, long now)
    {
        var hidden = new ResultView("Hidden", "", 0, 0);
        var grant = Grant(state, caller, key.Alias, "problem_result");
        if (grant is null) return hidden;
        var group = Groups(state, now).FirstOrDefault(g => g.Members.Any(m => Matches(m.Support, grant, key)));
        if (group is null || !group.Finished || group.Proofs.Any(p => !p.Slot.Audiences.Contains(caller)))
            return hidden;
        var decision = group.Members.Single(m => Matches(m.Support, grant, key)).Support.Decision;
        if (decision is null || decision.Until <= now || grant.Answers?.Contains(decision.Answer) != true)
            return hidden;
        return new("View", decision.Answer, decision.Revision, decision.Until);
    }

    /// <summary>上下文仅暴露指定实例的单项授权材料。读取材料与读取判断分别授权。</summary>
    public ContextView Context(ProposalState state, string caller, ContextKey key, long now)
    {
        var hidden = new ContextView("Hidden", "", 0);
        var grant = Grant(state, caller, key.Alias, "context");
        if (grant?.MaterialAlias is not string alias) return hidden;
        var owner = Channel(grant.Source, grant.Channel);
        if (owner is null || owner.Instance != key.Instance ||
            !owner.Materials.Any(m => m.Alias == alias && m.Audiences.Contains(caller))) return hidden;
        var fact = Current(state, owner, alias, now);
        return fact is null ? hidden : new("View", fact.Item.Value, fact.Until);
    }
}
