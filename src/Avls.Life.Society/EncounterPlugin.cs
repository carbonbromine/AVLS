// ============================================================================
// 模块分层：Domain / Society（Avls.Life.Society）
// 文件职责：在所有人完成同刻预测后统一处理现场交际与交割，不读取任何人的人设、意图、见闻或钱包。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Payments;

namespace Avls.Life.Society;

/// <summary>只连接受信居民的物理在场、已实际做完的公开行为和匹配的结算端口。</summary>
[Plugin("encounters")]
public sealed partial class EncounterPlugin : IAvlsPlugin
{
    // 最坏边界上 28 对提案同时到期，另有 8 位成员分别完成一次发言。
    private const int RecentLimit = 8 * 7 / 2 + 8;
    private readonly SocietyRules _rules;
    private readonly StateRef<EncounterView> _ledger;
    private readonly StateRef<Presence[]> _here = StateRef.Define<Presence[]>("here", []);

    /// <summary>为每对居民分配固定位置。每个委托只有一份预算。</summary>
    /// <param name="rules">当前世界唯一的交往定义。</param>
    public EncounterPlugin(SocietyRules rules)
    {
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
        var pairs = rules.People.SelectMany((a, i) =>
            rules.People.Skip(i + 1).Select(b => new Acquaintance(a.Member, b.Member))).ToArray();
        var jobs = rules.Orders.Select(j => new OrderBook(j.Id, 0, 0, (long)j.RewardFen * j.Count)).ToArray();
        _ledger = StateRef.Define("ledger", new EncounterView(0, pairs, jobs, []));
    }

    /// <summary>逐主体核对权限。对账只读最近交割凭据，余额与背包只由各自所有者检查。</summary>
    /// <param name="b">当前装配声明。</param>
    public void Configure(PluginBuilder b)
    {
        foreach (var p in _rules.People)
        {
            string m = p.Member + ".";
            b.RequireState<string>(m + "world.here");
            b.RequireState<long>(m + "world.visit");
            b.RequireState<bool>(m + "body.awake");
            b.RequireState<Outbox>(m + "social.ready");
            b.RequireState<PeerReceipt>(m + "world.handover");
            b.RequireState<PeerReceipt>(m + "commerce.posting");
            b.RequireCommand<PeerPost, bool>(m + "world.exchange");
            b.RequireCommand<PeerPost, bool>(m + "commerce.post");
            b.RequireCommand<Showing, VoidResult>(m + "social.show");
            b.RequireCommand<Response, VoidResult>(m + "social.resolve");
            b.Grant("check", m + "social", Access.Invoke);
        }
        b.Grant("orient", "observer", Access.Execute);
        b.Grant("audit", "observer", Access.Query);
        b.Predict(Next);
        b.Coordinate((ctx, _) => Process(ctx));
        b.ValidateTransition(Validate);
    }

    [Query("audit", Description = "受信审计双边事实与委托支出"), Export]
    private EncounterView Audit(PluginQueryContext ctx) => ctx.States.Get(_ledger);

    [Transaction("orient", Modes = Access.Execute, Description = "在角色完成初次观察后建立现场联系"), Export]
    private void Orient(PluginTransactionContext ctx)
    {
        if (ctx.States.Get(_here).Length == 0) Process(ctx);
    }

    private Presence[] Places(ReadStates states) => _rules.People.Select(p => new Presence(p.Member,
        states.Get<string>(p.Member + ".world.here"), states.Get<long>(p.Member + ".world.visit"),
        states.Get<bool>(p.Member + ".body.awake"))).ToArray();

    // 离开或睡眠可能发生在零耗时命令中。申请一个最小正边界用于撤下过期的现场机会。
    // 真正的开工与交付仍查询物理在场，即使两个命令之间还没有经过一刻，也不能隔空交付。
    private IEnumerable<Prediction> Next(PluginReadContext ctx, TimeSpan horizon)
    {
        if (horizon <= ctx.Now) yield break;
        var now = ctx.Now.Ticks;
        long deadline = long.MaxValue;
        foreach (var pair in ctx.States.Get(_ledger).Pairs)
        {
            if (pair.Offer is not { } t) continue;
            deadline = Math.Min(deadline, t.Until);
            if (t.Accepted && _rules.Reminder(t) is var at && at > now) deadline = Math.Min(deadline, at);
        }
        if (!ctx.States.Get(_here).SequenceEqual(Places(ctx.States))) deadline = now + 1;
        if (deadline > now && deadline <= horizon.Ticks && deadline != long.MaxValue)
            yield return new(TimeSpan.FromTicks(deadline), "boundary");
    }

    [Transaction("boundary", Modes = Access.Predict)]
    private void Boundary(PluginTransactionContext ctx) { }

