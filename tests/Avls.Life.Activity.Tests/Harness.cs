// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：使用真实受限客户端和手动时钟驱动 T01–T19，所有测试权限只存在于测试程序集。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.Life.Activity.Tests;

/// <summary>DM 自行声明同构请求类型，不接收指定主体或任意命令名。</summary>
internal sealed record LocalSubmit(long RequestNo, long? ActivityId, long ExpectedRevision, Change Change,
    string DecisionRef, StepSpec[] Steps, StopSpec Stop);

/// <summary>外层字段由生成器产生，装配依赖也须保留同一层。</summary>
internal sealed record Envelope(LocalSubmit Request);
internal sealed record SinceEnvelope(LocalSubmit Request, long MinimumVersion);
internal sealed record ActivityKey(long ActivityId);

/// <summary>唯一测试编排者。外部输入和业务调用分属不同的真实执行帧。</summary>
[Plugin("dm")]
internal sealed partial class Dm(string version = "1.0", bool hasTrip = false) : IAvlsPlugin
{
    /// <summary>把测试主体限定在本地命令，活动授权另由提供方发放。</summary>
    /// <param name="builder">编排者自己的声明表。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireCommand<Envelope, Receipt>("lc.activity.submit", version: version);
        builder.RequireCommand<SinceEnvelope, Receipt>("lc.activity.submit_since");
        builder.RequireQuery<ActivityKey, HandoffView>("lc.activity.handoff");
        builder.Grant("since", "tester", Access.Execute);
        builder.Grant("handoff", "tester", Access.Query);
        builder.Grant("submit", "tester", Access.Execute);
        builder.Grant("control", "tester", Access.Execute);
        builder.Grant("try_control", "tester", Access.Execute);
        builder.Grant("status", "tester", Access.Query);
        builder.Grant("schema", "tester", Access.Execute);
        builder.Grant("filled", "tester", Access.Execute);
        if (hasTrip)
        {
            builder.RequireState<ShownFare>("trip.shown");
            builder.Grant("question", "tester", Access.Execute);
            builder.Grant("answer", "tester", Access.Execute);
        }
    }

    [Transaction("submit", Modes = Access.Execute, Description = "提交测试安排"), Export]
    private Receipt Submit(PluginTransactionContext ctx, [Description("本地同形段")] LocalSubmit request)
    {
        var call = ctx.Invoke(new("lc.activity.submit", version), new { request });
        Assert.True(call.HasResult);
        return call.Result.ReadAs<Receipt>();
    }

    [Transaction("filled", Modes = Access.Execute, Description = "填满唯一排期位置后尝试提交"), Export]
    private Receipt Filled(PluginTransactionContext ctx, [Description("待接纳安排")] SubmitRequest request)
    {
        ctx.Schedule("hold", ctx.Now + TimeSpan.FromSeconds(2));
        return ctx.SubmitActivity(request);
    }

    [Transaction("hold", Modes = Access.Schedule)]
    private void Hold(PluginTransactionContext ctx) { }

    [Transaction("since", Modes = Access.Execute, Description = "指定等待的最低版本"), Export]
    private Receipt Since(PluginTransactionContext ctx, [Description("待接纳安排")] SubmitRequest request,
        [Description("最低版本")] long minimumVersion) => ctx.SubmitActivitySince(request, minimumVersion);

    [Query("handoff", Description = "分开查询当前尝试和最近判定"), Export]
    private HandoffView Handoff(PluginQueryContext ctx, [Description("活动编号")] long activityId) =>
        ctx.ActivityHandoff(activityId);

    [Transaction("control", Modes = Access.Execute, Description = "提交测试控制"), Export]
    private Receipt Change(PluginTransactionContext ctx, [Description("版本控制")] ControlRequest request) =>
        ctx.ControlActivity(request);

    [Query("status", Description = "查看本控制者进展"), Export]
    private Progress Status(PluginQueryContext ctx, [Description("活动编号")] long activityId) =>
        ctx.ActivityStatus(activityId);

    [Transaction("schema", Modes = Access.Execute, Description = "验证生成契约"), Export]
    private bool Schema(PluginTransactionContext ctx)
    {
        var item = ctx.Discover(Access.Invoke).Single(x => x.Name == "lc.activity.submit");
        var request = System.Text.Json.Nodes.JsonNode.Parse(item.InputSchema)!["properties"]!["request"]!["properties"]!;
        return request["steps"]!["items"]!["properties"]!["argsJson"]!["type"]!.ToString() == "string" &&
            request["stop"]!["properties"]!["kind"]!["enum"]!.AsArray().Count == 4 &&
            item.OutputSchema.Contains("requestNo", StringComparison.Ordinal);
    }
}

