// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：装配动作目录和可信读源，核对授权与请求高水位，预测补排及委托到期边界。
// ============================================================================

using System.Security.Cryptography;
using System.Text.Json;
using Avls.Framework;

namespace Avls.Life.Activity;

/// <summary>所有实例字段均为装配期固定配置，跨帧数据只能写入框架托管的状态。</summary>
internal sealed partial class Engine
{
    private readonly Store _store;
    private readonly string _authority;
    private readonly string _health;
    private readonly Dictionary<string, ActionBinding> _actions;
    private readonly Dictionary<string, string[]> _facts;
    private readonly Feedback? _feedback;

    internal Engine(string[] controllers, string authority, string health, ActionBinding[] actions, FactSource[] sources,
        FeedbackAccess? feedback = null)
    {
        if (controllers.Length == 0 || controllers.Any(x => x.Length > 64))
            throw new ArgumentException("必须提供合法控制者。", nameof(controllers));
        if (sources.Any(s => s.Provider.Length > 64 || s.Facts.Any(f => !Arguments.Name(f) || f == "session")))
            throw new ArgumentException("事实名必须为短标识且不能占用会话通知名称。", nameof(sources));
        _authority = authority;
        _health = health;
        _actions = actions.ToDictionary(a => a.Spec.Key, StringComparer.Ordinal);
        _facts = sources.ToDictionary(s => s.Provider, s => s.Facts.ToArray(), StringComparer.Ordinal);
        _store = new(controllers, actions);
        if (feedback is not null)
        {
            if (controllers.Contains(feedback.Reader))
                throw new ArgumentException("反馈读者不能兼任控制者。", nameof(feedback));
            _feedback = new(feedback, _store, _actions);
        }
    }

    /// <summary>消费方按同构参数声明决定占用命令，装配时同时核对布尔结果。</summary>
    private sealed record Claim(string DecisionRef, long OperationKey);
    private sealed record StopSession(string SessionId, long OperationKey);

    internal void Configure(PluginBuilder builder)
    {
        _store.Register(builder);
        builder.GrantRead(_store.Workload, _health);
        _feedback?.Register(builder);
        builder.RequireState<Decision[]>($"{_authority}.decisions");
        builder.RequireCommand<Claim, bool>($"{_authority}.claim");
        builder.RequireState<Capacity>($"{_health}.capacity");
        foreach (var controller in _store.Windows.Keys)
        {
            builder.Grant("submit", controller, Access.Invoke);
            builder.Grant("submit_since", controller, Access.Invoke);
            builder.Grant("handoff", controller, Access.Query);
            builder.Grant("control", controller, Access.Invoke);
            builder.Grant("status", controller, Access.Query);
        }
        builder.Grant("rebalance", _health, Access.Invoke);
        if (_authority != _health) builder.Grant("rebalance", _authority, Access.Invoke);
        var publishers = new HashSet<string>(_facts.Keys, StringComparer.Ordinal);
        foreach (var action in _actions.Values)
        {
            action.Contract.Require(builder, action.Spec);
            if (action.Spec.InterruptCommand is { } stop)
                builder.RequireCommand<StopSession, bool>($"{action.Provider}.{stop}", Access.Invoke, action.Spec.Version);
            if (action.Spec.Rules.Any(r => r.Effect is Effect.Running or Effect.Accepted))
                publishers.Add(action.Provider);
        }
        foreach (var publisher in publishers.Order(StringComparer.Ordinal))
        {
            var version = _actions.Values.FirstOrDefault(x => x.Provider == publisher)?.Spec.Version ?? "1.0";
            builder.RequireState<Evidence>($"{publisher}.evidence", version);
            builder.Grant("signal", publisher, Access.Invoke);
        }
        builder.Coordinate(Coordinate);
        builder.Predict(NextBoundary);
        builder.ValidateTransition(ctx => Validate(ctx.Current));
    }

