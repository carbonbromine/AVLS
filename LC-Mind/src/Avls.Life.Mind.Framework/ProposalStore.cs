// ============================================================================
// 模块分层：Domain / Mind 提案存储
// 文件职责：按更新频率分离材料、支持和权限水位，只在同一根事务内写入确实变化的部分。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind.Proposals;

namespace Avls.Life.Mind.Framework;

// 复用的只有冻结声明。一次查询或一次派发均重新读取该角色、该帧的完整授权快照。
internal static class ProposalStore
{
    private sealed record Permissions(SourceMark[] Marks, string[] Disabled, string[] ReadBlocked, string[] WriteBlocked);
    private sealed record Position(long Generation, int Cursor);

    private static readonly StateRef<Permissions> Rules = StateRef.Define(
        "proposal_permissions", new Permissions([], [], [], []));
    private static readonly StateRef<Position> Progress = StateRef.Define("proposal_position", new Position(0, 0));
    private static readonly StateRef<Support[]> Supports = StateRef.Define<Support[]>("proposal_supports", []);
    private static readonly StateRef<Fact[]> Facts = StateRef.Define<Fact[]>("proposal_facts", []);

    internal static void Register(PluginBuilder builder)
    {
        builder.RegisterState(Rules);
        builder.RegisterState(Progress);
        builder.RegisterState(Supports);
        builder.RegisterState(Facts);
    }

    internal static ProposalState Read(ReadStates states)
    {
        var rules = states.Get(Rules);
        var position = states.Get(Progress);
        return new(states.Get(Supports), states.Get(Facts), rules.Marks, rules.Disabled,
            position.Generation, position.Cursor, rules.ReadBlocked, rules.WriteBlocked);
    }

    internal static void Commit(TransactionStates states, ProposalState before, ProposalState next)
    {
        // 账本按写时复制产生新数组。未变的槽不再次编码，框架负责整根的提交和回滚。
        if (before.Marks != next.Marks || before.Disabled != next.Disabled ||
            before.ReadBlocked != next.ReadBlocked || before.WriteBlocked != next.WriteBlocked)
            states.Set(Rules, new(next.Marks, next.Disabled, next.ReadBlocked, next.WriteBlocked));
        if (before.Facts != next.Facts) states.Set(Facts, next.Facts);
        if (before.Supports != next.Supports) states.Set(Supports, next.Supports);
        if (before.Generation != next.Generation || before.Cursor != next.Cursor)
            states.Set(Progress, new(next.Generation, next.Cursor));
    }
}