/// <summary>独立决定所有者。次数和幂等占用记录均写入同一根，业务拒绝时一并丢弃。</summary>
[Plugin("auth")]
internal sealed partial class Decisions(Decision[] initial, bool hasTrip = false) : IAvlsPlugin
{
    private readonly StateRef<Decision[]> _decisions = StateRef.Define("decisions", initial);
    private readonly StateRef<long[]> _claimed = StateRef.Define<long[]>("claimed", []);

    /// <summary>只向 Activity 授予只读权和占用权，撤销限测试主体。</summary>
    /// <param name="builder">决定所有者声明。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.GrantRead(_decisions, "lc.activity");
        builder.Grant("claim", "lc.activity", Access.Invoke);
        builder.Grant("revoke", "tester", Access.Execute);
        builder.Grant("count", "tester", Access.Query);
        if (hasTrip)
        {
            builder.Grant("sign", "dm", Access.Invoke);
            builder.Grant("issued", "tester", Access.Query);
        }
    }

    [Transaction("claim", Description = "按尝试键占用一次授权"), Export]
    private bool Claim(PluginTransactionContext ctx, [Description("决定编号")] string decisionRef,
        [Description("业务尝试")] long operationKey)
    {
        var claimed = ctx.States.Get(_claimed);
        if (claimed.Contains(operationKey)) return true;
        var decisions = ctx.States.Get(_decisions);
        int i = Array.FindIndex(decisions, d => d.Id == decisionRef);
        if (i < 0 || decisions[i].Revoked || decisions[i].Remaining <= 0 || decisions[i].ExpiresAtTicks <= ctx.Now.Ticks)
            return false;
        decisions[i] = decisions[i] with { Remaining = decisions[i].Remaining - 1 };
        ctx.States.Set(_decisions, decisions);
        ctx.States.Set(_claimed, [.. claimed, operationKey]);
        return true;
    }

    [Transaction("revoke", Modes = Access.Execute, Description = "撤销决定并同根重算"), Export]
    private void Revoke(PluginTransactionContext ctx, [Description("决定编号")] string id)
    {
        ctx.States.Set(_decisions, ctx.States.Get(_decisions).Select(d => d.Id == id ? d with { Revoked = true } : d).ToArray());
        ctx.Invoke(new("lc.activity.rebalance"));
    }

    [Query("count", Description = "测试已消费次数"), Export]
    private int Count(PluginQueryContext ctx) => ctx.States.Get(_claimed).Length;
}

/// <summary>容量和病程唯一所有者，在预测阶段切分失能时刻，普通写入同根通知重算。</summary>
[Plugin("health")]
internal sealed partial class Health(TimeSpan? collapseAt, bool hasDrink, bool hasTravel,
    Capacity? onDisable = null, bool hasPhone = false, bool hasTrip = false) : IAvlsPlugin
{
    private readonly StateRef<Capacity> _capacity = StateRef.Define("capacity", World.Full);
    private readonly StateRef<long> _illness = StateRef.Define("illness", 0L);

    /// <summary>预测只选未来首次失能，积分使用区间起点。</summary>
    /// <param name="builder">容量插件的配置表。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.GrantRead(_capacity, "lc.activity");
        builder.Grant("set", "tester", Access.Execute);
        builder.Grant("illness", "tester", Access.Query);
        if (hasPhone) builder.GrantRead(_capacity, "phone");
        if (hasTrip)
        {
            builder.GrantRead(_capacity, "trip");
            builder.Grant("arrive", "trip", Access.Invoke);
            builder.Grant("location", "tester", Access.Query);
        }
        if (hasDrink) builder.Grant("disable", "drink", Access.Invoke);
        if (hasTravel)
        {
            builder.GrantRead(_capacity, "travel");
            builder.Grant("arrive", "travel", Access.Invoke);
        }
        builder.Predict((ctx, horizon) => collapseAt is { } at && ctx.Now < at && at <= horizon ?
            [new Prediction(at, "collapse")] : []);
        builder.EvolveFromBefore(ctx => ctx.Set(_illness, checked(ctx.Before.Get(_illness) + ctx.Duration.Ticks)));
    }

    [Transaction("set", Modes = Access.Execute, Description = "修改真实容量"), Export]
    private void Set(PluginTransactionContext ctx, [Description("新容量")] Capacity value)
    {
        ctx.States.Set(_capacity, value);
        ctx.Invoke(new("lc.activity.rebalance"));
    }

    [Transaction("collapse", Modes = Access.Predict)]
    private void Collapse(PluginTransactionContext ctx) => ctx.States.Set(_capacity, World.Disabled);

    [Transaction("arrive", Description = "按行程变更位置"), Export]
    private void Arrive(PluginTransactionContext ctx, [Description("到达位置")] string location)
    {
        ctx.States.Set(_capacity, ctx.States.Get(_capacity) with { Location = location });
        ctx.Invoke(new("lc.activity.rebalance"));
    }

    [Transaction("disable", Description = "业务中发生失能"), Export]
    private void Disable(PluginTransactionContext ctx)
    {
        ctx.States.Set(_capacity, onDisable ?? World.Disabled);
        ctx.Invoke(new("lc.activity.rebalance"));
    }

    [Query("illness", Description = "读取客观病程时间"), Export]
    private long Illness(PluginQueryContext ctx) => ctx.States.Get(_illness);

    [Query("location", Description = "测试角色真实位置"), Export]
    private string Location(PluginQueryContext ctx) => ctx.States.Get(_capacity).Location;
}

