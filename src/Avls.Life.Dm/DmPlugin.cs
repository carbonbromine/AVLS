// ============================================================================
// 模块分层：Domain / Dm（Avls.Life.Dm）
// 文件职责：接收角色原文，统一消费主观窗口，签发限次决定并仅经 Activity 提交。
// ============================================================================

using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind;

namespace Avls.Life.Dm;

/// <summary>单角色的自然语言编排者和一次性决定所有者。</summary>
/// <remarks>只允许一项前台投入和有限的已让出投入的原安排。Activity 仍独占排期和执行权，提供者仍独占业务真值。</remarks>
[Plugin("lc.dm")]
public sealed partial class DmPlugin : IAvlsPlugin
{
    // 冻结翻译表，避免应用启动后通过改写别名改变同一句话的含义。
    private readonly Dictionary<(string, string, string), Route> _routes;
    private readonly bool _semantic;

    // 始终保留最近十六轮的精确回执依据，淘汰后仍受 Mind 单调轮号约束。
    private sealed record Accepted(long Turn, string Text, Meaning? Meaning);
    private sealed record Pending(long Id, Grounding Ground, string Action, long Key, Grounding? Follow, string Decision);
    private readonly StateRef<Accepted[]> _log = StateRef.Define<Accepted[]>("log", []);
    private readonly StateRef<Decision[]> _decisions = StateRef.Define<Decision[]>("decisions", []);
    private readonly StateRef<long> _requests = StateRef.Define("requests", 0L);
    private readonly StateRef<Review> _review = StateRef.Define<Review>("review", new(0, "Idle", 0, 0, ""));
    private sealed record Held(Pending? Pending);
    private readonly StateRef<Held> _held = StateRef.Define<Held>("held", new(null));

    /// <summary>安装可信映射，不根据外部文本选择能力名。</summary>
    /// <param name="routes">以来源、主题、机会类别为唯一键的映射集，可以为空。</param>
    /// <param name="semantic">要求独立解释服务，关闭时保留离线本地协议及旧记录的兼容性。</param>
    /// <exception cref="ArgumentException">重复映射或空白动作、非法别名。</exception>
    public DmPlugin(Route[] routes, bool semantic = false)
    {
        ArgumentNullException.ThrowIfNull(routes);
        if (routes.Any(r => string.IsNullOrWhiteSpace(r.Source) || string.IsNullOrWhiteSpace(r.Topic) ||
                string.IsNullOrWhiteSpace(r.Key) || string.IsNullOrWhiteSpace(r.Action) ||
                r.OptionalQuote && r.QuotedText || r.DirectQuote && !r.QuotedText ||
                r.Aliases.Any(alias => string.IsNullOrWhiteSpace(alias) || alias.Length > 64)))
            throw new ArgumentException("意图映射不合法。", nameof(routes));
        _semantic = semantic;
        _routes = routes.ToDictionary(r => (r.Source, r.Topic, r.Key), r => r with
            { Aliases = semantic ? [] : [.. r.Aliases] });
    }

    // 具名包络与生成器参数一一对应，装配时即发现跨插件形状漂移。
    private sealed record TakeInput(long Turn, string Text);
    private sealed record AttemptInput(Grounding Item, long OperationKey);
    private sealed record Reflection(string Text, bool Recall, bool Clarify, Suggestion? Candidate, PersonalResult? Result,
        RecallSubject? Subject);
    private sealed record AimInput(Grounding? Item, long Reminder);
    private sealed record PlanInput(SubmitRequest Request);
    private sealed record ControlInput(ControlRequest Request);
    private sealed record ActivityInput(long ActivityId);

