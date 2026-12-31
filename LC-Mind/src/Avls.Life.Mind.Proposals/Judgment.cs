// ============================================================================
// 模块分层：Domain / 提案与授权（Avls.Life.Mind.Proposals）
// 文件职责：同范围、题型与目标可合并，按来源轮换，派发及提交时重新核验完整支持。
// ============================================================================

using Avls.Life.Mind.Sdk;

namespace Avls.Life.Mind.Proposals;

/// <summary>一次已获准求解的材料快照，不包含来源提示、完整提案、意图或任何执行凭证。</summary>
public sealed class ProposalWork
{
    internal ProposalWork(string topic, string question, ProposalChannel channel, Planning.Material[] inputs,
        long expiresAt, ProposalState basis)
    {
        Topic = topic;
        Question = question;
        Subject = channel.Subject;
        Instance = channel.Instance;
        Scope = channel.Scope;
        Inputs = inputs;
        ExpiresAt = expiresAt;
        _basis = basis;
    }

    /// <summary>由装配映射得到的正式主题。</summary>
    public string Topic { get; }
    /// <summary>候选题型，不代表正式行动目标。</summary>
    public string Question { get; }
    /// <summary>获准求解的对象。</summary>
    public string Subject { get; }
    /// <summary>单一对象实例。</summary>
    public string Instance { get; }
    /// <summary>已核验材料副本，保留能力读者和有效期。</summary>
    public Planning.Material[] Inputs { get; }
    /// <summary>全部依赖中最早的绝对截止刻度。</summary>
    public long ExpiresAt { get; }
    internal string Scope { get; }
    // 此对象只活到本次同步派发结束。两个角色可能具有相同版本，不能仅凭计数回填。
    private readonly ProposalState _basis;
    internal bool IsFrom(ProposalState state) => ReferenceEquals(state, _basis);
    internal bool CompletedBy(ProposalState state, Support support) =>
        state.Generation - _basis.Generation == 1 && _basis.Supports.Any(s =>
            ReferenceEquals(s.Item, support.Item) && s.Source == support.Source &&
            !ReferenceEquals(s.Decision, support.Decision));
}

/// <summary>在有效支持之间进行同题合并和有界派发。</summary>
public sealed partial class ProposalLedger
{
    private sealed record Candidate(ProposalChannel Channel, string Topic, Support Support, Proof[] Proofs);
    private sealed record Group(Candidate[] Members, Proof[] Proofs, long Until)
    {
        internal Candidate Head => Members[0];
        internal bool Finished
        {
            get
            {
                foreach (var x in Members)
                    if (x.Support.Decision?.Members != Members.Length) return false;
                return true;
            }
        }
    }

    // 限于十六份支持和每份四个引用。每次从当前事实槽重建，不复用旧判断时的授权。
    private IEnumerable<Candidate> Candidates(ProposalState state, long now)
    {
        foreach (var s in state.Supports)
        {
            // 停写只阻止新的命令，不能单独撤走已经合法登记的有效支持。
            var c = Channel(s.Source, s.Item.Channel);
            var rule = Rule(c, s.Item.Question);
            if (c is null || rule is null || s.Until <= now || c.Epoch != s.Item.Epoch ||
                state.Disabled.Contains(s.Source) || !c.Commands.Contains("propose") ||
                s.Item.Instance != c.Instance || s.Item.Subject != c.Subject) continue;
            var proofs = Resolve(state, c, s.Item, now);
            if (proofs is not null) yield return new(c, rule.Topic, s, proofs);
        }
    }

    private IEnumerable<Group> Groups(ProposalState state, long now)
    {
        if (state.Supports.Length == 0) yield break;
        // 单份支持仍走相同的授权和材料核验。提交已检查别名唯一性，只排序本次解析出的副本。
        if (state.Supports.Length == 1)
        {
            foreach (var candidate in Candidates(state, now))
            {
                var proofs = candidate.Proofs;
                Array.Sort(proofs, static (a, b) => string.CompareOrdinal(a.Slot.Alias, b.Slot.Alias));
                long end = candidate.Support.Until;
                foreach (var proof in proofs) end = Math.Min(end, proof.Fact.Until);
                yield return new([candidate], proofs, end);
            }
            yield break;
        }
        var groups = Candidates(state, now).GroupBy(x => (x.Channel.Scope, x.Channel.Subject, x.Channel.Instance,
            x.Topic, x.Support.Item.Question));
        foreach (var group in groups)
        {
            var members = group.ToArray();
            var inputs = members.SelectMany(x => x.Proofs).DistinctBy(x => x.Slot.Alias)
                .OrderBy(x => x.Slot.Alias, StringComparer.Ordinal).ToArray();
            var until = Math.Min(members.Min(x => x.Support.Until), inputs.Min(x => x.Fact.Until));
            yield return new(members, inputs, until);
        }
    }

    /// <summary>当前尚未尝试的不同正式问题数量。材料失效或依据变动会重新计算支持范围。</summary>
    public int Pending(ProposalState state, long now) => Schedule(state, now).Pending;

    /// <summary>仅在已求解的同题支持分批到期时返回下一次复核刻度。整组一同失效无需预约。</summary>
    public long? NextReview(ProposalState state, long now) => Schedule(state, now).NextReview;