/// <summary>测试宿主固定从九点开始，所有断言都在真实根结算后读取。</summary>
internal sealed class World : IAsyncDisposable
{
    internal static TimeSpan Nine => TimeSpan.FromHours(9);
    internal static Capacity Full => new(100, true, true, true, true, true, "home");
    internal static Capacity Disabled => new(0, false, false, false, false, false, "home");
    internal AvlsApplication App { get; }
    internal CapabilityClient Client { get; }

    private World(AvlsApplication app)
    {
        App = app;
        Client = app.Client("tester");
    }

    internal static Decision Allow(string id, params Choice[] choices) =>
        new(id, "dm", choices, long.MaxValue, 32);

    internal static StepSpec Step(string key, string args = "{}", string id = "s1", params Binding[] bindings) =>
        new(id, key, "1.0", args, bindings);

    internal static SubmitRequest Create(long no, string decision, params StepSpec[] steps) =>
        new(no, null, 0, Change.Create, decision, steps, new(StopKind.Complete));

    /// <summary>构造同一角色的插件集合，不装载样例中的第二个分配者。</summary>
    internal static AvlsApplicationBuilder Builder(Decision[] decisions, ActionBinding[] actions, IAvlsPlugin[] providers,
        FactSource[]? sources = null, TimeSpan? collapse = null, string dmVersion = "1.0", int pending = 4096,
        Capacity? onDisable = null, FeedbackAccess? feedback = null)
    {
        string[] controllers = providers.Any(x => x is Peer) ? ["dm", "peer"] : ["dm"];
        bool hasTrip = providers.Any(x => x is Trip);
        var builder = AvlsApplication.CreateBuilder().UseManualClock().StartAt(Nine)
            .WithRuntimeLimits(maxPendingWork: pending).AddPrincipal("tester")
            .AddPlugin(new Dm(dmVersion, hasTrip)).AddPlugin(new Decisions(decisions, hasTrip))
            .AddPlugin(new Health(collapse, providers.Any(x => x is Drink), providers.Any(x => x is Travel), onDisable,
                providers.Any(x => x is Phone), hasTrip))
            .AddPlugin(feedback is null ? new ActivityPlugin(controllers, "auth", "health", actions, sources)
                : new ActivityPlugin(controllers, "auth", "health", actions, sources, feedback));
        foreach (var plugin in providers) builder.AddPlugin(plugin);
        return builder;
    }

    internal static async Task<World> Start(Decision[] decisions, ActionBinding[] actions, IAvlsPlugin[] providers,
        FactSource[]? sources = null, TimeSpan? collapse = null, int pending = 4096, Capacity? onDisable = null,
        FeedbackAccess? feedback = null)
    {
        var app = Builder(decisions, actions, providers, sources, collapse, pending: pending,
            onDisable: onDisable, feedback: feedback).Build();
        await app.StartAsync();
        return new(app);
    }

    internal async Task<T> Execute<T>(string name, object? args = null)
    {
        var result = await Client.ExecuteAsync(new(name), args);
        Assert.Equal(CallStatus.Committed, result.Status);
        Assert.True(result.HasResult);
        return result.Result.ReadAs<T>();
    }

    internal async Task Run(string name, object? args = null) => await Execute<VoidResult>(name, args);
    internal Task<Receipt> Submit(SubmitRequest request) => Execute<Receipt>("dm.submit", new { request });
    internal Task<Receipt> Command(long no, long id, Control operation) => Execute<Receipt>("dm.control",
        new { request = new ControlRequest(no, id, Status(id).Revision, operation) });

    internal T Read<T>(string name, object? args = null)
    {
        var result = Client.Query(new(name), args);
        Assert.True(result.HasResult);
        return result.Result.ReadAs<T>();
    }

    internal Progress Status(long activityId) => Read<Progress>("dm.status", new { activityId });
    internal HandoffView Handoff(long activityId) => Read<HandoffView>("dm.handoff", new { activityId });
    internal Task<Receipt> Since(SubmitRequest request, long minimumVersion) =>
        Execute<Receipt>("dm.since", new { request, minimumVersion });

    internal async Task At(int minutes = 0, int seconds = 0)
    {
        var result = await App.AdvanceToAsync(Nine + TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds));
        Assert.Equal(CallStatus.Succeeded, result.Status);
    }

    /// <summary>释放测试实例，防止未结束的会话影响其他用例。</summary>
    /// <returns>等待受限应用关闭的任务。</returns>
    public ValueTask DisposeAsync() => App.DisposeAsync();
}
