// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：按独立的算术预期检验模拟生理变化、清醒门控、到期和分段不变性。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Body;
using Avls.Life.Memory;
using Avls.Life.Participation;
using Avls.Life.Projects;
using Avls.Life.Transit;
using Avls.Life.Commerce;
using Avls.Life.Dm;
using Avls.Life.Mind;
using Avls.Life.World;
using Avls.MindLab;
using static Avls.Life.Mind.Tests.HabitatRig;

namespace Avls.Life.Mind.Tests;

/// <summary>只比较真实插件产生的状态。不能把模型对感觉的叙述当作事实。</summary>
public sealed class PhysiologyTests
{
    private static LivingEnvironment Room(int day = 0, int night = 0, bool quiet = true) =>
        new(new("r", [new("r", "房间", day, night, quiet)], []), new(800, 750, 300), [], 17);

    /// <summary>比较两种地点在同一时刻的水分、能量及冷热负担，恰好到日落才切换输入。</summary>
    /// <returns>切换前一刻、切换时、切换后独立核对。</returns>
    [Fact]
    public async Task ClimateChangesRatesOnlyAfterSunset()
    {
        await using var r = await Start(Room(2, -1));
        await Advance(r, Hour - 1);
        Assert.True(Space(r).Daylight);
        Assert.Equal(2, Space(r).Climate);
        await Advance(r, 1);
        var p = VitalsOf(r).State;
        Assert.False(Space(r).Daylight);
        Assert.Equal(-1, Space(r).Climate);
        Assert.Equal(560 * Minute, p.Water);
        Assert.Equal(690 * Minute, p.Energy);
        Assert.Equal(120 * Minute, p.Strain);
        Assert.Equal(90, VitalsOf(r).Capacity.Points);
        await Advance(r, 5 * Minute);
        var after = VitalsOf(r).State;
        Assert.Equal(550 * Minute, after.Water);
        Assert.Equal(680 * Minute, after.Energy);
        Assert.Equal(125 * Minute, after.Strain);
    }

    /// <summary>当水分从恰好够用降到不足时，只有越过分界的那个刻度会改写容量。</summary>
    /// <returns>验证下降门槛的半开语义。</returns>
    [Fact]
    public async Task CapacityDropsOneTickBelowThreshold()
    {
        await using var r = await Start(Room() with { Body = new(201, 780, 0) });
        await Advance(r, 30 * Second);
        Assert.Equal(200 * Minute, VitalsOf(r).State.Water);
        Assert.Equal(100, VitalsOf(r).Capacity.Points);
        await Advance(r, 1);
        Assert.Equal(70, VitalsOf(r).Capacity.Points);
        Assert.Contains("渴得很难受", (await r.Open()).Text);
    }

    /// <summary>两人起点与目标相同，只有一人真正获得工作资源。</summary>
    /// <returns>等待消耗基础储备，获配消耗额外储备，工作收尾不再多扣一次。</returns>
    [Fact]
    public async Task WorkloadExistsOnlyDuringAllocation()
    {
        await using var busy = await Start(Room());
        await using var idle = await Start(Room());
        Assert.Equal("Running", await Choose(busy, "练习校对"));
        Assert.Equal(75, VitalsOf(busy).Workload);
        Assert.Equal(0, VitalsOf(idle).Workload);
        await Advance(busy, 3 * Minute);
        await Advance(idle, 3 * Minute);
        var a = VitalsOf(busy);
        var b = VitalsOf(idle);
        Assert.Equal(0, a.Workload);
        Assert.Equal("Completed", busy.Review.Stage);
        Assert.Equal(3 * Minute, b.State.Water - a.State.Water);
        Assert.Equal(6 * Minute, b.State.Energy - a.State.Energy);
        Assert.Equal(6 * Minute, a.State.Pressure - b.State.Pressure);
        await Advance(busy, 2 * Minute);
        Assert.Equal(a.State.Energy - 2 * Minute, VitalsOf(busy).State.Energy);
    }

    /// <summary>同一短休在不同环境中按左端获配恢复，等待不能算作主动短休。</summary>
    /// <param name="quiet">环境是否安静。</param>
    /// <param name="rate">预期每分钟恢复量。</param>
    /// <returns>核对中途和收尾，防止二次发放。</returns>
    [Theory]
    [InlineData(true, 12)]
    [InlineData(false, 6)]
    public async Task RestRecoversContinuously(bool quiet, int rate)
    {
        await using var r = await Start(Room(quiet: quiet));
        Assert.Equal("Running", await Choose(r, "休息一会儿"));
        Assert.True(VitalsOf(r).Resting);
        Assert.Equal(0, VitalsOf(r).Workload);
        await Advance(r, 4 * Minute);
        Assert.Equal((300 - 4 * rate) * Minute, VitalsOf(r).State.Pressure);
        await Advance(r, 6 * Minute);
        Assert.False(VitalsOf(r).Resting);
        Assert.Equal((300 - 10 * rate) * Minute, VitalsOf(r).State.Pressure);
        await Advance(r, Minute);
        Assert.Equal((301 - 10 * rate) * Minute, VitalsOf(r).State.Pressure);
    }

