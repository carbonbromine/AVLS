// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：用无业务含义的感知源和计数能力检查真实调用帧、尝试键、结果交接与授权隔离。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Dm;
using Avls.Life.Memory;
using Avls.Life.Mind;
using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

internal sealed record Attempt(long OperationKey, string Target);
internal sealed record Outcome(string Status);

/// <summary>离线模型的单调服务计时，与角色逻辑时刻互不影响。</summary>
internal sealed class ServiceClock : TimeProvider
{
    internal TimeSpan Elapsed { get; set; }

    /// <summary>每秒的计时单位数。</summary>
    /// <value>和 TimeSpan 相同，便于核对边界前一刻。</value>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>读取离线服务已经过的时间。</summary>
    /// <returns>本次独立测试启动后的服务刻度。</returns>
    public override long GetTimestamp() => Elapsed.Ticks;
}

/// <summary>只有投影、容量、计数和可控结果，独立于具体世界和脚本。</summary>
[Plugin("probe")]
internal sealed partial class Probe(string result) : IAvlsPlugin
{
    private readonly StateRef<int> _count = StateRef.Define("count", 0);
    private readonly StateRef<long> _lastKey = StateRef.Define("last_key", 0L);
    private readonly StateRef<Capacity> _capacity = StateRef.Define<Capacity>("capacity",
        new(100, true, true, true, true, true, "origin"));

    internal static ActionBinding Action => ActionBinding.For<Attempt, Outcome>(new("touch", "probe.apply",
        [new("normal", 1, 2, Awake: true)], [new("OK", Effect.Done), new("No", Effect.Choose)], TargetField: "target"));

    /// <summary>测试输入限独立驱动者；真实业务只允许 Activity 调用。</summary>
    /// <param name="builder">探针装配器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireMind();
        builder.GrantRead(_capacity, "lc.activity");
        builder.Grant("inject", "director", Access.Execute | Access.Schedule);
        builder.Grant("span", "director", Access.Execute | Access.Schedule);
        builder.Grant("points", "director", Access.Execute);
        builder.Grant("use_count", "director", Access.Query);
        builder.Grant("operation", "director", Access.Query);
        builder.Grant("apply", "lc.activity", Access.Invoke);
    }

    [Transaction("inject", Modes = Access.Execute | Access.Schedule, Consumable = true, Description = "投递测试证据"), Export]
    private bool Inject(PluginTransactionContext ctx, [Description("一条证据")] Impression item,
        [Description("故意使外层提交失败")] bool abort)
    {
        bool ok = ctx.Invoke(new("lc.mind.notice"), new Delivery(item)).Result.GetBoolean();
        if (abort) ctx.Reject("Abort", "测试回滚。");
        return ok;
    }

    [Transaction("span", Modes = Access.Execute | Access.Schedule, Description = "改变注意宽度"), Export]
    private void Span(PluginTransactionContext ctx, [Description("注意宽度")] int width) =>
        ctx.Invoke(new("lc.mind.attention_span"), new { width });

    [Transaction("points", Modes = Access.Execute, Description = "模拟业务获得和失去容量"), Export]
    private void Points(PluginTransactionContext ctx, [Description("可分配点数")] int amount)
    {
        ctx.States.Set(_capacity, ctx.States.Get(_capacity) with { Points = amount });
        ctx.Invoke(new("lc.activity.rebalance"));
    }

    [Transaction("apply", Description = "标记一次真实尝试"), Export]
    private Outcome Apply(PluginTransactionContext ctx, [Description("原键")] long operationKey,
        [Description("指定目标")] string target)
    {
        Assert.True(operationKey > 0);
        Assert.Equal("lc.activity", ctx.Caller);
        Assert.Equal("origin", target);
        int at = ctx.States.Get(_count);
        ctx.States.Set(_count, at + 1);
        ctx.States.Set(_lastKey, operationKey);
        string[] outcomes = result.Split('|');
        return new(outcomes[Math.Min(at, outcomes.Length - 1)]);
    }

    [Query("use_count", Description = "读取实际次数"), Export]
    private int UseCount(PluginQueryContext ctx) => ctx.States.Get(_count);

    [Query("operation", Description = "受信测试读取最近真正执行的尝试键"), Export]
    private long Operation(PluginQueryContext ctx) => ctx.States.Get(_lastKey);
}

internal sealed class Rig(AvlsApplication app, string prefix = "") : IAsyncDisposable
{
    internal AvlsApplication App { get; } = app;
    internal CapabilityClient Actor => App.Client(prefix + "actor");
    internal CapabilityClient Driver => App.Client(prefix + "director");
    internal int Count => Driver.Query(new("probe.use_count")).Result.GetInt32();
    internal long Operation => Driver.Query(new("probe.operation")).Result.GetInt64();
    internal ValueMoment Valuation => Driver.Query(new("lc.mind.valuation")).Result.ReadAs<ValueMoment>();
    internal Observation Seen => Actor.Query(new("lc.mind.observe")).Result.ReadAs<Observation>();
    internal MindDynamics Dynamics => Driver.Query(new("lc.mind.dynamics")).Result.ReadAs<MindDynamics>();
    internal MindMoment LastFocus => Assert.IsType<MindMoment>(Dynamics.Last);
    internal MindPurpose Purpose => Driver.Query(new("lc.mind.purpose")).Result.ReadAs<MindPurpose>();
    internal PurposeMoment Agenda => Assert.IsType<PurposeMoment>(Purpose.Last);
    internal MindDesk Desk => Driver.Query(new("lc.mind.desk")).Result.ReadAs<MindDesk>();
    internal Review Review => Driver.Query(new("lc.dm.inspect")).Result.ReadAs<Review>();
    internal MeaningRequest Request => Driver.Query(new("lc.dm.meaning_request")).Result.ReadAs<MeaningRequest>();

