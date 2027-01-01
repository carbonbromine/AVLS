// ============================================================================
// 模块分层：Domain / Society（Avls.Life.Society）
// 文件职责：绑定个人的自然语言机会与真实 Activity 会话，只在完成时向公共协调者递交原对象、原条件和原话。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind;
using Avls.Life.Participation;

namespace Avls.Life.Society;

/// <summary>仅本人保存的相遇片段。发言原文和事实叙述始终分开。</summary>
/// <param name="Number">原事件号。</param>
/// <param name="At">逻辑时刻。</param>
/// <param name="Kind">客观变化种类。</param>
/// <param name="Mine">是否由本人发起。</param>
/// <param name="Words">实际传递的原话，未讲话为空。</param>
/// <param name="Text">本人的所见所闻。</param>
/// <param name="Weight">可用于评价对方的证据分量，自己说话不产生新依据。</param>
public sealed record Moment(long Number, long At, string Kind, bool Mine, string Words, string Text, int Weight);

/// <summary>个人可审计的相识记录。只在见过这个人以后出现，不公开给其他角色。</summary>
/// <param name="Topic">稳定的本地个人线索。</param>
/// <param name="Name">本人此时能辨认的称呼。</param>
/// <param name="Named">是否已听到对方介绍。</param>
/// <param name="Introduced">本人是否已向对方介绍自己。</param>
/// <param name="Here">是否还能当面交流。</param>
/// <param name="Visits">共处次数。</param>
/// <param name="Heard">实际听到的发言次数。</param>
/// <param name="Sent">实际送到的发言次数。</param>
/// <param name="Trades">成功转手次数。</param>
/// <param name="Jobs">成功合作次数。</param>
/// <param name="Recent">最近八个片段。</param>
public sealed record Contact(string Topic, string Name, bool Named, bool Introduced, bool Here, long Visits,
    long Heard, long Sent, long Trades, long Jobs, Moment[] Recent);

/// <summary>每个居民各自拥有的当面交流、提案和合作参与者。与外界手机来信是两种不同的许可。</summary>
[Plugin("social")]
public sealed partial class SocialPlugin : IAvlsPlugin
{
    private readonly SocietyRules _rules;
    private readonly string _me;
    private readonly string[] _peers;
    private sealed record Speech(string Target, long OperationKey, string Text);
    private sealed record Check(string Peer, long Session);
    private sealed record Option(Possibility Offer, Gesture Gesture);
    private sealed record Link(Contact? Person, int Page, Moment? Basis, Impression? Shown, Option[] Options);
    private readonly StateRef<Link[]> _links;
    private readonly StateRef<Outbox> _active = StateRef.Define("active", new Outbox(null));
    private readonly StateRef<Outbox> _ready = StateRef.Define("ready", new Outbox(null));
    private readonly StateRef<long> _revision = StateRef.Define("revision", 0L);
    private readonly ParticipationClock _clock = new("social", interruptible: true);

    /// <summary>稳定的私人线索只由宿主与现场共同绑定，模型不能按姓名查询居民。</summary>
    /// <param name="rules">本世界的已验证约定。</param>
    /// <param name="member">实际的局部作用域。</param>
    public SocialPlugin(SocietyRules rules, string member)
    {
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
        _me = rules.FaceOf(member).Member;
        _peers = rules.People.Select(p => p.Member).Where(m => m != member).ToArray();
        _links = StateRef.Define("links", _peers.Select(_ => new Link(null, 0, null, null, [])).ToArray());
    }

    private static string Topic(int index) => FormattableString.Invariant($"person_{index}");

    /// <summary>每人一条独立线路，最多七条，不因称呼、地点或会话变化另建关系。</summary>
    public SensePort[] Ports => _peers.Select((_, i) => new SensePort("social", Topic(i), 95,
        ["speak", "respond", "consider", "teamwork"], UntilReplaced: true, AllowsDuration: true) { Personal = true }).ToArray();

    /// <summary>发言、无附言的回应、实际合作投入走各自允许的动作参数和身体约束。</summary>
    public ActionBinding[] Actions =>
    [
        ActionBinding.For<Speech, EffectResult>(new("speak", "social.speak", [new("voice", 20, 25, Awake: true)],
            [new("Started", Effect.Running), new("Declined", Effect.Choose)], TargetField: "target", IdPath: "sessionId")
            { InterruptCommand = "interrupt" }),
        ActionBinding.For<Speech, EffectResult>(new("respond", "social.respond", [new("answer", 20, 25, Awake: true)],
            [new("Started", Effect.Running), new("Declined", Effect.Choose)], TargetField: "target", IdPath: "sessionId")
            { InterruptCommand = "interrupt" }),
        _clock.Bind("consider", "social.consider", new("think", 15, 20, Awake: true)),
        _clock.Bind("teamwork", "social.teamwork", new("joint", 45, 60, Hands.Either, Awake: true))
    ];

    /// <summary>只允许 Activity 代本人开始和中断。外界和另一位居民都无权代答或直接投递。</summary>
    /// <param name="b">局部声明表。</param>
    public void Configure(PluginBuilder b)
    {
        b.RequireMind();
        _clock.Register(b);
        b.RequireState<string[]>("world.offerable");
        b.RequireState<string[]>("world.catalog");
        b.RequireCommand<Check, bool>("encounters.check");
        b.GrantRead(_ready, "encounters");
        b.Grant("show", "encounters", Access.Invoke);
        b.Grant("resolve", "encounters", Access.Invoke);
        b.Grant("contacts", "director", Access.Query);
        foreach (var name in new[] { "speak", "respond", "consider", "teamwork" }) b.Grant(name, "lc.activity", Access.Invoke);
        b.Constraint(c =>
        {
            if (c.States.Get(_ready).Current is not null ||
                (c.States.Get(_active).Current is not null) != _clock.Busy(c))
                throw new InvalidOperationException("现场行为的有效会话、待交付和终态不一致。");
        });
    }