    /// <summary>主动入睡会立刻关掉认知和活动，睡眠中仍有消耗，恰好醒来才恢复。</summary>
    /// <returns>模型发言不能替代睡着后经过的时间。</returns>
    [Fact]
    public async Task VoluntarySleepOpensOnlyAtWake()
    {
        await using var r = await Start(Room() with { Body = new(890, 910, 600) });
        Assert.Equal("Completed", await Choose(r, "躺下睡一觉"));
        Assert.Equal(200 * Minute, Vital(r).SleepLeft);
        Assert.False(VitalsOf(r).Capacity.Awake);
        Assert.Equal(600 * Minute, VitalsOf(r).State.Pressure);
        Assert.Equal(0, (await r.Open()).Turn);
        await Advance(r, 200 * Minute - 1);
        Assert.Equal(0, (await r.Open()).Turn);
        Assert.Equal(0, VitalsOf(r).Capacity.Points);
        await Advance(r, 1);
        Assert.True(VitalsOf(r).Capacity.Awake);
        Assert.Equal(0, VitalsOf(r).State.Pressure);
        Assert.Equal(690 * Minute, VitalsOf(r).State.Water);
        Assert.Equal(710 * Minute, VitalsOf(r).State.Energy);
        Assert.True((await r.Open()).Turn > 0);
    }

    /// <summary>工作中失去清醒条件，睡眠区间不能增加业务投入或生成完成事实。</summary>
    /// <returns>自然过期后不会产生技能，业务负荷清零。</returns>
    [Fact]
    public async Task ForcedSleepCannotCreditUnfinishedWork()
    {
        await using var r = await Start(Room() with { Body = new(700, 700, 997) });
        Assert.Equal("Running", await Choose(r, "练习校对"));
        await Advance(r, Minute - 1);
        Assert.True(VitalsOf(r).Capacity.Awake);
        await Advance(r, 1);
        Assert.False(VitalsOf(r).Capacity.Awake);
        Assert.Equal(0, VitalsOf(r).Workload);
        await Advance(r, 11 * Minute);
        Assert.Equal("Interrupted", r.Review.Stage);
        Assert.Equal(0, Assert.Single(Check<Accounts>(r, "commerce.audit").Skills).Level);
        Assert.Equal(0, (await r.Open()).Turn);
        await Advance(r, Vital(r).SleepLeft);
        Assert.True(VitalsOf(r).Capacity.Awake);
        Assert.Equal(0, Assert.Single(Check<Accounts>(r, "commerce.audit").Skills).Level);
    }

    /// <summary>吞咽能力受待消化总量限制，不由“我吃得下”的表态决定。</summary>
    /// <returns>第三次尝试无法越过容量门控。恰好恢复后才允许下一份。</returns>
    [Fact]
    public async Task FullnessBlocksAnotherServingUntilAbsorption()
    {
        var config = Map(new Goods("tea", "浓饮", "a", 3, 100, 420, Use: "喝一份浓饮", Seconds: 10));
        await using var r = await Start(config);
        await Complete(r, "喝一份浓饮", 10 * Second);
        await Complete(r, "喝一份浓饮", 10 * Second);
        var p = VitalsOf(r).State;
        Assert.False(VitalsOf(r).Capacity.Swallow);
        long recovered = r.App.Now.Ticks + (p.PendingWater - 450 * Minute) / 12;
        Assert.Equal("Blocked", await Choose(r, "喝一份浓饮"));
        Assert.Equal(2, Item(r, "tea").Used);
        Assert.Equal(840, VitalsOf(r).State.IngestedWater);
        await r.At(recovered - 1);
        Assert.False(VitalsOf(r).Capacity.Swallow);
        await r.At(recovered);
        Assert.True(VitalsOf(r).Capacity.Swallow);
        await Complete(r, "喝一份浓饮", 10 * Second);
        Assert.Equal(3, Item(r, "tea").Used);
    }

    /// <summary>同一真实复核窗口可以继续或放弃。实际进食只在足额投入时发生。</summary>
    /// <param name="stop">本人是否选择中断。</param>
    /// <returns>中断不扣物品、不摄入，已经过去的基础消耗仍然存在。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptingAMealDoesNotGrantItsBenefit(bool stop)
    {
        var config = Map(new Goods("x", "风干粮", "a", 1, 150, Energy: 400, Use: "进食干粮", Seconds: 300));
        var profile = new MindProfile([new("n", "留意感受", 90)], [new("n", "world", "item_x", 100, "consume")])
            { During = new(ReviewMinutes: 1) };
        await using var r = await Start(config, profile: profile);
        Assert.Equal("Running", await Choose(r, "进食干粮"));
        var start = r.App.Now;
        await r.At(start.Ticks + Minute);
        var call = await r.Driver.ExecuteAsync(new("lc.dm.observe_action"));
        Assert.Equal(CallStatus.Committed, call.Status);
        var watch = Assert.IsType<WatchMoment>(call.Result.ReadAs<ActionObservation>().Moment);
        Assert.True(watch.Turn > 0 && watch.Pulse.CanInterrupt);
        Assert.Equal(Minute, watch.Pulse.Effective);
        Assert.Equal(CallStatus.Committed, await r.Say(watch.Turn, stop ? ActionChoice.Interrupt : ActionChoice.Continue));
        await Advance(r, 4 * Minute);
        Assert.Equal(stop ? "Stopped" : "Completed", r.Review.Stage);
        Assert.Equal(stop ? 1 : 0, Item(r, "x").Left);
        Assert.Equal(stop ? 0 : 400, VitalsOf(r).State.IngestedEnergy);
        Assert.True(VitalsOf(r).State.Energy < config.Body.Energy * Minute);
    }

