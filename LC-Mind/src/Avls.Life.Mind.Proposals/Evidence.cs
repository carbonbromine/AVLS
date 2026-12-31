// ============================================================================
// 模块分层：Domain / 提案与授权（Avls.Life.Mind.Proposals）
// 文件职责：按事实所有者核验写入、失效及精确版本，绑定能力与投影读者。
// ============================================================================

using Avls.Life.Mind.Sdk;

namespace Avls.Life.Mind.Proposals;

/// <summary>在同一材料槽保留最新修订与失效水位，禁止失效后的旧值复活。</summary>
public sealed partial class ProposalLedger
{
    /// <summary>只允许材料拥有者提交一个更高版本。材料版本不随提案版本推进。</summary>
    public (ProposalState State, WriteAck Ack) Material(ProposalState state, string caller, Material request, long now)
    {
        var owner = Authorized(state, caller, request.Channel, request.Epoch, "material");
        WriteAck Ack(string status) => new(0, request.Revision, status);
        if (owner is null || !Owns(owner, request.Alias)) return (state, Ack("Denied"));
        if (now < 0 || request.Revision <= 0 || string.IsNullOrWhiteSpace(request.Value) ||
            request.Value.Length > 128 || request.ExpiresAt <= now)
            return (state, Ack("Invalid"));
        var old = Stored(state, owner, request.Alias);
        if (old is not null)
        {
            if (request.Revision <= old.InvalidThrough || request.Revision < old.Item.Revision)
                return (state, Ack("Stale"));
            if (request.Revision == old.Item.Revision)
                return (state, Ack(request == old.Item ? "Recorded" : "Conflict"));
        }
        var fact = new Fact(caller, request, Limit(now, request.ExpiresAt, owner.Lifetime), old?.InvalidThrough ?? 0);
        return (Store(state, old, fact), Ack("Recorded"));
    }

    /// <summary>推进本材料的失效水位。若旧版本尚未到达，也要阻止其日后重新登记。</summary>
    public (ProposalState State, WriteAck Ack) Invalidate(ProposalState state, string caller, Invalidation request,
        long now)
    {
        var owner = Authorized(state, caller, request.Channel, request.Epoch, "invalidate");
        WriteAck Ack(string status) => new(0, request.Revision, status);
        if (owner is null || !Owns(owner, request.Alias)) return (state, Ack("Denied"));
        if (now < 0 || request.Revision <= 0) return (state, Ack("Invalid"));
        var old = Stored(state, owner, request.Alias);
        if (old is not null && request.Revision <= old.InvalidThrough)
            return (state, Ack(request.Revision == old.InvalidThrough ? "Recorded" : "Stale"));
        var item = old?.Item ?? new Material(owner.Channel, owner.Epoch, request.Alias, 0, "", 0);
        return (Store(state, old, new(caller, item, old?.Until ?? 0, request.Revision)), Ack("Recorded"));
    }

    private static Fact? Stored(ProposalState state, ProposalChannel owner, string alias)
    {
        foreach (var f in state.Facts)
            if (f.Source == owner.Source && f.Item.Channel == owner.Channel &&
                f.Item.Epoch == owner.Epoch && f.Item.Alias == alias) return f;
        return null;
    }

    private static ProposalState Store(ProposalState state, Fact? old, Fact next) => state with
    {
        Facts = [..state.Facts.Where(f => f != old), next], Generation = checked(state.Generation + 1)
    };

    private static Fact? Current(ProposalState state, ProposalChannel owner, string alias, long now)
    {
        var value = Stored(state, owner, alias);
        return value is not null && value.Until > now && value.Item.Revision > value.InvalidThrough &&
            !state.Disabled.Contains(owner.Source) ? value : null;
    }

    // 引用由通道限定真实事实来源；写入方从未提供可自由转交的来源身份。
    private readonly record struct Proof(Fact Fact, MaterialSlot Slot);

    private Proof[]? Resolve(ProposalState state, ProposalChannel channel, Proposal item, long now)
    {
        var proofs = new Proof[item.Evidence.Length];
        for (var i = 0; i < item.Evidence.Length; i++)
        {
            var evidence = item.Evidence[i];
            var owner = Owner(channel, evidence.Alias);
            if (owner is null || Slot(owner, evidence.Alias) is not { } slot) return null;
            var fact = Current(state, owner, evidence.Alias, now);
            if (fact is null || fact.Item.Revision != evidence.Revision) return null;
            proofs[i] = new(fact, slot);
        }
        return proofs;
    }
}
