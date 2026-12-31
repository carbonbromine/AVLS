// ============================================================================
// 模块分层：Test / Mind 框架夹具（IntegrationTests）
// 文件职责：为 F01–F13、K01–K04 建立独立的来源、许可、容量和业务提供方，捕获同根拒绝与真实进度。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind.Framework;
using Avls.Life.Mind.Perception;

namespace IntegrationTests;

// 仅在测试宿主中把可控输入交到固定主体 sensor，不向插件开放原始外部执行。
[Plugin("sensor")]
internal sealed partial class Sensor : IAvlsPlugin
{
    /// <summary>授予测试者固定的投递、回滚和容量竞争入口。</summary>
    /// <param name="builder">绑定于当前感知来源的装配期声明器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireCommand<SenseEnvelope, SenseAck>("lc.mind.sense");
        builder.Grant("push", "tester", Access.Execute);
        builder.Grant("abort", "tester", Access.Execute);
        builder.Grant("hold", "tester", Access.Execute);
    }

    // 用 sensor 的调用帧提交白名单事实，原始外部身份没有 Mind 写权限。
    [Transaction("push", Modes = Access.Execute, Description = "注入一条感知"), Export]
    private SenseAck Push(PluginTransactionContext ctx, [Description("通道")] string channel,
        [Description("变化")] SenseInput input) =>
        ctx.Invoke(new("lc.mind.sense"), new SenseEnvelope(channel, input)).Result.ReadAs<SenseAck>();

    [Transaction("abort", Modes = Access.Execute, Consumable = true, Description = "在接纳后拒绝根事务"), Export]
    private void Abort(PluginTransactionContext ctx, [Description("通道")] string channel,
        [Description("变化")] SenseInput input)
    {
        // 1. 先让内层能力成功，以免把未接纳误当成外层回滚。
        var ack = ctx.Invoke(new("lc.mind.sense"), new SenseEnvelope(channel, input)).Result.ReadAs<SenseAck>();
        if (ack.Status != "Applied") throw new InvalidOperationException("未能接纳回滚夹具");
        // 2. 拒绝同一根，内层投递水位和预约都应恢复。
        ctx.Reject("ROLLBACK", "测试同根撤回");
    }

    [Transaction("hold", Modes = Access.Execute, Description = "占用一个预约位置"), Export]
    private SenseAck Hold(PluginTransactionContext ctx)
    {
        // 1. 已满的队列会拒绝新的外部命令，故在同一已接纳的命令内制造容量竞争。
        ctx.Schedule("release", ctx.Now + TimeSpan.FromMilliseconds(500));
        // 2. 让 Mind 在容量恢复后仅依赖原预约补排，来源不重投。
        return ctx.Invoke(new("lc.mind.sense"),
            new SenseEnvelope("draft", new(1, 1, ctx.Now.Ticks, long.MaxValue, 80))).Result.ReadAs<SenseAck>();
    }

    // 空工作到期即释放测试占用的槽位，不修改感知。
    [Transaction("release", Modes = Access.Schedule)]
    private void Release(PluginTransactionContext ctx) { }
}

[Plugin("decider")]
internal sealed partial class Decider : IAvlsPlugin
{
    // 一次写作许可仅发给 Mind，实际占用由 Activity 在独立交付事务中发起。
    private readonly StateRef<Decision[]> _decisions = StateRef.Define<Decision[]>("decisions",
        [new("license", "lc.mind", [new("write")], TimeSpan.FromHours(2).Ticks, 1)]);
    // 零表示未占用，成功后固定原尝试键，以重放次数核验幂等性。
    private readonly StateRef<long> _claimed = StateRef.Define("claimed", 0L);

    /// <summary>为行为层提供受限读权和占用入口，保留意图审批权限。</summary>
    /// <param name="builder">绑定于当前决定所有者的装配期声明器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.GrantRead(_decisions, "lc.activity");
        builder.Grant("claim", "lc.activity", Access.Invoke);
        builder.Grant("approve", "tester", Access.Execute);
        builder.Grant("inspect", "tester", Access.Query);
        builder.RequireCommand("lc.mind.permit");
        builder.RequireQuery("lc.mind.intent");
    }

    [Transaction("claim", Description = "占用独立许可"), Export]
    private bool Claim(PluginTransactionContext ctx, [Description("许可")] string decisionRef,
        [Description("尝试键")] long operationKey)
    {
        // 1. 原引用和时限优先于幂等判断，不能用旧许可重放已经过期的操作。
        var key = ctx.States.Get(_claimed);
        var entry = ctx.States.Get(_decisions).Single();
        if (entry.Id != decisionRef || ctx.Now.Ticks >= entry.ExpiresAtTicks) return false;
        if (key == operationKey) return true;
        if (key != 0 || entry.Remaining <= 0) return false;
        // 2. 尝试键和剩余额度同根提交，避免出现已占用但尚未绑定的中间状态。
        ctx.States.Set(_claimed, operationKey);
        ctx.States.Set(_decisions, [entry with { Remaining = 0 }]);
        return true;
    }

    // 只传意图和决定引用。具体动作仍由装配期映射决定。
    [Transaction("approve", Modes = Access.Execute, Description = "按给定审批引用核对意图"), Export]
    private Receipt Approve(PluginTransactionContext ctx, [Description("意图")] long turnId,
        [Description("许可")] string decisionRef) =>
        ctx.Invoke(new("lc.mind.permit"), new { turnId, decisionRef }).Result.ReadAs<Receipt>();

    // 决定方只看本次可审的意图，不泄露内部计划。
    [Query("inspect", Description = "核对待授权意图"), Export]
    private IntentView Inspect(PluginQueryContext ctx) =>
        ctx.Query(new("lc.mind.intent")).Result.ReadAs<IntentView>();
}

