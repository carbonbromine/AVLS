// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：为 T02、T06–T10 和 R02–R03 提供工作及饮水会话，业务方只积分起点已经获得的投入。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.Life.Activity.Tests;

/// <summary>两个提供方碰巧使用相同输入，但会话与分配槽互相隔离。</summary>
internal sealed record StartInput(long OperationKey);
internal sealed record Started(string Status, string? SessionId);
internal sealed record WorkStats(int Starts, long WeightedTicks, Grant[] Grants);

/// <summary>工作产出只由本插件累计，阅读模式不增加编码量。</summary>
/// <param name="exclusive">是否在首份会话建立后关闭重复启动入口。</param>
[Plugin("work")]
internal sealed partial class Work(bool exclusive = false) : IAvlsPlugin
{
    private readonly StateRef<Evidence> _sessions = StateRef.Define<Evidence>("evidence", new([], []));
    private readonly StateRef<long> _ticks = StateRef.Define("ticks", 0L);
    private const string View = "lc.activity.alloc_work";

    internal static ActionBinding Action(bool resume = true) => ActionBinding.For<StartInput, Started>(
        new("code", "work.start", [new("code", 50, 80, Hands.Both, Awake: true, AutoResume: resume),
            new("read", 30, 40, Awake: true, Screen: true)],
            [new("Started", Effect.Running)], Priority: 10, IdPath: "sessionId"));

    /// <summary>固定最低与理想点数，隔离手部竞争和中断恢复对分配的影响。</summary>
    internal static ActionBinding HandAction(string name, Hands hands, int priority, bool resume = true) =>
        ActionBinding.For<StartInput, Started>(new(name, "work.start", [new(name, 10, 10, hands, AutoResume: resume)],
            [new("Started", Effect.Running)], priority, IdPath: "sessionId"));

    /// <summary>声明专属槽读依赖，积分阶段只读区间起点和本方进度。</summary>
    /// <param name="builder">工作提供方的有限声明作用域。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireState<GrantView>(View);
        builder.GrantRead(_sessions, "lc.activity");
        builder.Grant("start", "lc.activity", Access.Invoke);
        builder.Grant("stats", "tester", Access.Query);
        if (exclusive) builder.Grant("invalidate", "tester", Access.Execute);
        builder.EvolveFromBefore(ctx =>
        {
            var sessions = ctx.Before.Get(_sessions).Sessions;
            long points = ctx.Before.Get<GrantView>(View).Items
                .Where(g => g.Mode == "code" && sessions.Any(s => s.Id == g.SessionId)).Sum(g => g.Points);
            ctx.Set(_ticks, checked(ctx.Before.Get(_ticks) + points * ctx.Duration.Ticks));
        });
    }

    /// <summary>独占工作在开工后拒绝再次启动，持续参与资格另由会话证据给出。</summary>
    private bool CanStart(PluginReadContext ctx) =>
        !exclusive || ctx.States.Get(_sessions).Sessions.All(s => s.Completed is not null);

    [AvailableWhen(nameof(CanStart))]
    [Transaction("start", Description = "创建一份编码会话"), Export]
    private Started Start(PluginTransactionContext ctx, [Description("防重编号")] long operationKey)
    {
        var old = ctx.States.Get(_sessions);
        if (old.Sessions.FirstOrDefault(s => s.OperationKey == operationKey) is { } existing)
            return new("Started", existing.Id);
        var session = new Session($"W{old.Sessions.Length + 3}", operationKey, 1, true);
        ctx.States.Set(_sessions, old with { Sessions = [.. old.Sessions, session] });
        return new("Started", session.Id);
    }

    [Transaction("invalidate", Modes = Access.Execute, Description = "撤销独占会话的参与资格"), Export]
    private void Invalidate(PluginTransactionContext ctx)
    {
        var old = ctx.States.Get(_sessions);
        var session = old.Sessions.Single();
        var next = session with { Eligible = false, Version = checked(session.Version + 1) };
        ctx.States.Set(_sessions, old with { Sessions = [next] });
        ctx.Invoke(new("lc.activity.signal"), new { fact = "session", subject = next.Id, version = next.Version });
    }

    [Query("stats", Description = "测试编码积分和当前资源"), Export]
    private WorkStats Stats(PluginQueryContext ctx) => new(ctx.States.Get(_sessions).Sessions.Length,
        ctx.States.Get(_ticks), ctx.States.Get<GrantView>(View).Items);
}

/// <summary>测试饮水账只按实际参与满五秒的会话记一次成功。</summary>
internal sealed record Water(int Cups, long Ticks, int Starts, bool OtherViewHidden);

