// ============================================================================
// 模块分层：Domain / 提案与授权（Avls.Life.Mind.Proposals）
// 文件职责：在装配阶段冻结提问通道、材料归属和操作授权，按直接调用者分派。
// ============================================================================

namespace Avls.Life.Mind.Proposals;

/// <summary>单角色的确定性提案账本。只持有装配快照，不缓存任何运行状态。</summary>
/// <remarks>提交方须传入受信调用者和同一时钟，根事务负责原子提交返回的状态与派发预约。</remarks>
public sealed partial class ProposalLedger
{
    private readonly ProposalChannel[] _channels;
    private readonly ProjectionGrant[] _projections;
    private readonly (string Operation, string Caller)[] _grants;

    /// <summary>复制并检查全部授权。一个安全范围内同对象的每个材料别名有且仅有一个所有者。</summary>
    /// <param name="channels">至多十六个独立来源通道，共用至多十六个材料槽。</param>
    /// <param name="readers">至多三十二项只读别名。</param>
    /// <exception cref="ArgumentException">绑定重复、授权越界、题型无法校验或依赖未声明。</exception>
    public ProposalLedger(ProposalChannel[] channels, ProjectionGrant[] readers)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(readers);
        if (channels.Length > 16 || readers.Length > 32)
            throw new ArgumentException("通道或投影数量超过上限。");
        _channels = channels.Select(Freeze).ToArray();
        if (_channels.DistinctBy(c => (c.Source, c.Channel)).Count() != channels.Length ||
            _channels.Sum(c => c.Materials.Length) > 16)
            throw new ArgumentException("通道重复或材料槽位过多。");
        // 每个题型完全限定可用的材料别名，写入载荷不能另行指定能力输入。
        foreach (var c in _channels)
        {
            foreach (var slot in c.Materials)
                if (_channels.Count(x => SameArea(c, x) && Owns(x, slot.Alias)) != 1)
                    throw new ArgumentException("同一范围内的材料别名必须唯一。");
            foreach (var rule in c.Rules)
                foreach (var alias in rule.Required.Concat(rule.Optional ?? []))
                    if (Owner(c, alias) is null)
                        throw new ArgumentException("提问通道引用了未装配的材料。");
        }
        _projections = readers.Select(FreezeGrant).ToArray();
        if (_projections.DistinctBy(g => (g.Reader, g.Alias, g.Operation)).Count() != readers.Length)
            throw new ArgumentException("同一读取操作不能绑定重复别名。");
        _grants = _channels.SelectMany(c => c.Commands.Select(k => (k, c.Source)))
            .Concat(_projections.Select(g => (g.Operation, g.Reader))).Distinct().ToArray();
    }

    /// <summary>取得按操作去重的框架静态授权副本。仅装配方可用于注册操作。</summary>
    public (string Operation, string Caller)[] Grants => [.._grants];

    /// <summary>检查每个允许进入求解器的别名，供上层排除直接写入正式目标等非法绑定。</summary>
    public bool AcceptsTopics(Func<string, string, bool> allows) =>
        _channels.SelectMany(c => c.Rules).All(r =>
            r.Required.Concat(r.Optional ?? []).All(alias => allows(r.Topic, alias)));

    /// <summary>停用一个主体的全部读写权和其贡献的支持。新代次重新装配才可恢复。</summary>
    public ProposalState Disable(ProposalState state, string principal, long now) =>
        Disable(state, principal, now, "all");

    /// <summary>单向停用读或写不会取消合法的存量支持。完整停用才撤销来源及其有效材料。</summary>
    /// <param name="state">当前角色快照。</param>
    /// <param name="principal">已装配的主体身份。</param>
    /// <param name="now">操作的绝对模拟刻度。</param>
    /// <param name="mode">read 停读，write 停写，all 撤销整个来源。未知模式不改变状态。</param>
    public ProposalState Disable(ProposalState state, string principal, long now, string mode)
    {
        if (now < 0 || state.Disabled.Contains(principal) || !_grants.Any(g => g.Caller == principal)) return state;
        if (mode == "read" && _projections.Any(g => g.Reader == principal) && !state.ReadBlocked.Contains(principal))
            return state with { ReadBlocked = [..state.ReadBlocked, principal], Generation = checked(state.Generation + 1) };
        if (mode == "write" && _channels.Any(c => c.Source == principal) && !state.WriteBlocked.Contains(principal))
            return state with { WriteBlocked = [..state.WriteBlocked, principal], Generation = checked(state.Generation + 1) };
        if (mode != "all") return state;
        return state with
        {
            Disabled = [..state.Disabled, principal],
            ReadBlocked = state.ReadBlocked.Where(p => p != principal).ToArray(),
            WriteBlocked = state.WriteBlocked.Where(p => p != principal).ToArray(),
            Supports = state.Supports.Where(x => x.Source != principal && x.Until > now).ToArray(),
            Generation = checked(state.Generation + 1)
        };
    }

    private static bool Key(string value) => value is { Length: > 0 and <= 64 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static bool Keys(string[] names, int max) =>
        names.Length <= max && names.All(Key) && names.Distinct().Count() == names.Length;

    private static bool SameArea(ProposalChannel a, ProposalChannel b) =>
        a.Subject == b.Subject && a.Instance == b.Instance && a.Scope == b.Scope;

    private static bool Owns(ProposalChannel c, string alias) => Slot(c, alias) is not null;

    private static MaterialSlot? Slot(ProposalChannel channel, string alias)
    {
        foreach (var slot in channel.Materials)
            if (slot.Alias == alias) return slot;
        return null;
    }

    private static ProposalRule? Rule(ProposalChannel? channel, string question)
    {
        if (channel is null) return null;
        foreach (var rule in channel.Rules)
            if (rule.Question == question) return rule;
        return null;
    }

    private ProposalChannel? Owner(ProposalChannel c, string alias)
    {
        foreach (var owner in _channels)
            if (SameArea(c, owner) && Owns(owner, alias)) return owner;
        return null;
    }

    private ProposalChannel? Channel(string caller, string channel)
    {
        foreach (var c in _channels)
            if (c.Source == caller && c.Channel == channel) return c;
        return null;
    }

    private ProposalChannel? Authorized(ProposalState state, string caller, string channel, long epoch, string command)
    {
        var c = Channel(caller, channel);
        return c?.Epoch == epoch && !state.Disabled.Contains(caller) && !state.WriteBlocked.Contains(caller)
            && c.Commands.Contains(command) ? c : null;
    }

    private static ProposalChannel Freeze(ProposalChannel c)
    {
        if (!Key(c.Source) || !Key(c.Channel) || !Key(c.Subject) || !Key(c.Instance) || !Key(c.Scope) ||
            c.Epoch < 1 || c.Lifetime < 1 || !Keys(c.Commands, 6) || c.Commands.Length == 0 ||
            c.Commands.Any(k => k is not ("propose" or "update" or "withdraw" or "material" or "invalidate" or "suggest")) ||
            !Keys(c.Rules.Select(r => r.Question).ToArray(), 16) ||
            !Keys(c.Materials.Select(m => m.Alias).ToArray(), 16))
            throw new ArgumentException("提案通道或命令配置无效。");
        foreach (var m in c.Materials)
            if (!Keys(m.Readers, 128) || !Keys(m.Audiences, 32) || m.Grade is < 1 or > 3)
                throw new ArgumentException("材料读者或依据等级无效。");
        foreach (var r in c.Rules)
            if (!Key(r.Topic) || r.Required.Length == 0 || !Keys([..r.Required, ..r.Optional ?? []], 16) ||
                r.Required.Length > 4)
                throw new ArgumentException("题型依赖重复或超出提案上限。");
        return c with
        {
            Commands = [..c.Commands],
            Rules = c.Rules.Select(r => r with { Required = [..r.Required], Optional = [..r.Optional ?? []] }).ToArray(),
            Materials = c.Materials.Select(m => m with { Readers = [..m.Readers], Audiences = [..m.Audiences] }).ToArray()
        };
    }

    private ProjectionGrant FreezeGrant(ProjectionGrant g)
    {
        var c = Channel(g.Source, g.Channel);
        if (c is null || !Key(g.Reader) || !Key(g.Alias) ||
            g.Operation is not ("context" or "problem_status" or "problem_result") ||
            g.Operation == "context" && (g.MaterialAlias is null || !Owns(c, g.MaterialAlias)) ||
            g.Answers is { Length: > 64 } ||
            g.Answers?.Any(a => string.IsNullOrWhiteSpace(a) || a.Length > 64) == true)
            throw new ArgumentException("读取别名、材料或答案白名单无效。");
        return g with { Answers = [..g.Answers ?? []] };
    }

    // 取排他截止的最小值，避免最大时长和当前刻度相加溢出。
    private static long Limit(long now, long expires, long lifetime) =>
        expires - now <= lifetime ? expires : now + lifetime;
}