    [Transaction("check", Description = "仅复核调用者原本可见的一次连续共处"), Export]
    private bool Check(PluginTransactionContext ctx, [Description("已经注意到的对象")] string peer,
        [Description("原连续现场号")] long session)
    {
        string me = _rules.People.Single(p => ctx.Caller == p.Member + ".social").Member;
        var pair = ctx.States.Get(_ledger).Pairs.SingleOrDefault(p => p.Involves(me) && p.Other(me) == peer);
        if (pair is null || session == 0 || pair.Session != session) return false;
        var actual = Places(ctx.States);
        var old = ctx.States.Get(_here);
        return actual.Where(p => pair.Involves(p.Member)).All(p => old.Contains(p));
    }

    // 一次协调帧的局部工作区，只在本次事务里存在，任何下游异常由内核整根回滚。
    private sealed class Round(PluginTransactionContext ctx, EncounterView prior, Presence[] people)
    {
        internal PluginTransactionContext Context => ctx;
        internal long Now => ctx.Now.Ticks;
        internal string Place(string who) => people.Single(p => p.Member == who).Place;
        internal Acquaintance[] Pairs => prior.Pairs;
        internal OrderBook[] Orders => prior.Orders;
        internal List<Dispatch> Changes { get; } = [];
        internal long Next => checked(prior.High + Changes.Count + 1);

        internal void Record(string kind, string who, string peer, Attempt? a, Terms? t = null,
            PeerReceipt? first = null, PeerReceipt? second = null)
        {
            string words = a?.Words ?? "";
            var e = new Encounter(Next, Now, kind, who, peer, Place(who), a?.Key ?? 0, a?.Effort ?? 0,
                words.Length, t, first, second);
            Changes.Add(new(e, words));
        }

        internal EncounterView Finish() => new(Next - 1, Pairs, Orders,
            [.. prior.Recent.Concat(Changes.Select(c => c.Fact)).TakeLast(RecentLimit)]);
    }

    private void Process(PluginTransactionContext ctx)
    {
        var here = Places(ctx.States);
        var prior = ctx.States.Get(_here);
        var ledger = ctx.States.Get(_ledger);
        var round = new Round(ctx, ledger, here);
        bool moved = !prior.SequenceEqual(here);
        if (moved) ctx.States.Set(_here, here);
        CheckPresence(round, prior, here);
        // 同刻撤回优先于同意。已经开始的合作先核实际投入，新的竞争按事件号轮换顺位。
        var arrivals = here.Select((p, i) => (p.Member, Rank: (i + here.Length - ledger.High % here.Length) % here.Length,
            Action: ctx.States.Get<Outbox>(p.Member + ".social.ready").Current))
            .Where(x => x.Action is { Due: true }).OrderBy(x => x.Action!.Gesture.Verb switch
            {
                "Withdraw" or "Decline" or "Quit" => 0, "Work" => 1, _ => 2
            }).ThenBy(x => x.Rank);
        foreach (var arrival in arrivals)
        {
            var attempt = arrival.Action!;
            bool success = attempt.Effort == attempt.Gesture.Seconds * TimeSpan.TicksPerSecond &&
                Apply(round, arrival.Member, attempt);
            ctx.Invoke(new(arrival.Member + ".social.resolve"), new Response(attempt.Key, success));
        }
        if (moved || round.Changes.Count != 0) ctx.States.Set(_ledger, round.Finish());
        foreach (var p in here)
        {
            var present = round.Pairs.Where(x => x.Involves(p.Member) && x.Session > 0).ToArray();
            var news = round.Changes.Where(x => x.Fact.From == p.Member || x.Fact.To == p.Member).ToArray();
            if (!moved && present.Length == 0 && news.Length == 0) continue;
            var jobs = round.Orders.Where(b => _rules.Job(b.Id) is var j && j.Site == p.Place &&
                p.Awake && b.Done + b.Held < j.Count).Select(b => b.Id).ToArray();
            ctx.Invoke(new(p.Member + ".social.show"), new Showing(new(present, jobs, news)));
        }
    }

    private void CheckPresence(Round round, Presence[] old, Presence[] here)
    {
        for (int i = 0; i < round.Pairs.Length; i++)
        {
            var p = round.Pairs[i];
            var a = here.Single(x => x.Member == p.A);
            var b = here.Single(x => x.Member == p.B);
            bool together = a.Awake && b.Awake && a.Place != "enroute" && a.Place == b.Place;
            bool continuous = p.Session > 0 && together && old.Contains(a) && old.Contains(b);
            if (p.Offer is { } t && (!continuous || round.Now >= t.Until))
            {
                if (t.Accepted) Reserve(round, t.Asset, -1);
                round.Record(continuous ? "Expired" : "Separated", p.A, p.B, null, t);
                p = p with { Offer = null };
            }
            if (!continuous)
                p = together ? p with { Session = checked(p.Visits + 1), Visits = checked(p.Visits + 1) }
                    : p with { Session = 0 };
            round.Pairs[i] = p;
        }
    }
}