/// <summary>饮水在启动根先预订收尾，五秒后核对实际参与量再发布成功或中止。</summary>
/// <param name="disable">是否在会话建立后同根失能。</param>
/// <param name="collapseBeforeStart">是否在会话建立前同根失能并返回业务失败。</param>
[Plugin("drink")]
internal sealed partial class Drink(bool disable = false, bool collapseBeforeStart = false) : IAvlsPlugin
{
    private readonly StateRef<Evidence> _sessions = StateRef.Define<Evidence>("evidence", new([], []));
    private readonly StateRef<Water> _water = StateRef.Define<Water>("water", new(2, 0, 0, false));
    private const string View = "lc.activity.alloc_drink";

    internal static ActionBinding Action => ActionBinding.For<StartInput, Started>(new("sip", "drink.start",
        [new("sip", 5, 5, Hands.Either, Swallow: true)], [new("Started", Effect.Running),
            new("Busy", Effect.Choose)], Priority: 20, IdPath: "sessionId"));

    /// <summary>只读取饮水槽。区间缺少对应的投入时不累计饮用时间。</summary>
    /// <param name="builder">饮水提供方的装配入口。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireState<GrantView>(View);
        builder.GrantRead(_sessions, "lc.activity");
        builder.Grant("start", "lc.activity", Access.Invoke);
        builder.Grant("stats", "tester", Access.Query);
        builder.Grant("grants", "tester", Access.Query);
        builder.EvolveFromBefore(ctx =>
        {
            var water = ctx.Before.Get(_water);
            var current = ctx.Before.Get(_sessions).Sessions.LastOrDefault();
            if (ctx.Before.Get<GrantView>(View).Items.Any(x => x.SessionId == current?.Id))
                ctx.Set(_water, water with { Ticks = checked(water.Ticks + ctx.Duration.Ticks) });
        });
    }

    [Transaction("start", Description = "先保证收尾排期再启动饮水"), Export]
    private Started Start(PluginTransactionContext ctx, [Description("尝试编号")] long operationKey)
    {
        var current = ctx.States.Get(_sessions);
        if (current.Sessions.FirstOrDefault(s => s.OperationKey == operationKey) is { } existing)
            return new("Started", existing.Id);
        if (collapseBeforeStart)
        {
            // 业务正常返回失败，健康方同根提交的失能仍然有效。
            ctx.Invoke(new("health.disable"));
            return new("Busy", null);
        }
        if (current.Sessions.Any(s => s.Completed is null) ||
            ctx.TryScheduleBatch(new ScheduleItem("finish", ctx.Now + TimeSpan.FromSeconds(5),
                new { operationKey })).Status != BatchStatus.Accepted) return new("Busy", null);
        var session = new Session($"D{operationKey}", operationKey, 1, true);
        ctx.States.Set(_sessions, current with { Sessions = [.. current.Sessions, session] });
        var water = ctx.States.Get(_water);
        ctx.States.Set(_water, water with { Starts = water.Starts + 1, Ticks = 0,
            OtherViewHidden = ctx.States.Discover().All(s => s.Name != "lc.activity.alloc_work") });
        if (disable) ctx.Invoke(new("health.disable"));
        return new("Started", session.Id);
    }

    [Transaction("finish", Modes = Access.Schedule)]
    private void Finish(PluginTransactionContext ctx, long operationKey)
    {
        // 1. 到点本身不算成功，须有未结算的原会话和完整的投入时长。
        var current = ctx.States.Get(_sessions);
        var session = current.Sessions.Single(s => s.OperationKey == operationKey);
        if (session.Completed is not null) return;
        var water = ctx.States.Get(_water);
        bool ok = water.Ticks == 5 * TimeSpan.TicksPerSecond;
        if (ok) ctx.States.Set(_water, water with { Cups = water.Cups - 1 });
        // 2. 先保存权威证据，再提示 Activity 同根核对，失败也释放条件。
        ctx.States.Set(_sessions, current with { Sessions = current.Sessions.Select(s => s == session ?
            s with { Version = 2, Completed = ok, Eligible = false } : s).ToArray() });
        ctx.Invoke(new("lc.activity.signal"), new { fact = "session", subject = session.Id, version = 2L });
    }

    [Query("stats", Description = "测试剩余水量和实际参与"), Export]
    private Water Stats(PluginQueryContext ctx) => ctx.States.Get(_water);

    [Query("grants", Description = "测试当前饮水分配"), Export]
    private Grant[] Grants(PluginQueryContext ctx) => ctx.States.Get<GrantView>(View).Items;
}
