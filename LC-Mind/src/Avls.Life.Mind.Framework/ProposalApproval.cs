// ============================================================================
// 模块分层：Plugin Layer / 有限行为交接
// 文件职责：只允许受信来源的指定判断申请映射动作，查询及审批时按材料和授权重验。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind.Proposals;
using Avls.Life.Mind.Sdk;

namespace Avls.Life.Mind.Framework;

/// <summary>某一个来源、实例和正式主题专用的行为申请绑定，不能由提交者指定。</summary>
/// <param name="Source">装配阶段认可的来源。</param>
/// <param name="Channel">该来源被授权的通道。</param>
/// <param name="Instance">唯一实例。</param>
/// <param name="Question">获准题型。</param>
/// <param name="Topic">正式求解主题。</param>
/// <param name="Alias">独立决策者读取本来源结论的预置别名。</param>
public sealed record ProposalAction(string Source, string Channel, string Instance, string Question,
    string Topic, string Alias);

internal sealed class ProposalApproval
{
    private sealed record Proof(long Turn, ReadKey? Key, long Revision, long ProtectedThrough);
    private static readonly StateRef<Proof> _proof = StateRef.Define("proposal_proof", new Proof(0, null, 0, 0));
    private readonly ProposalAction _binding;
    private readonly ActionMapping _mapping;
    private readonly ProposalPort _port;

    internal ProposalApproval(ProposalAction binding, ActionMapping mapping, ProposalPort port)
    {
        if (binding.Source == mapping.Authority ||
            !port.Ledger.Grants.Contains(("problem_result", mapping.Authority)) ||
            !port.Ledger.Grants.Contains(("propose", binding.Source)) ||
            new[] { binding.Source, binding.Channel, binding.Instance, binding.Question, binding.Topic, binding.Alias }
                .Any(v => string.IsNullOrWhiteSpace(v) || v.Length > 64))
            throw new ArgumentException("行为交接必须绑定独立的决策者、可读取结论及确定的提案来源。");
        _binding = binding;
        _mapping = mapping;
        _port = port;
    }

    internal void Configure(PluginBuilder builder) => builder.RegisterState(_proof);

    internal void Protect(PluginTransactionContext ctx)
    {
        // 保护也覆盖正在等待求解的支持，不能在下一次派发重新生成许可。
        var high = _port.Current(ctx).Marks.FirstOrDefault(m =>
            m.Source == _binding.Source && m.Channel == _binding.Channel)?.High ?? 0;
        ctx.States.Set(_proof, new(0, null, 0, high));
    }

    internal void Consider(PluginTransactionContext ctx, ProposalState state, ProposalWork work, long turn,
        Handoff handoff)
    {
        if (work.Subject != _mapping.Subject || work.Instance != _binding.Instance ||
            work.Question != _binding.Question || work.Topic != _binding.Topic) return;
        var key = _port.Ledger.Witness(state, work, _binding.Source, _binding.Channel, _binding.Alias,
            ctx.Now.Ticks, _mapping.Authority);
        var prior = ctx.States.Get(_proof);
        if (key is null || key.ProposalNo <= prior.ProtectedThrough) return;
        var view = _port.Ledger.Result(state, _mapping.Authority, key, ctx.Now.Ticks);
        if (view.Status != "View" || view.Answer != _mapping.RequiredConclusion) return;
        ctx.States.Set(_proof, new(turn, key, view.Revision, prior.ProtectedThrough));
        handoff.Replace(ctx, new(turn, work.Subject, view.Answer, view.ExpiresAt));
    }

    internal bool Valid(PluginQueryContext ctx, IntentView item)
    {
        var proof = ctx.States.Get(_proof);
        if (proof.Turn != item.TurnId || proof.Key is not { } key || key.ProposalNo <= proof.ProtectedThrough)
            return false;
        var view = _port.Ledger.Result(_port.Current(ctx), _mapping.Authority, key, ctx.Now.Ticks);
        return view.Status == "View" && view.Revision == proof.Revision &&
            view.Answer == item.Conclusion && view.ExpiresAt == item.ExpiresAt;
    }
}
