// ============================================================================
// 模块分层：Domain / Plugin - Life Core（Avls.LifeCore）
// 文件职责：维护每个人的认知轮次和单个前台活动，连接感知、记忆、行动提供者及真实的内核预约。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.LifeModel;

namespace Avls.LifeCore;

/// <summary>应用端核对活动开始、打断和自动继续的只读投影。</summary>
/// <param name="Turn">最近的认知代次。</param>
/// <param name="Act">正在进行的活动，空闲为无。</param>
/// <param name="Due">活动计划完成的逻辑刻度，空闲为零。</param>
/// <param name="Wake">最近一次唤醒的日志序号。</param>
public sealed record ActivityStatus(long Turn, Act? Act, long Due, long Wake);

/// <summary>认知机会和活动生命周期的唯一写入者。模型只可查看本人和提交本轮的一项意图。</summary>
/// <remarks>插件间同步调用、记录、预约与撤销均在同一个内核根内生效。外部推理不能进入事务。</remarks>
/// <param name="actors">已登记的模型主体。</param>
/// <param name="providers">提供标准 offer 与 finish 的插件名，仅装配方可设定。</param>
[Plugin("life")]
public sealed partial class LifePlugin(IEnumerable<string> actors, IEnumerable<ActivitySource> providers) : IAvlsPlugin
{
    // 每人单独的状态槽。Since 为本次连续活动上一次显式决定或习惯的证据编号。
    private sealed record Mind(long Turn, long Since, long Wake, string Reason, Activity? Active,
        Noticed[] Recent, Noticed[] Standing);

    private readonly Dictionary<string, StateRef<Mind>> _people = actors.ToDictionary(id => id,
        id => StateRef.Define(id, new Mind(1, 0, 0, "安排接下来的事情", null, [], [])));
    private readonly Activities _activities = new(providers);

    /// <summary>装配每个主体的两个入口、提供者的固定契约和独立审计端。</summary>
    /// <param name="builder">本次应用声明器，授权只对本实例有效。</param>
    public void Configure(PluginBuilder builder)
    {
        foreach (var (id, state) in _people)
        {
            builder.RegisterState(state);
            builder.Grant("observe", id, Access.Query);
            builder.Grant("intend", id, Access.Execute);
        }
        _activities.Bind(builder);
        foreach (var source in new[] { "body", "world", "notes" }) builder.Grant("stimulate", source, Access.Invoke);
        builder.Grant("inspect", "audit", Access.Query);
        builder.RequireCommand<Evidence, long>("trace.add");
        builder.RequireQuery<ActorRef, Personality>("persona.self");
        builder.RequireQuery<ActorRef, Scene>("world.look");
        builder.RequireQuery<ActorRef, int>("bank.balance");
        builder.RequireQuery<ActorRef, Capacity>("body.capacity");
        builder.Require("perception");
        builder.Require("memory");
    }

    private static Personality Self(PluginQueryContext ctx, string actor) =>
        ctx.Query<Personality>("persona.self", new ActorRef(actor));

    [Query("observe", Description = "只有空闲且需要安排下一步时，返回本人的主观视角。"), Export]
    private Perspective? Observe(PluginQueryContext ctx)
    {
        string actor = ctx.Caller;
        var person = ctx.States.Get(_people[actor]);
        if (person.Active is not null) return null;

        // 近景、记忆和可选动作来自同一只读视图。持续感受保留原始时刻，不冒充新刺激。
        var scene = ctx.Query<Scene>("world.look", new ActorRef(actor));
        var seen = person.Recent.Where(n => ctx.Now.Ticks - n.View.At <= 30 * TimeSpan.TicksPerMinute)
            .Select(n => n.View).ToArray();
        var needs = person.Standing.Select(n => n.View).ToArray();
        var cues = seen.Concat(needs).Select(o => o.Signal.Topic).Append(scene.Place).Concat(scene.Items.Select(i => i.Purpose))
            .Where(t => t.Length > 0).Distinct().ToArray();
        return new(actor, person.Turn, ctx.Now.Ticks, person.Reason, Self(ctx, actor), scene,
            ctx.Query<int>("bank.balance", new ActorRef(actor)), needs, seen,
            ctx.Query<Memory[]>("memory.recall", new { actor, cues }),
            _activities.Available(ctx, actor).Select(c => c.Offer).ToArray());
    }

    [Query("focus", Description = "向活动提供者投影此刻可以用于任务的能力。"), Export]
    private Capacity Focus(PluginQueryContext ctx, [Description("活动参与人")] string actor) =>
        Attention.Allocate(ctx.Query<Capacity>("body.capacity", new ActorRef(actor)),
            ctx.States.Get(_people[actor]).Recent, ctx.Now.Ticks);

    [Query("inspect", Description = "审计当前活动与待决代次，不公开预约凭据。"), Export]
    private ActivityStatus Inspect(PluginQueryContext ctx, [Description("核对的人物")] string actor)
    {
        var p = ctx.States.Get(_people[actor]);
        return new(p.Turn, p.Active?.Choice.Offer.Act, p.Active?.Due ?? 0, p.Wake);
    }