    /// <summary>一次核验得出当前待办量和必要复核时间，资格不跨事务复用。</summary>
    /// <param name="state">角色当前提案与权限快照。</param>
    /// <param name="now">本次模拟时刻。</param>
    /// <returns>未求解的有效问题数和最早需要复核的逻辑时刻。</returns>
    public (int Pending, long? NextReview) Schedule(ProposalState state, long now)
    {
        int pending = 0;
        long? review = null;
        foreach (var group in Groups(state, now))
        {
            if (!group.Finished) { pending++; continue; }
            if (group.Members.Length < 2 || review <= group.Until) continue;
            foreach (var member in group.Members)
            {
                if (member.Support.Until <= group.Until ||
                    !member.Proofs.All(p => p.Fact.Until > group.Until)) continue;
                review = group.Until;
                break;
            }
        }
        return (pending, review);
    }

    /// <summary>为单独配置的动作映射定位本次已完成的有效支持。定位键本身不授予读取权。</summary>
    /// <param name="state">刚刚执行 Complete 得到的同一份快照。</param>
    /// <param name="work">本次同步工作。</param>
    /// <param name="source">受信绑定的提问者。</param>
    /// <param name="channel">来源通道。</param>
    /// <param name="alias">读取结果的许可别名。</param>
    /// <param name="now">真实模拟时刻。</param>
    /// <param name="reader">结果读取主体，未指定时仅允许在所有同名结果投影都指向此通道时定位。</param>
    public ReadKey? Witness(ProposalState state, ProposalWork work, string source, string channel, string alias,
        long now, string? reader = null)
    {
        var grants = _projections.Where(g => g.Operation == "problem_result" && g.Alias == alias &&
            (reader is null || g.Reader == reader) && !state.Disabled.Contains(g.Reader) &&
            !state.ReadBlocked.Contains(g.Reader)).ToArray();
        if (grants.Length == 0 || grants.Any(g => g.Source != source || g.Channel != channel)) return null;
        var group = Groups(state, now).FirstOrDefault(g => g.Finished && MatchesWork(g, work));
        var witness = group?.Members.Select(m => m.Support).Where(s => s.Source == source &&
            s.Item.Channel == channel && s.Decision is { Answer.Length: > 0 } decision &&
            decision.Until > now && work.CompletedBy(state, s)).MinBy(s => s.Item.ProposalNo);
        return witness is null ? null : new(alias, witness.Item.ProposalNo, witness.Item.Version);
    }

    private static bool MatchesWork(Group g, ProposalWork work) => g.Head.Topic == work.Topic &&
        g.Head.Support.Item.Question == work.Question && g.Head.Channel.Subject == work.Subject &&
        g.Head.Channel.Instance == work.Instance && g.Head.Channel.Scope == work.Scope;

    // 合并组消费最近的那个轮换位置。固定按首份提案记账会让重复更新长期挤掉下一名。
    private int Rank(ProposalState state, Group group) => group.Members.Min(x =>
        (Array.FindIndex(_channels, c => c.Source == x.Channel.Source) + _channels.Length - state.Cursor)
            % _channels.Length);

    /// <summary>选择一个可派发问题。先轮换来源，再按截止和受限提示选择，不授予任何活动权限。</summary>
    public ProposalWork? Next(ProposalState state, long now)
    {
        var next = Groups(state, now).Where(g => !g.Finished)
            .OrderBy(g => Rank(state, g))
            .ThenBy(g => g.Until)
            .ThenByDescending(g => g.Members.Max(x => (x.Support.Hint?.Urgency ?? 0) + (x.Support.Hint?.Importance ?? 0)))
            .FirstOrDefault();
        if (next is null) return null;
        var inputs = next.Proofs.Select(p => new Planning.Material(p.Slot.Alias, next.Head.Channel.Subject,
            p.Fact.Item.Value, p.Slot.Grade,
            (int)Math.Clamp((p.Fact.Until - now) / TimeSpan.TicksPerMillisecond, 1, int.MaxValue),
            [..p.Slot.Readers])).ToArray();
        return new(next.Head.Topic, next.Head.Support.Item.Question, next.Head.Channel, inputs, next.Until,
            state);
    }

    /// <summary>记录一次同步求解的受限结果。过期或旧修订不落盘，未决不因重复读取而重新求解。</summary>
    /// <param name="state">本次调用 Next 时使用的同一份当前角色账本，不能换成另一份快照。</param>
    /// <param name="work">本次取出的工作。</param>
    /// <param name="answer">受信求解答案码，未决传空。</param>
    /// <param name="now">当前绝对模拟刻度。</param>
    /// <param name="expiresAt">答案的绝对失效刻度，最终以全部依赖最早到期点为限。</param>
    public ProposalState Complete(ProposalState state, ProposalWork work, string? answer, long now, long expiresAt)
    {
        if (!work.IsFrom(state) || work.ExpiresAt <= now) return state;
        var group = Groups(state, now).FirstOrDefault(g => !g.Finished && MatchesWork(g, work));
        if (group is null) return state;
        var code = answer is { Length: > 0 and <= 64 } && expiresAt > now ? answer : "";
        var until = Math.Min(group.Until, expiresAt);
        Support Decide(Support s)
        {
            if (!group.Members.Any(m => m.Support == s)) return s;
            var decision = new Outcome(checked((s.Decision?.Revision ?? 0) + 1), code, until, group.Members.Length);
            return s with { Decision = decision };
        }
        var served = state.Cursor + Rank(state, group);
        return state with
        {
            Supports = state.Supports.Select(Decide).ToArray(),
            Generation = checked(state.Generation + 1), Cursor = (served + 1) % _channels.Length
        };
    }
}