[Plugin("body")]
internal sealed partial class Body : IAvlsPlugin
{
    // 初始许可允许双手工作，重伤命令可原子改变投入上限。
    private readonly StateRef<Capacity> _capacity = StateRef.Define<Capacity>("capacity",
        new(100, true, true, true, true, true, "desk"));

    /// <summary>登记容量读者、活动重算和感知投递权限。</summary>
    /// <param name="builder">绑定于当前容量所有者的装配期声明器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.GrantRead(_capacity, "lc.activity");
        builder.Grant("injury", "tester", Access.Execute);
        builder.RequireCommand("lc.activity.rebalance");
        builder.RequireCommand<SenseEnvelope, SenseAck>("lc.mind.sense");
    }

    [Transaction("injury", Modes = Access.Execute, Description = "重伤后由容量所有者重算，再通知角色"), Export]
    private SenseAck Injury(PluginTransactionContext ctx)
    {
        // 1. 先在同一事务内改变事实和真实活动投入，保护操作不等待认知结果。
        ctx.States.Set(_capacity, new(0, false, false, true, false, false, "desk"));
        ctx.Invoke(new("lc.activity.rebalance"));
        // 2. 再将当前时刻的强制变化交给 Mind，撤销未交付的旧意图。
        var input = new SenseInput(1, 1, ctx.Now.Ticks, long.MaxValue, 1, "Hard");
        return ctx.Invoke(new("lc.mind.sense"), new SenseEnvelope("health", input)).Result.ReadAs<SenseAck>();
    }
}

// 业务侧只接受动作尝试键，以会话编号确认启动。进度使用累计投入刻度独立核对。
internal sealed record StartRequest(long OperationKey);
internal sealed record Started(string Status, string SessionId);
internal sealed record Production(int Sessions, int Points, long ActiveTicks);

[Plugin("desk")]
internal sealed partial class Desk : IAvlsPlugin
{
    // 额度只从框架的只读投影获得，业务夹具没有回写分配的权限。
    private const string Allocation = "lc.activity.alloc_desk";
    // 已启动的会话按尝试键去重，写入和回执在同一事务中产生。
    private readonly StateRef<Evidence> _ledger = StateRef.Define<Evidence>("evidence", new([], []));
    // 仅累加区间起点有双手和足够投入的时长，不回填失能区间。
    private readonly StateRef<long> _ticks = StateRef.Define("ticks", 0L);
    // 明确最低与期望投入，绑定唯一允许的写作动作以及会话字段位置。
    internal static ActionBinding Action => ActionBinding.For<StartRequest, Started>(
        new("write", "desk.write", [new("typing", 45, 80, Hands.Both, Awake: true)],
            [new("Started", Effect.Running)], IdPath: "sessionId"));

    /// <summary>以投入快照累计有效工作时间，并区分业务写入口与测试只读入口。</summary>
    /// <param name="builder">当前业务方的框架声明器，只在装配阶段使用。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.GrantRead(_ledger, "lc.activity");
        builder.RequireState<GrantView>(Allocation);
        builder.Grant("write", "lc.activity", Access.Invoke);
        builder.Grant("stats", "tester", Access.Query);
        // 进度与区间起点绑定，终点到达的强制变化不能抹掉此前有效的工作。
        builder.EvolveFromBefore(ctx =>
        {
            if (ctx.Before.Get<GrantView>(Allocation).Items.Any(g => g.Points >= 45 && g.Left && g.Right))
                ctx.Set(_ticks, checked(ctx.Before.Get(_ticks) + ctx.Duration.Ticks));
        });
    }

    [Transaction("write", Description = "建立工作会话"), Export]
    private Started Write(PluginTransactionContext ctx, [Description("尝试键")] long operationKey)
    {
        // 1. 先核对原尝试键，重放时不追加会话。
        var old = ctx.States.Get(_ledger);
        if (old.Sessions.FirstOrDefault(s => s.OperationKey == operationKey) is { } found)
            return new("Started", found.Id);
        // 2. 只有新尝试才可返回新的会话标识，提交失败时一并回滚。
        var item = new Session($"work{operationKey}", operationKey, 1, true);
        ctx.States.Set(_ledger, old with { Sessions = [.. old.Sessions, item] });
        return new("Started", item.Id);
    }

    // 监督方可以同时观测会话数、当前投入和累计进度，防止混用这三个量。
    [Query("stats", Description = "工作投入和进度"), Export]
    private Production Stats(PluginQueryContext ctx) =>
        new(ctx.States.Get(_ledger).Sessions.Length, ctx.States.Get<GrantView>(Allocation).Items.Sum(g => g.Points),
            ctx.States.Get(_ticks));
}