    [Transaction("intend", Modes = Access.Execute, Consumable = true, Description = "选择本人本轮的一项尝试。"), Export]
    private void Intend(PluginTransactionContext ctx, [Description("认知轮次")] long turn,
        [Description("观察时刻")] long at, [Description("希望尝试的动作与个人看法")] Intent intent)
    {
        // 1. 身份来自调用帧，重新取目录。旧回答、重复投递和未实现愿望不能产生经历或副作用。
        string actor = ctx.Caller;
        var p = ctx.States.Get(_people[actor]);
        if (p.Active is not null || turn != p.Turn || at != ctx.Now.Ticks)
        {
            ctx.Reject("STALE", "本次认知机会已经失效。");
            return;
        }
        var choice = _activities.Available(ctx, actor).SingleOrDefault(c => c.Offer.Act == intent.Act);
        if (choice is null || intent.Belief is not { Length: <= 96 } || intent.Belief.Any(char.IsControl))
        {
            ctx.Reject("UNAVAILABLE", "本轮无法执行这项意图。");
            return;
        }

        // 2. 主观判断永远走单独的信念通道。即便人物确信已买到，商店和余额也不会因这句话变化。
        long parent = p.Wake;
        if (!string.IsNullOrWhiteSpace(intent.Belief))
        {
            long memoryId = ctx.Invoke<long>("memory.believe", new { actor, topic = choice.Offer.Purpose, text = intent.Belief });
            parent = ctx.Invoke<long>("trace.personal", new { actor, kind = "belief", detail = intent.Belief, parent, memoryId });
        }
        Begin(ctx, actor, p, choice, "decision", parent);
    }

    private void Begin(PluginTransactionContext ctx, string actor, Mind p, Choice choice, string kind, long parent,
        Choice? resume = null)
    {
        // 仍在持续的感受是这次选择的可用证据，不能据此断言模型内部实际采纳了哪一条。
        long[] parents = kind == "decision" ? [parent, .. p.Standing.Select(n => n.Evidence)] : [parent];
        long start = ctx.Invoke<long>("trace.add", new Evidence(actor, kind,
            $"{choice.Offer.Title}（{choice.Offer.Minutes} 分钟）", parents));
        var activity = _activities.Schedule(ctx, actor, choice, start, resume);
        ctx.States.Set(_people[actor], p with
        {
            Active = activity,
            Since = kind is "decision" or "habit" ? start : p.Since
        });
    }

    // 只能产生待决机会。这里既不选择新行动也不直接调用模型，避免在事务中等待网络。
    private void Wake(PluginTransactionContext ctx, string actor, Mind p, string reason, params long[] causes)
    {
        long wake = ctx.Invoke<long>("trace.add", new Evidence(actor, "wake", reason, causes));
        ctx.States.Set(_people[actor], p with { Active = null, Wake = wake, Reason = reason, Turn = checked(p.Turn + 1) });
    }

    [Transaction("complete", Modes = Access.Schedule)]
    private void Complete(PluginTransactionContext ctx, string actor, long start)
    {
        // 1. 存在的预约必须与当前代次一致。已中断的预约应已物理撤销，残留属于协议错误。
        var p = ctx.States.Get(_people[actor]);
        if (p.Active is not { } active || active.Start != start || active.Due != ctx.Now.Ticks)
            throw new InvalidOperationException("预约与当前活动不相符。");
        var result = Activities.Settle(ctx, actor, active);
        foreach (var signal in result.Signals)
            p = Notice(ctx, actor, p, active.Choice.Provider, signal, result.Cause);

        // 2. 先结算刚刚完成的单元。只有新的、有价值的观察才会让连续任务停下来思考。
        var self = Self(ctx, actor);
        var salience = Attention.Evaluate(self, p.Recent, p.Since, ctx.Now.Ticks);
        if (result.Continue && salience.Wake)
        {
            Reconsider(ctx, actor, p, salience, result.Cause);
            return;
        }
        Choice? repeat = result.Continue ? active.Choice : active.Resume;
        if (repeat is not null && !salience.Wake)
        {
            // 3. 习惯和恢复也要重新取得真实机会。没有水源就不能执行饮水，没有岗位就不能继续工作。
            var habit = self.WaterHabit >= 60 && salience.Causes.Any(n => n.View.Signal.Kind == "dry")
                ? _activities.Available(ctx, actor).FirstOrDefault(o =>
                    o.Offer is { Purpose: "hydrate", Act.Verb: "use", Cents: 0 }) : null;
            if (habit is not null)
            {
                Begin(ctx, actor, p, habit, "habit", salience.Causes.First(n => n.View.Signal.Kind == "dry").Evidence, repeat);
                return;
            }
            var next = Activities.Renew(ctx, actor, repeat);
            if (next is not null)
            {
                Begin(ctx, actor, p, next, "continue", result.Cause);
                return;
            }
        }
        var latest = p.Recent.LastOrDefault(n => n.View.At == ctx.Now.Ticks);
        Wake(ctx, actor, p, latest?.View.Text ?? "这段活动结束了", latest?.Evidence ?? result.Cause);
    }
}
