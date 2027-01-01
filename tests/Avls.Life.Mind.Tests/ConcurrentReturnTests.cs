// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：让两个独立提供者都承诺保留投入，检查认知容量、后台变动、控制权及最终学习。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Memory;
using Avls.Life.Participation;
using static Avls.Life.Mind.Tests.WatchRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

[Plugin("second")]
internal sealed partial class AnotherWork : IAvlsPlugin
{
    private readonly ParticipationClock _clock = new("second", interruptible: true, resumable: true);
    internal ActionBinding Binding => _clock.Bind("another", "second.start", new("participate", 5, 5, Awake: true));

    /// <summary>该提供者拥有独立的业务位置、会话和计时器。</summary>
    /// <param name="builder">插件作用域。</param>
    public void Configure(PluginBuilder builder)
    {
        _clock.Register(builder);
        builder.Grant("start", "lc.activity", Access.Invoke);
    }

    [Transaction("start", Description = "开始另一项定长工作"), Export]
    private EffectResult Start(PluginTransactionContext ctx, [Description("本次对象")] string target,
        [Description("原尝试键")] long operationKey) => _clock.Begin(ctx, target, operationKey, TimeSpan.FromMinutes(5));

    [Transaction("interrupt", Description = "结束另一项未完成工作"), Export]
    private bool Interrupt(PluginTransactionContext ctx, [Description("原会话号")] string sessionId,
        [Description("原尝试键")] long operationKey) => _clock.Interrupt(ctx, sessionId, operationKey);

    [Transaction("finish", Modes = Access.Predict)]
    private void Finish(PluginTransactionContext ctx) => _clock.Finish(ctx, _ => true);
}

/// <summary>只允许一个前台和一个保留位置。每一项都能独立丢失或结束。</summary>
public sealed class ConcurrentReturnTests
{
    private static RecordedProfile Both => Profile with
        { Breadth = 4, Engagement = new(QuietSeconds: 5) { Resumption = new() } };

    private static ResumptionView Status(Rig r) =>
        r.Driver.Query(new("lc.mind.resumption")).Result.ReadAs<ResumptionView>();

    private static async Task<Rig> Pair()
    {
        var first = new WatchProvider(false, true, true, false, true);
        var second = new AnotherWork();
        var app = AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("director")
            .AddModelPrincipal("actor", "lc.mind.observe", "lc.dm.intend")
            .AddPlugin(new RecordedMindPlugin([new("probe", "a", 100, ["stay"]), new("probe", "b", 100, ["take"]),
                new("probe", "c", 100, ["take"])], "probe", "我愿意自己权衡。", profile: Both))
            .AddPlugin(new MemoryPlugin()).AddPlugin(new Probe("OK")).AddPlugin(first).AddPlugin(second)
            .AddPlugin(new DmPlugin([new("probe", "a", "stay", "persist", []),
                new("probe", "b", "take", "another", []), new("probe", "c", "take", "touch", [])]))
            .AddPlugin(new ActivityPlugin(["lc.dm"], "lc.dm", "probe", [first.Binding, second.Binding, Probe.Action]))
            .Build();
        await app.StartAsync();
        var r = new Rig(app);
        Assert.True(await r.Send(new("a", 1, "甲就在面前。", 70, 3600 * Second, [new("stay", "one", First)])));
        await Schedule(r, 60 * Second, Alternative(life: 3600 * Second));
        return r;
    }

