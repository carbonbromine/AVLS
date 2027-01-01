// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：用任意做法、寿命与参与模式检验途中取舍。投递者和业务执行者分离。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Dm;
using Avls.Life.Memory;
using Avls.Life.Participation;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

[Plugin("effort")]
internal sealed partial class WatchProvider(bool passive, bool interruptible, bool support, bool fail, bool resumable) : IAvlsPlugin
{
    private readonly ParticipationClock _clock = new("effort", passive, support, resumable);
    internal ActionBinding Binding => _clock.Bind("persist", "effort.start",
        new("attention", 5, 5, Awake: true, Interruptible: interruptible));

    /// <summary>只提供持续投入与真实终止证据。</summary>
    /// <param name="builder">插件自己的作用域。</param>
    public void Configure(PluginBuilder builder)
    {
        _clock.Register(builder);
        builder.Grant("start", "lc.activity", Access.Invoke);
    }

    [Transaction("start", Description = "开始持续投入"), Export]
    private EffectResult Start(PluginTransactionContext ctx, [Description("选定对象")] string target,
        [Description("原尝试键")] long operationKey) => _clock.Begin(ctx, target, operationKey, TimeSpan.FromMinutes(5));

    [Transaction("interrupt", Description = "故意模拟业务方没有提供终态"), Export]
    private bool Interrupt(PluginTransactionContext ctx, [Description("原会话号")] string sessionId,
        [Description("原尝试键")] long operationKey) => fail || _clock.Interrupt(ctx, sessionId, operationKey);

    [Transaction("finish", Modes = Access.Predict)]
    private void Finish(PluginTransactionContext ctx) => _clock.Finish(ctx, _ => true);
}

/// <summary>独立于定长计时器的提供者。允许预报落空，并继续报告真实投入。</summary>
[Plugin("uncertain")]
internal sealed partial class OpenEndedWork(long forecast) : IAvlsPlugin
{
    private readonly StateRef<Evidence> _evidence = StateRef.Define<Evidence>("evidence", new([], []));
    internal static ActionBinding Binding => ActionBinding.For<TargetInput, EffectResult>(
        new("persist", "uncertain.start", [new("work", 5, 5)], [new("Started", Effect.Running)],
            TargetField: "target", IdPath: "sessionId"));

    public void Configure(PluginBuilder builder)
    {
        builder.GrantRead(_evidence, "lc.activity");
        builder.Grant("start", "lc.activity", Access.Invoke);
        builder.Grant("effective", "director", Access.Query);
        builder.RequireState<GrantView>("lc.activity.alloc_uncertain");
        builder.EvolveFromBefore(interval =>
        {
            if (interval.Before.Get(_evidence).Sessions is not [var item] || item.Effort is not { } effort ||
                !interval.Before.Get<GrantView>("lc.activity.alloc_uncertain").Items.Any(g => g.SessionId == item.Id))
                return;
            var current = effort with { Effective = effort.Effective + interval.Duration.Ticks };
            interval.Set(_evidence, new([], [item with { Effort = current }]));
        });
    }

    [Query("effective", Description = "测试核对无定长尝试的真实累计投入"), Export]
    private long Effective(PluginQueryContext ctx) => ctx.States.Get(_evidence).Sessions.Single().Effort!.Effective;

    [Transaction("start", Description = "开始没有固定终点的尝试"), Export]
    private EffectResult Begin(PluginTransactionContext ctx, [Description("预期操作")] string target,
        [Description("原尝试")] long operationKey)
    {
        var session = new Session(target, operationKey, 1, true)
            { Effort = new(0, forecast > 0 ? forecast : null) };
        ctx.States.Set(_evidence, new([], [session]));
        return new("Started", target);
    }
}

internal static class WatchRig
{
    internal const long Second = TimeSpan.TicksPerSecond;
    internal const string First = "守着甲";
    internal const string Other = "处理乙";
    internal static RecordedProfile Profile => new([new("a", "完成手头的事", 100, 55), new("b", "顾及另一件事", 100, 93)],
        [new("a", "probe", "a", 82, "stay", 45), new("b", "probe", "b", 100, "take", 50)],
        Reactivity: 0, Planning: new(), Engagement: new(QuietSeconds: 5));

    internal static async Task<Rig> Start(bool passive = false, bool interruptible = true, bool support = true,
        bool fail = false, bool reverse = false, MindProfile? profile = null, bool personal = false, bool begin = true,
        long life = 900 * Second, long? forecast = null, bool resumable = false, MindPrompts? prompts = null)
    {
        var effort = new WatchProvider(passive, interruptible, support && !passive, fail, resumable);
        IAvlsPlugin provider = forecast.HasValue ? new OpenEndedWork(forecast.Value) : effort;
        var binding = forecast.HasValue ? OpenEndedWork.Binding : effort.Binding;
        IAvlsPlugin[] plugins = [
            Avls.MindLab.LifeAssembly.CreateMind([new("probe", "a", 100, ["stay"]), new("probe", "b", 100, ["take"], AllowsDuration: true),
                new("probe", "c", 100, ["take"]), new("probe", "d", 100, [])], "probe",
                "我有自己的打算。", prompts, profile: profile ?? Profile),
            new MemoryPlugin(), new Probe("OK"), provider,
            new DmPlugin([new("probe", "a", "stay", "persist", []), new("probe", "b", "take", "touch", []),
                new("probe", "c", "take", "touch", [])]),
            new ActivityPlugin(["lc.dm"], "lc.dm", "probe", [binding, Probe.Action])
        ];
        var builder = AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("director")
            .AddModelPrincipal("actor", "lc.mind.observe", "lc.dm.intend");
        foreach (var plugin in reverse ? plugins.Reverse() : plugins) builder.AddPlugin(plugin);
        var r = new Rig(builder.Build());
        await r.App.StartAsync();
        Assert.True(await r.Send(new("a", 1, "甲就在面前。", 70, life, [new("stay", "one", First)])));
        if (!begin) return r;
        var view = await r.Open();
        if (personal)
        {
            var note = new ThoughtNote("尚未做完", "start", "自己的打算", [First, First]);
            var result = await r.Driver.ExecuteAsync(new("lc.mind.stage_note"), new { turn = view.Turn, text = First, note });
            Assert.Equal(CallStatus.Committed, result.Status);
        }
        Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, First));
        await r.At();
        await r.Reconcile();
        Assert.Equal(passive ? "Accepted" : "Running", r.Review.Stage);
        return r;
    }

    internal static Impression Alternative(long life = 600 * Second, long version = 1, int salience = 95,
        string phrase = Other, string topic = "b") =>
        new(topic, version, "有一件事值得再想想。", salience, life, [new("take", "origin", phrase)]);

    internal static async Task Schedule(Rig r, long when, Impression item) =>
        Assert.Equal(CallStatus.Accepted, (await r.Driver.ScheduleAsync("probe.inject", TimeSpan.FromTicks(when),
            new { item, abort = false })).Status);
    internal static Direction Next(Rig r) => r.Driver.Query(new("lc.dm.next")).Result.ReadAs<Direction>();
    internal static PlanRevision Revision(Rig r) => r.Driver.Query(new("lc.mind.replanning")).Result.ReadAs<PlanRevision>();
}