    /// <summary>合并待补排时刻与在用委托失效时刻，只切分最近的正时间边界，重试由协调阶段执行。</summary>
    /// <param name="ctx">当前已提交世界的只读视图。</param>
    /// <param name="horizon">内核允许预测的最远时刻，包含该时刻。</param>
    /// <returns>没有待处理变化时为空，否则只返回一项私有预测。</returns>
    private IEnumerable<Prediction> NextBoundary(PluginReadContext ctx, TimeSpan horizon)
    {
        long now = ctx.Now.Ticks;
        long? next = null;
        void Consider(long due)
        {
            if (now < due && due <= horizon.Ticks && (next is null || due < next.Value)) next = due;
        }

        // 1. 即使没有持续投入也要准时补排。Armed 已由内核排期，Blocked 不能自行重试。
        var plans = _store.All(ctx.States);
        foreach (var plan in plans)
            if (plan.Wake.State == "NeedsSchedule") Consider(plan.Wake.Due);

        // 2. 只有在用委托的到期会截断本段产出。同刻的多个变化由一次协调统一处理。
        var grants = ctx.States.Get(_store.Ledger).Allocations;
        if (grants.Length > 0)
        {
            var active = plans.Where(p => grants.Any(g => g.Id == p.Id))
                .Select(p => p.Queue[0].Decision).ToHashSet(StringComparer.Ordinal);
            foreach (var decision in ctx.States.Get<Decision[]>($"{_authority}.decisions"))
                if (active.Contains(decision.Id)) Consider(decision.ExpiresAtTicks);
        }
        if (next is long at) yield return new(TimeSpan.FromTicks(at), "boundary");
    }

    internal Progress Status(PluginQueryContext ctx, long id) =>
        _store.Find(ctx.States, id) is { } p && p.Controller == ctx.Caller
            ? p.View() with { Participation = Participation(ctx, p) }
            : new(0, 0, null, "Hidden", 0, null, 0, null, "None", false);

    private Capacity CapacityOf(ReadStates states) => states.Get<Capacity>($"{_health}.capacity");
    private static Evidence EvidenceOf(ReadStates states, string provider) =>
        states.Get<Evidence>($"{provider}.evidence");

    /// <summary>从所有者重新读取决定。原会话已占用次数，复核时不能要求再剩一次。</summary>
    private Decision? Authority(PluginReadContext ctx, string controller, string reference, int required)
    {
        var entries = ctx.States.Get<Decision[]>($"{_authority}.decisions").Where(d => d.Id == reference).ToArray();
        return entries is [var d] && d.Controller == controller && !d.Revoked &&
            d.ExpiresAtTicks > ctx.Now.Ticks && d.Remaining >= required ? d : null;
    }

    private static Choice? Match(Decision decision, Planned item) =>
        decision.Choices.Where(x => x.ActionKey == item.Step.ActionKey && x.Target == item.Target).ToArray()
            is [var choice] && choice.MaxFeeFen >= 0 ? choice : null;

    private static bool Available(PluginTransactionContext ctx, ActionSpec spec) =>
        ctx.Discover(Access.Invoke).Any(c => c.Name == spec.Command && c.Version == spec.Version);

    private static Receipt Denied(string code, long number) => new(false, code, 0, 0, number);

    /// <summary>身份优先，同号先于版本核对。摘要涵盖命令种类、版本、完整参数与顺序。</summary>
    private Receipt? Replay<T>(PluginTransactionContext ctx, long number, T request, out string digest,
        long? minimumVersion = null)
    {
        digest = "";
        if (!_store.Windows.TryGetValue(ctx.Caller, out var symbol)) return Denied("Hidden", number);
        if (number <= 0) return Denied("InvalidRequest", number);
        // 1. 规范化静态对象顺序。畸形文本保留原值，以免与合法重放合并。
        object payload = request is SubmitRequest submit ? submit with
        {
            Steps = submit.Steps.Select(s => s with
                { ArgsJson = Arguments.Parse(s.ArgsJson)?.ToJsonString() ?? s.ArgsJson }).ToArray()
        } : request ?? throw new ArgumentNullException(nameof(request));
        // 新入口连同版本下限进入摘要。保持普通提交的既有字节序列，即使显式下限为一也区分入口。
        if (minimumVersion.HasValue) payload = new { entry = "submit_since", minimumVersion, request = payload };
        digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload, Arguments.Json)));
        // 2. 只有接纳根会移动高水位，已被淘汰的请求不能复用活动槽位。
        var window = ctx.States.Get(symbol);
        if (number > window.High) return null;
        var prior = window.Entries.FirstOrDefault(e => e.Receipt.RequestNo == number);
        if (prior is null) return Denied("Expired", number);
        return prior.Digest == digest ? prior.Receipt : Denied("Conflict", number);
    }

    /// <summary>保存接纳证明，保持每个控制者最近八条回执，与工作和计划同根生效。</summary>
    private Receipt Accept(PluginTransactionContext ctx, Plan plan, long number, string digest, int? slot = null)
    {
        _store.Put(ctx.States, plan, slot);
        var receipt = new Receipt(true, "Accepted", plan.Id, plan.Revision, number);
        var symbol = _store.Windows[ctx.Caller];
        ctx.States.Set(symbol, new(number, [.. ctx.States.Get(symbol).Entries.TakeLast(7), new(digest, receipt)]));
        return receipt;
    }
}