    /// <summary>第二项也可保留。第一项仍在时不能嵌套暂停，第一项被撤回后须先明确交付丢失的结果。</summary>
    /// <param name="pause">接到变化时是否决定暂时离开第二项。</param>
    /// <returns>第二项始终持有独立原键，第一次进度丢失不能被第二份暂停说明覆盖。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoQualifiedProvidersCompeteForOnePlace(bool pause)
    {
        await using var r = await Pair();
        var actor = new Responses(First, ActionChoice.Pause, Other);
        await using var session = new MindSession(r.App, actor);
        Assert.Equal(LifeStop.Horizon, (await session.RunUntilAsync(TimeSpan.FromSeconds(62))).Stop);
        var held = Status(r);
        Assert.Equal(First, held.Phrase);
        var other = r.Review;
        Assert.Equal("Running", other.Stage);
        Assert.NotEqual(held.OperationKey, other.OperationKey);
        async Task<WatchMoment> Disturb(int second, int version)
        {
            await Schedule(r, second * Second, Alternative(version: version, topic: "c", phrase: "第三个选择"));
            var run = await session.RunUntilAsync(TimeSpan.FromSeconds(second), maxTurns: 0);
            Assert.Equal(LifeStop.TurnLimit, run.Stop);
            var moment = Assert.Single(run.Events, e => e.Watch is { Turn: > 0 }).Watch!;
            Assert.Equal(other.OperationKey, moment.Pulse.OperationKey);
            Assert.Equal(3, moment.FromTurn);
            return moment;
        }
        var firstCheck = await Disturb(80, 1);
        Assert.Null(firstCheck.Pause);
        Assert.False(r.Seen.CanPause);
        Assert.Equal(CallStatus.Rejected, await r.Say(firstCheck.Turn, ActionChoice.Pause));
        Assert.Equal(CallStatus.Committed, await r.Say(firstCheck.Turn, ActionChoice.Continue));
        Assert.Equal(held, Status(r));
        await r.Reconcile();
        await r.At(84 * Second);
        Assert.True(await r.Send(new("a", 2, "", 0, 0, [])));
        await r.Reconcile();
        Assert.Equal("Changed", Status(r).Stage);
        Assert.Equal(other, r.Review);
        var secondCheck = await Disturb(90, 2);
        Assert.NotNull(secondCheck.Pause);
        Assert.True(r.Seen.CanPause);
        Assert.Contains("没能保留", r.Seen.Text);
        Assert.Contains(First, r.Seen.Text);
        var decision = r.Seen;
        Assert.Equal(CallStatus.Rejected, await r.Say(secondCheck.Turn, ActionChoice.Discard));
        Assert.Equal(decision, r.Seen);
        Assert.Equal(CallStatus.Committed, await r.Say(secondCheck.Turn, pause ? ActionChoice.Pause : ActionChoice.Continue));
        if (pause)
        {
            Assert.Equal(28 * Second, Status(r).Saved);
            Assert.Equal(1, Status(r).Pauses);
            Assert.Equal(3, Status(r).FromTurn);
            Assert.Equal(other.OperationKey, Status(r).OperationKey);
            await r.At(95 * Second);
            var opening = await r.Open();
            Assert.DoesNotContain("没能保留", opening.Text);
            Assert.Equal(CallStatus.Committed, await r.Say(opening.Turn, Other));
        }
        await r.At((pause ? 367 : 362) * Second);
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Equal(pause ? "Completed" : "Changed", Status(r).Stage);
        Assert.DoesNotContain("没能保留", (await r.Open()).Text);
        Assert.Equal(3, r.Agenda.Update!.FromTurn);
        Assert.Equal(1, Assert.Single(r.Purpose.Experience).Successes);
    }

    /// <summary>接回后，主动放弃和因缺少真实投入超时有不同的学习语义。</summary>
    /// <param name="stop">主动停止或者失去分配。</param>
    /// <returns>只对已经重新参与后真正失败的那次原尝试记负样本。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReturningDoesNotGuaranteeCompletion(bool stop)
    {
        await using var r = await Start(profile: Both, life: 1800 * Second, resumable: true);
        var original = r.Review;
        await Schedule(r, 60 * Second, Alternative());
        await using var session = new MindSession(r.App, new Responses(ActionChoice.Pause));
        Assert.Equal(LifeStop.Horizon, (await session.RunUntilAsync(TimeSpan.FromSeconds(60))).Stop);
        await r.At(90 * Second);
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, First));
        Assert.Equal("Resumed", r.Review.Stage);
        if (stop)
        {
            await Schedule(r, 140 * Second, Alternative(version: 2));
            Assert.Equal(LifeStop.TurnLimit, (await session.RunUntilAsync(TimeSpan.FromSeconds(140), 0)).Stop);
            Assert.Equal(CallStatus.Committed, await r.Say(r.Seen.Turn, ActionChoice.Interrupt));
        }
        else
        {
            await r.At(140 * Second);
            Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("probe.points"),
                new { amount = 0 })).Status);
            await r.At(1200 * Second);
            await r.Reconcile();
        }
        var end = Status(r);
        Assert.Equal(stop ? "Stopped" : "Failed", end.Stage);
        Assert.Equal(original.OperationKey, end.OperationKey);
        Assert.Equal(30 * Second, end.Away);
        await r.Open();
        Assert.Equal(1, r.Agenda.Update!.FromTurn);
        Assert.Equal(stop ? "Interrupted" : "Failed", r.Agenda.Update.Kind);
        Assert.False(r.Agenda.Update.Reinforced);
        if (stop) Assert.Empty(r.Purpose.Experience);
        else Assert.Equal(0, Assert.Single(r.Purpose.Experience).Successes);
    }
}