    // 反向登记同一组真实插件，确保装配顺序不改变观察。
    internal static async Task<Rig> Start(string result = "OK", bool reverse = false, int budget = 256, int history = 256,
        bool semantic = false, MindPrompts? prompts = null, MindRhythm? rhythm = null, bool automatic = false,
        MindProfile? profile = null, string[]? keys = null, string? metric = null, string? secondMetric = null,
        bool personal = false)
    {
        string[] topics = ["a", "b", "c", "d", "e", "f"];
        IAvlsPlugin[] plugins = [
            Avls.MindLab.LifeAssembly.CreateMind(topics.Select(x => new SensePort("probe", x, x == "b" ? 60 : 100, keys ?? ["use"],
                AllowsTone: x != "f", Metric: x == "a" ? metric : x == "b" ? secondMetric : null)
                { Personal = personal && x == "a" }).ToArray(),
                "probe", "我习惯一次做好一件事。", prompts, rhythm, profile),
            new MemoryPlugin(), new DmPlugin(topics.SelectMany(x => (keys ?? ["use"]).Select(key =>
                new Route("probe", x, key, "touch", key == "use" ? ["触碰"] : []))).ToArray(), semantic),
            new ActivityPlugin(["lc.dm"], "lc.dm", "probe", [Probe.Action]), new Probe(result)
        ];
        var builder = AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("director")
            .WithRuntimeLimits(maxSameInstantWork: budget, historyCapacity: history)
            .AddModelPrincipal("actor", "lc.mind.observe", "lc.dm.intend");
        if (automatic) builder.UseRealTimeClock(TimeSpan.FromHours(1));
        foreach (var plugin in reverse ? plugins.Reverse() : plugins) builder.AddPlugin(plugin);
        var app = builder.Build();
        await app.StartAsync();
        return new(app);
    }

    internal static Impression Signal(string text = "我看到一件东西。", string topic = "a", long version = 1,
        int score = 50, bool actionable = true, long life = TimeSpan.TicksPerHour) =>
        new(topic, version, text, score, life, actionable ? [new("use", "origin", "碰一下")] : []);

    internal async Task<bool> Send(Impression item)
    {
        var r = await Driver.ExecuteAsync(new("probe.inject"), new { item, abort = false });
        Assert.Equal(CallStatus.Committed, r.Status);
        return r.Result.GetBoolean();
    }

    internal async Task<Observation> Open()
    {
        var r = await Driver.ExecuteAsync(new("lc.dm.prepare"));
        Assert.Equal(CallStatus.Committed, r.Status);
        var view = Seen;
        Assert.Equal(r.Result.GetBoolean(), view.Turn > 0);
        return view;
    }

    internal async Task<CallStatus> Say(long turn, string text) =>
        (await Actor.ExecuteAsync(new("lc.dm.intend"), new { turn, text })).Status;

    // 仅用于探针的当刻动作。逐层核对真实尝试，不直接向 Mind 注入成功或失败。
    internal async Task Perform(string phrase)
    {
        int prior = Count;
        Assert.Equal(CallStatus.Committed, await Say(Seen.Turn, phrase));
        Assert.Equal("Admitted", Review.Stage);
        await At(App.Now.Ticks);
        Assert.Equal(prior + 1, Count);
        await Reconcile();
        Assert.True(Review.OperationKey > 0);
    }

    internal async Task<CallStatus> Resolve(MeaningRequest request, string kind, int pick) =>
        (await Driver.ExecuteAsync(new("lc.dm.resolve"), new { turn = request.Turn, text = request.Text,
            meaning = new Meaning(kind, pick) })).Status;

    internal async Task Classify(string text, string kind, int pick)
    {
        Assert.Equal(CallStatus.Committed, await Say((await Open()).Turn, text));
        Assert.Equal("Interpreting", Review.Stage);
        Assert.Equal(CallStatus.Committed, await Resolve(Request, kind, pick));
    }

    internal async Task Reconcile()
    {
        var r = await Driver.ExecuteAsync(new("lc.dm.reconcile"));
        Assert.Equal(CallStatus.Committed, r.Status);
    }

    internal async Task At(long ticks = 0) =>
        Assert.Equal(CallStatus.Succeeded, (await App.AdvanceToAsync(TimeSpan.FromTicks(ticks))).Status);

    /// <summary>等待本例独占的应用关闭。</summary>
    /// <returns>完整停止和释放操作。</returns>
    public ValueTask DisposeAsync() => App.DisposeAsync();
}