    /// <summary>仅开放模型意图、受信驱动入口和 Activity 的决定读权与占用权。</summary>
    /// <param name="builder">本编排者的装配作用域。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("intend", "actor", Access.Execute);
        builder.Grant("prepare", "director", Access.Execute);
        builder.Grant("reconcile", "director", Access.Execute);
        builder.Grant("observe_action", "director", Access.Execute);
        builder.Grant("inspect", "director", Access.Query);
        builder.Grant("next", "director", Access.Query);
        builder.Grant("meaning_request", "director", Access.Query);
        builder.Grant("was_accepted", "director", Access.Query);
        builder.Grant("resolve", "director", Access.Execute);
        builder.Grant("claim", "lc.activity", Access.Invoke);
        builder.GrantRead(_decisions, "lc.activity");
        builder.RequireCommand<bool>("lc.mind.open");
        builder.RequireCommand<TakeInput, Focus>("lc.mind.take");
        builder.RequireCommand<Reflection, VoidResult>("lc.mind.reflect");
        builder.RequireCommand<AimInput, bool>("lc.mind.plan");
        builder.RequireQuery<Preview>("lc.mind.preview");
        builder.RequireQuery<Awakening>("lc.mind.wake");
        builder.RequireQuery<bool>("lc.mind.room");
        builder.RequireQuery<PulseInput, Awakening>("lc.mind.watch");
        builder.RequireCommand<PulseInput, WatchMoment>("lc.mind.attend");
        builder.RequireCommand<ResponseInput, bool>("lc.mind.respond");
        builder.RequireCommand<ResumeInput, bool>("lc.mind.resume");
        builder.RequireCommand<LossInput, bool>("lc.mind.lose_pause");
        builder.RequireQuery<RetainedInput, bool>("lc.mind.retained");
        builder.RequireCommand<AttemptInput, bool>("lc.mind.begin_attempt");
        builder.RequireCommand<PlanInput, Receipt>("lc.activity.submit");
        builder.RequireCommand<ControlInput, Receipt>("lc.activity.control");
        builder.RequireQuery<ActivityInput, HandoffView>("lc.activity.handoff");
        builder.RequireQuery<ActivityInput, Progress>("lc.activity.status");
    }

    private static void Reflect(PluginTransactionContext ctx, string text, bool recall = false, bool clarify = false,
        Suggestion? candidate = null, PersonalResult? result = null, RecallSubject? subject = null) =>
        ctx.Invoke(new("lc.mind.reflect"), new Reflection(text, recall, clarify, candidate, result, subject));

    // 所有提交和撤回共享同一请求序列。不能用轮号推断控制号。
    private long Next(PluginTransactionContext ctx)
    {
        long next = checked(ctx.States.Get(_requests) + 1);
        ctx.States.Set(_requests, next);
        return next;
    }

    // 只证实表态是否被原子消费。即使提交了等待、澄清或暂缓，也不代表任何外界行动已生效。
    [Query("was_accepted", Description = "核对指定窗口与原句是否已有一致的消费回执"), Export]
    private bool WasAccepted(PluginQueryContext ctx, [Description("原观察窗口")] long turn,
        [Description("本人最终的原句")] string text) =>
        ctx.States.Get(_log).Any(record => record.Turn == turn && record.Text == text);

    [Transaction("intend", Modes = Access.Execute, Consumable = true, Description = "提交本轮的一句话"), Export]
    private void Intend(PluginTransactionContext ctx, [Description("当前主观窗口")] long turn,
        [Description("角色的自然语言意图")] string text)
    {
        string input = text.Trim();
        if (input.Length is < 1 or > 200 || text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
        {
            ctx.Reject("Invalid", "意图须为一句简短的话。");
            return;
        }
        // 1. 重放判断先于窗口检查。窗口已关闭也能确认原文，不能换一句话重新决定。
        var log = ctx.States.Get(_log);
        if (log.FirstOrDefault(e => e.Turn == turn) is { } prior)
        {
            if (prior.Text != input) ctx.Reject("Conflict", "此轮已有决定。");
            return;
        }
        if (CheckPause(ctx) is { Kind: not "Held" })
        {
            ctx.Reject("Stale", "搁置的事项需要先核对。");
            return;
        }
        if (ctx.States.Get(_held).Pending is { } held)
        {
            RespondToAction(ctx, held, turn, input, log);
            return;
        }
        if (_semantic && Reserve(ctx, turn, input)) return;
        var focus = Take(ctx, turn, input);
        if (ActionChoice.IsDiscard(Statement(input)))
        {
            Discard(ctx, turn, input, focus, log);
            return;
        }
        var reading = _semantic ? ControlReading(input, focus) : Language.Interpret(input, focus, _routes);
        Commit(ctx, turn, input, focus, reading, null);
    }

    private static Focus Take(PluginTransactionContext ctx, long turn, string text) =>
        ctx.Invoke(new("lc.mind.take"), new TakeInput(turn, text)).Result.ReadAs<Focus>();

    // 两条解释路径共用消费日志、授权与真实提交。语义序号到此已被替换为本轮原始依据。
    private void Commit(PluginTransactionContext ctx, long turn, string input, Focus focus, Reading reading, Meaning? meaning)
    {
        var log = ctx.States.Get(_log);
        ctx.States.Set(_log, [.. log.TakeLast(15), new(turn, input, meaning)]);
        // 在许可或核对之前处理正文约束。语义模型只选做法，不能从闲谈中提取或替换本人要报的数值。
        if (reading.Evidence?.Option is { Quantity: { } quantity } option &&
            reading.Kind is "Act" or "Proposed" && quantity.Read(reading.Quote) == 0)
            reading = new("Clarify", quantity.Guidance(option.Phrase));
        if (_semantic) RememberQuestion(ctx, turn, input, focus, reading);

        if (reading.Kind is "Deferred" or "Released")
        {
            bool defer = reading.Kind == "Deferred";
            var choice = defer ? new AimInput(focus.Confirmation, 0) : new AimInput(null, focus.Reminder);
            bool ok = ctx.Invoke(new("lc.mind.plan"), choice).Result.GetBoolean();
            string note = !ok ? "我暂时没能调整挂心的事。" : defer
                ? $"我决定把“{focus.Confirmation!.Option.Phrase}”留待以后再考虑，还没有做。" : "我暂时把这件事放下了。";
            Reflect(ctx, note);
            ctx.States.Set(_review, new(turn, ok ? reading.Kind : "PlanLimit", 0, 0, ""));
            return;
        }

        // 2. 不确定的自然语言只能成为一次未执行的体验。等待由 Mind 自己的回顾间隔结束。
        if (reading.Evidence is not { } item || reading.Route is not { } route)
        {
            if (reading.Feedback.Length != 0)
                Reflect(ctx, reading.Feedback, reading.Kind == "Recall",
                    reading.Kind is "Compound" or "Clarify" or "Ambiguous" or "Proposed",
                    reading.Evidence is null ? null : new Suggestion(reading.Evidence, _semantic ? input : "",
                        reading.Quote, reading.Later, reading.Follow), subject: reading.Subject);
            ctx.States.Set(_review, new(turn, reading.Kind, 0, 0, ""));
            return;
        }

        // 3. 原来亲自搁置的同一机会不能新建副本。必须经普通表态、当下焦点与原尝试三方核对。
        if (ctx.States.Get(_shelf).SingleOrDefault(x => x.Task.Ground == item) is { } parked)
        {
            Resume(ctx, parked, turn, focus, reading);
            return;
        }
        // 决定、活动接纳和窗口消费同根提交。目标由当时的来源指定，文本只能作为引语值。
        string decision = "d" + turn.ToString(CultureInfo.InvariantCulture);
        // 长期仍可见的物件不等于无限期授权。一次决定最多覆盖一日，任何更早的来源失效优先。
        long day = ctx.Now.Ticks > long.MaxValue - TimeSpan.TicksPerDay ? long.MaxValue : ctx.Now.Ticks + TimeSpan.TicksPerDay;
        ctx.States.Set(_decisions, [.. ctx.States.Get(_decisions),
            new(decision, "lc.dm", [new(route.Action, item.Option.Target)], Math.Min(item.Until, day), 1)]);
        string target = item.Option.Target;
        string args = reading.Quote is not null || route.OptionalQuote
            ? JsonSerializer.Serialize(new { target, text = reading.Quote ?? "" })
            : JsonSerializer.Serialize(new { target });
        var receipt = ctx.SubmitActivity(new(Next(ctx), null, 0, Change.Create, decision,
            [new("act", route.Action, "1.0", args, [])], new(StopKind.Complete)));
        if (!receipt.Accepted)
        {
            RemoveDecision(ctx, decision);
            ctx.States.Set(_review, new(turn, "NotAdmitted", 0, 0, route.Action));
            Reflect(ctx, "这次没能开始，得重新考虑。");
            return;
        }
        ctx.States.Set(_held, new(new(receipt.ActivityId, item, route.Action, 0, reading.Follow, decision)));
        ctx.States.Set(_review, new(turn, "Admitted", receipt.ActivityId, 0, route.Action));
    }

    [Transaction("claim", Description = "仅在真实尝试前复核来源并占用一次决定"), Export]
    private bool Claim(PluginTransactionContext ctx, [Description("原决定")] string decisionRef,
        [Description("Activity 发放的尝试键")] long operationKey)
    {
        var pending = ctx.States.Get(_held).Pending;
        if (pending is null || operationKey <= 0 || DecisionOf(ctx, pending) is not { } d ||
            d.Id != decisionRef || d.Revoked || d.ExpiresAtTicks <= ctx.Now.Ticks) return false;
        if (pending.Key > 0) return pending.Key == operationKey;

        // 即便提交成功，排队期间原机会仍可能已被提供者撤回。此处只核对，不取新的选择。
        if (d.Remaining != 1 || !ctx.Invoke(new("lc.mind.begin_attempt"),
                new AttemptInput(pending.Ground, operationKey)).Result.GetBoolean())
            return false;
        ctx.States.Set(_held, new(pending with { Key = operationKey }));
        ctx.States.Set(_decisions, ctx.States.Get(_decisions).Select(x =>
            x.Id == decisionRef ? x with { Remaining = 0 } : x).ToArray());
        return true;
    }
}