    [Query("contacts", Description = "受信查验本人实际接触过的人和可核验的最近片段"), Export]
    private Contact[] Contacts(PluginQueryContext ctx) =>
        ctx.States.Get(_links).Select(x => x.Person).OfType<Contact>().ToArray();

    [Transaction("speak", Description = "投递本人针对所选对象明确说出的原话或金额"), Export]
    private EffectResult Speak(PluginTransactionContext ctx, [Description("本人冻结的当面机会")] string target,
        [Description("原活动键")] long operationKey, [Description("本人原话或明确数额")] string text) =>
        Begin(ctx, target, operationKey, "speak", text);

    [Transaction("consider", Description = "花时间考虑与这个人还能商讨的其他事情"), Export]
    private EffectResult Consider(PluginTransactionContext ctx, [Description("本人当前见到的机会")] string target,
        [Description("原活动键")] long operationKey) => Begin(ctx, target, operationKey, "consider", "");

    [Transaction("respond", Description = "提交现场行为，可带本人原话但不能改写条款"), Export]
    private EffectResult Respond(PluginTransactionContext ctx, [Description("本人冻结的机会")] string target,
        [Description("原活动键")] long operationKey, [Description("可选附言")] string text) =>
        Begin(ctx, target, operationKey, "respond", text);

    [Transaction("teamwork", Description = "为当前承诺实际投入本人那份工作"), Export]
    private EffectResult Teamwork(PluginTransactionContext ctx, [Description("当面合作条件")] string target,
        [Description("原活动键")] long operationKey) => Begin(ctx, target, operationKey, "teamwork", "");

    private EffectResult Begin(PluginTransactionContext ctx, string target, long key, string kind, string text)
    {
        var options = ctx.States.Get(_links).SelectMany(l => l.Options);
        var option = options.SingleOrDefault(x => x.Offer.Target == target && x.Offer.Key == kind);
        if (option?.Gesture is not { } step || _clock.Busy(ctx) ||
            !ctx.Invoke(new("encounters.check"), new Check(step.Peer, step.Session)).Result.GetBoolean())
            return EffectResult.Declined;
        int fen = 0;
        if (step.Verb is "Sell" or "Bid" or "Counter")
        {
            fen = option.Offer.Quantity?.Read(text) ?? 0;
            if (fen == 0 || step.Verb == "Bid" && !ctx.States.Get<string[]>("world.catalog").Contains(step.Asset) ||
                step.Verb == "Sell" && !ctx.States.Get<string[]>("world.offerable").Contains(step.Asset))
                return EffectResult.Declined;
            text = "";
        }
        else if (kind == "speak" || text.Length > 0)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 96 || text.Trim() != text ||
                text.Any(c => char.IsControl(c) || "「」“”\u2028\u2029".Contains(c))) return EffectResult.Declined;
            step = step with { Seconds = step.Seconds + (text.Length + 3) / 4 };
        }
        var result = _clock.Begin(ctx, target, key, TimeSpan.FromSeconds(step.Seconds));
        if (result.Status == "Started") ctx.States.Set(_active, new(new(key, step, fen, text, 0, false)));
        return result;
    }

    [Transaction("interrupt", Description = "在交付前放弃本次发言、回应或合作投入"), Export]
    private bool Interrupt(PluginTransactionContext ctx, [Description("原会话")] string sessionId,
        [Description("原尝试键")] long operationKey)
    {
        if (!_clock.Interrupt(ctx, sessionId, operationKey)) return false;
        ctx.States.Set(_active, new(null));
        return true;
    }

    // 此时其它居民的预测可能尚未执行。直到协调帧才确认在场、条款和最终成败。
    [Transaction("finish", Modes = Access.Predict)]
    private void Finish(PluginTransactionContext ctx)
    {
        var action = ctx.States.Get(_active).Current ?? throw new InvalidOperationException("缺少现场会话。");
        long effort = _clock.Effective(ctx, action.Key) ?? throw new InvalidOperationException("缺少有效投入。");
        ctx.States.Set(_ready, new(action with { Due = true, Effort = effort }));
    }

    [Transaction("resolve", Description = "按原会话反馈当面行为是否真实完成"), Export]
    private void Resolve(PluginTransactionContext ctx, [Description("实际尝试键")] long key,
        [Description("当面行为的最终结果")] bool success)
    {
        var a = ctx.States.Get(_ready).Current;
        if (a is null || a.Key != key) throw new InvalidOperationException("交际尝试不匹配。");
        _clock.Finish(ctx, (_, actual, effort) => actual == key && a.Effort == effort && success);
        ctx.States.Set(_active, new(null));
        ctx.States.Set(_ready, new(null));
        if (success && a.Gesture.Verb == "Consider")
        {
            var links = ctx.States.Get(_links);
            int index = Array.IndexOf(_peers, a.Gesture.Peer);
            links[index] = links[index] with { Page = links[index].Page + 1 };
            ctx.States.Set(_links, links);
        }
    }
}