    /// <summary>宿主可安装更重的工作。极冷、三千克负重、九十点实际强度叠加时检查饱和速率。</summary>
    /// <returns>消化期间可用量保持稳定，完成之后按空闲速率增长，始终只结算一次。</returns>
    [Fact]
    public async Task HeavyWorkCannotOscillateAtTheEnergyBoundary()
    {
        var world = new WorldPlugin(new Habitat("a", [new("a", "库房", -2, -2)],
            [new("box", "工具箱", "a", 1, 3000),
             new("meal", "补给", "a", 1, 150, Energy: 200, Use: "用一份补给", Seconds: 30)], BagGrams: 3100));
        var body = new BodyPlugin("a", new BodySeed(800, 188, 25));
        var project = new ProjectPlugin([new("sort", "整理器材", 2)]);
        var job = new ParticipationClock("projects", interruptible: true).Bind("project", "projects.advance",
            new("heavy", 80, 80, Hands.Either, Awake: true));
        var person = new MindPlugin([body.Feeling, .. world.Ports, .. project.Ports, TransitPlugin.Port],
            "body", "我在库房。");
        var dm = new DmPlugin([new("world", "item_meal", "consume", "consume", []),
            new("world", "item_box", "carry", "carry", []), new("projects", "sort", "advance", "project", [])]);
        var bus = new TransitPlugin([]);
        var activity = new ActivityPlugin(["lc.dm"], "lc.dm", "body",
            [.. world.Actions, .. body.Actions, bus.RideAction, job]);
        var builder = AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.FromHours(9))
            .AddPrincipal("director").AddModelPrincipal("actor", "lc.mind.observe", "lc.dm.intend");
        foreach (var plugin in new IAvlsPlugin[] { person, new MemoryPlugin(), dm, activity, body, world, bus, project })
            builder.AddPlugin(plugin);
        await using var r = new Rig(builder.Build());
        await r.App.StartAsync();
        foreach (string key in new[] { "body.feel", "world.look" })
            Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new(key))).Status);
        await Complete(r, "带上工具箱", 30 * Second);
        await Complete(r, "用一份补给", 30 * Second);
        Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("projects.orient"))).Status);
        Assert.Equal("Running", await Choose(r, "整理器材"));
        var start = VitalsOf(r);
        Assert.Equal(90, start.Workload);
        Assert.Equal(85, start.Capacity.Points);
        await Advance(r, 2 * Minute);
        Assert.Equal("Completed", r.Review.Stage);
        var end = VitalsOf(r);
        Assert.Equal(start.State.Energy, end.State.Energy);
        Assert.Equal(start.State.PendingEnergy - 16 * Minute, end.State.PendingEnergy);
        Assert.Single(Check<ProjectView>(r, "projects.audit").Finished);
        await Advance(r, Minute);
        Assert.Equal(end.State.Energy + 2 * Minute, VitalsOf(r).State.Energy);
    }

    /// <summary>相同摄入之后，跨越吸收、昼夜、失效、入睡和醒来，多种推进粒度结果必须相同。</summary>
    /// <returns>倒序装配加不规则刻度与一次推进一致，没有自动取食。</returns>
    [Fact]
    public async Task ChunkingAndRegistrationDoNotChangePhysicalHistory()
    {
        var config = Map(new Goods("mix", "混合物", "a", 3, 230, 173, 252, "用一份混合物", 30, LifeMinutes: 81));
        config.World.Places[0] = new("a", "山坡", 2, -1, false);
        config = config with { StartHour = 17, Body = new(960, 980, 630) };
        await using var a = await Start(config);
        await using var b = await Start(config, true);
        await Complete(a, "用一份混合物", 30 * Second);
        await Complete(b, "用一份混合物", 30 * Second);
        long end = a.App.Now.Ticks + 49 * Hour + 781;
        await a.At(end);
        var random = new Random(57);
        while (b.App.Now.Ticks < end) await b.At(Math.Min(end, b.App.Now.Ticks + random.NextInt64(1, 2 * Hour)));
        Assert.Equal(VitalsOf(a), VitalsOf(b));
        Assert.Equal(Vital(a), Vital(b));
        Assert.Equal(JsonSerializer.Serialize(Space(a)), JsonSerializer.Serialize(Space(b)));
        Assert.Equal(1, Item(a, "mix").Used);
        Assert.Equal(2, Item(a, "mix").Lost);
        Assert.Equal(173, VitalsOf(a).State.IngestedWater);
        Assert.Equal(252, VitalsOf(a).State.IngestedEnergy);
    }
}
