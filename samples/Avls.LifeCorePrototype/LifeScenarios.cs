// ============================================================================
// 模块分层：Sample - 参考应用装配（Avls.LifeCorePrototype）
// 文件职责：演示按需安装互相引用的插件与不同的外部主体，提供无额外依赖的钓鱼扩展。
// ============================================================================

using Avls.Life.Attention;
using Avls.Life.Health;
using Avls.Life.Work;
using Avls.Life.Perception;
using Avls.Framework;

namespace Avls.LifeCorePrototype;

/// <summary>参考应用装配入口，显式声明插件与受限外部主体。</summary>
/// <remarks>各场景拥有独立的时间和绑定表。应用层不掌握私有槽或事务标识。</remarks>
public static class LifeScenarios
{
    /// <summary>各案例的共同起点。</summary>
    public static TimeSpan Start => TimeSpan.FromHours(9);

    /// <summary>创建活动、双重容量和异步建议演示。</summary>
    /// <param name="initialHealth">初值必须在严重线以上。</param>
    /// <param name="capacity">基础执行容量。</param>
    /// <param name="cognitive">基础认知容量。</param>
    /// <param name="activities">初始活动定义，不提供时仅含工作。</param>
    /// <param name="sports">是否安装并授权独立运动扩展。</param>
    /// <returns>已经启动的手动推进应用，调用方需异步释放。</returns>
    public static async Task<AvlsApplication> ActivitiesAsync(double initialHealth = 80, double capacity = 100,
        double cognitive = 100, IEnumerable<ActivityDefinition>? activities = null, bool sports = false)
    {
        var entries = AllocationRules.Allocate((activities ?? [new("work", 1, 80, 50)])
            .Select(d => new ActivityEntry(d, 0, 0, ActivityMode.Paused, false)), capacity);
        var builder = AvlsApplication.CreateBuilder().StartAt(Start).UseManualClock()
            .AddPrincipal("audit").AddPrincipal("events").AddPrincipal("llm")
            .AddPlugin(new InjuryPlugin(initialHealth)).AddPlugin(new BehaviorPlugin(entries, sports))
            .AddPlugin(new PlannerPlugin(entries, capacity, cognitive, sports)).AddPlugin<MindPlugin>();
        if (sports) builder.AddPlugin<SportsPlugin>();
        return await StartAsync(builder.Build());
    }

    /// <summary>创建四个程序集组成的健康、注意力、工作和感知场景。</summary>
    /// <param name="fast">启用九十秒到达严重线的短时场景。</param>
    /// <param name="roguePrediction">启用越权预测反例。</param>
    /// <returns>手动推进应用。</returns>
    public static Task<AvlsApplication> HealthAsync(bool fast = false, bool roguePrediction = false) =>
        StartAsync(AvlsApplication.CreateBuilder().StartAt(Start).UseManualClock()
            .AddPrincipal("audit").AddPrincipal("events").AddPrincipal("llm").AddPrincipal("probe").AddPrincipal("emergency")
            .AddPlugin(new WorkPlugin(roguePrediction)).AddPlugin(new PerceptionPlugin())
            .AddPlugin<AttentionPlugin>().AddPlugin(new HealthPlugin(fast)).Build());

    /// <summary>创建职业切换、排期和只读观察演示。</summary>
    /// <returns>手动推进应用。</returns>
    public static Task<AvlsApplication> CareerAsync() =>
        StartAsync(AvlsApplication.CreateBuilder().StartAt(Start).UseManualClock()
            .AddPrincipal("llm").AddPrincipal("events").AddPrincipal("planner").AddPrincipal("observer")
            .AddPlugin<CareerPlugin>().Build());

    /// <summary>创建通勤多领域场景，可独立扩展工具集。</summary>
    /// <param name="extra">额外显式安装的插件，空表示基础场景。</param>
    /// <returns>手动推进应用，尚未提交演示脚本的客观事件。</returns>
    public static Task<AvlsApplication> JourneyAsync(IAvlsPlugin? extra = null)
    {
        var builder = AvlsApplication.CreateBuilder().StartAt(Start).UseManualClock()
            .AddPrincipal("audit").AddPrincipal("events").AddPrincipal("llm").AddPrincipal("emergency").AddPrincipal("probe")
            .AddPlugin<WorldPlugin>().AddPlugin<TravelPlugin>().AddPlugin(new HealthPlugin(journey: true))
            .AddPlugin(new WorkPlugin()).AddPlugin<VectorAttentionPlugin>()
            .AddPlugin(new PerceptionPlugin(journey: true)).AddPlugin<AdvicePlugin>();
        if (extra is not null) builder.AddPlugin(extra);
        return StartAsync(builder.Build());
    }

    private static async Task<AvlsApplication> StartAsync(AvlsApplication app)
    {
        try
        {
            await app.StartAsync();
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }
}

/// <summary>外接钓鱼插件的公开投影。</summary>
/// <param name="HasRod">是否持竿。</param>
/// <param name="IsAtRiver">是否到河边。</param>
/// <param name="FishCaught">累计收获。</param>
public sealed record FishingStatus(bool HasRod, bool IsAtRiver, int FishCaught);

/// <summary>与基础世界无业务依赖的扩展示例，安装后自动参加工具发现。</summary>
[Plugin("fishing")]
public sealed partial class FishingPlugin : IAvlsPlugin
{
    private static readonly StateRef<FishingStatus> State = StateRef.Define("state", new FishingStatus(true, false, 0));

    /// <summary>仅给模型提供必要动作和状态摘要。</summary>
    /// <param name="builder">装配期的插件声明。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("arrive_at_river", "llm", Access.Execute);
        builder.Grant("cast_line", "llm", Access.Execute);
        builder.Grant("get_status", "llm", Access.Query);
    }

    [Transaction("arrive_at_river", Modes = Access.Execute, Description = "到达河边。")]
    [Export]
    private void Arrive(PluginTransactionContext ctx) =>
        ctx.States.Set(State, ctx.States.Get(State) with { IsAtRiver = true });

    private bool Ready(PluginReadContext ctx) => ctx.States.Get(State) is { IsAtRiver: true, HasRod: true };

    [Transaction("cast_line", Modes = Access.Execute, Description = "到河边持竿抛线。", Consumable = true)]
    [Export, AvailableWhen(nameof(Ready))]
    private FishingStatus Cast(PluginTransactionContext ctx)
    {
        if (!Ready(ctx)) ctx.Reject("FISHING_UNAVAILABLE", "未持竿或不在河边。");
        var state = ctx.States.Get(State);
        var next = state with { FishCaught = checked(state.FishCaught + 1) };
        ctx.States.Set(State, next);
        return next;
    }

    [Query("get_status", Description = "只读查询当前钓鱼状态。")]
    [Export]
    private FishingStatus Status(PluginQueryContext ctx) => ctx.States.Get(State);
}
