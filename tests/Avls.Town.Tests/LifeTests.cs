// ============================================================================
// 模块分层：Test - 人格、记忆和自主活动（Avls.Town.Tests）
// 文件职责：在成对对照中改变单个初值或机会，检验唤醒、习惯、私有经历、可错的愿望及实体使用。
// ============================================================================

using Avls.Decisions;
using Avls.LifeModel;
using Avls.WorldCore;

namespace Avls.Town.Tests;

/// <summary>覆盖从病程到有限行动、从人格倾向到人际互动的正反路径。</summary>
public sealed class LifeTests
{
    /// <summary>同一组工作样本仅改变病程速率，分别核验实际风险、连续检出和没有病程的结果。</summary>
    [Fact]
    public async Task SameSamplesDifferentCapacityDifferentOutcome()
    {
        var scene = Scenario.Office(9);
        await using var sick = await TownSession.StartAsync(scene);
        await using var well = await TownSession.StartAsync(scene.Change(p => p with { Growth = 0 }));
        foreach (var town in new[] { sick, well })
            await town.RunUntilAsync(Exercise.At(9, 54), new Planner());
        Assert.Equal(9, sick.Job("lin").Entered);
        Assert.Equal(9, well.Job("lin").Entered);
        Assert.Equal(2, sick.Job("lin").Streak);
        Assert.Equal(0, well.Job("lin").Errors);
        Assert.Null(well.Observe("lin"));
        var view = Assert.IsType<Perspective>(sick.Observe("lin"));
        Assert.Contains(view.Observations, o => o.Signal is { Kind: "mistake", Value: 2 });
        Assert.Contains(view.Needs, o => o.Signal.Kind == "dry");
        Assert.DoesNotContain(view.Observations, o => o.Signal.Kind == "chill");
        Assert.Contains(view.Memories, m => m is { Kind: MemoryKind.Reflection, Sources.Length: 2 });
        Assert.Equal(new Act("use", "water"), Planner.Rank(view)[0].First.Act);
        var proof = sick.Explain(sick.Status("lin").Wake);
        foreach (var kind in new[] { "burden", "capacity", "error", "detected", "perceived", "attention", "wake" })
            Assert.Contains(proof, e => e.Fact.Kind == kind);
        Assert.Equal(2, proof.Count(e => e.Fact.Kind == "error"));
        Assert.All(sick.Events, e => Assert.All(e.Fact.Parents, parent => Assert.InRange(parent, 1, e.Id - 1)));
    }

    /// <summary>平移开局且改变增长速度，预测随积分变化，绝对钟点没有固定刺激。</summary>
    [Fact]
    public async Task ThresholdIsRelativeAndPrecise()
    {
        var scene = Scenario.Office().Change(p => p with { Growth = 30 }) with { StartMinute = 497 };
        await using var town = await TownSession.StartAsync(scene);
        var threshold = TimeSpan.FromMinutes(scene.StartMinute + 110);
        await town.RunUntilAsync(threshold - TimeSpan.FromTicks(1));
        Assert.DoesNotContain(town.Memories("lin"), m => m.Event == "chill");
        await town.RunUntilAsync(threshold);
        Assert.Equal(threshold.Ticks, Assert.Single(town.Memories("lin"), m => m.Event == "chill").At);
    }

    /// <summary>在同一种饮水习惯下，仅改变饮水点是否开放，真实时间消耗和活动恢复必须有差异。</summary>
    /// <param name="water">场所服务是否存在。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HabitNeedsResourceAndConsumesTime(bool water)
    {
        var scene = Scenario.Office().Change(p => p with { Self = p.Self with { WaterHabit = 95 },
            Growth = 0, Water = 5, Skill = 100, Difficulty = 0, Debt = 0 });
        await using var town = await TownSession.StartAsync(scene with { District = scene.District with { OfficeWater = water } });
        await town.Do(new("work"));
        await town.RunUntilAsync(Exercise.At(9, 8));
        Assert.Equal(water ? "use" : "work", town.Status("lin").Act?.Verb);
        Assert.DoesNotContain(town.Memories("lin"), m => m.Event == "drink");
        await town.RunUntilAsync(Exercise.At(9, 9));
        Assert.Equal(water ? 1 : 0, town.Events.Count(e => e.Fact.Kind == "habit"));
        Assert.Equal(water, town.Memories("lin").Any(m => m.Event == "drink"));
        Assert.Equal("work", town.Status("lin").Act?.Verb);
        Assert.Single(town.Frames);
    }

    /// <summary>一次请求不能代同伴作答。强信号撤销真实预约，被打断的工作不会在原到期点幽灵结算。</summary>
    [Fact]
    public async Task ARequestInterruptsButDoesNotTransferAnItem()
    {
        await using var town = await TownSession.StartAsync(Scenario.Colleagues());
        Assert.True(await town.TryAsync(town.Observe("zhou")!, new(new("work"))));
        await town.Do(new("ask", "thermometer", "zhou"));
        Assert.Equal(0, town.Pending);
        Assert.DoesNotContain(town.Observe("lin")!.Scene.Items, i => i.Purpose == "measure");
        var zhou = Assert.IsType<Perspective>(town.Observe("zhou"));
        Assert.Contains(zhou.Offers, o => o.Act.Verb == "lend");
        Assert.Single(town.Events, e => e.Fact.Kind == "interrupt");
        await town.Do(new("decline", "thermometer", "lin"), "zhou");
        await town.RunUntilAsync(Exercise.At(9, 5));
        Assert.Equal(0, town.Job("zhou").Entered);
        Assert.Contains(town.Memories("lin"), m => m.Event == "refused");
        Assert.DoesNotContain(town.Memories("zhou"), m => m.Event == "refused");
        Assert.Empty(town.World().Requests);
        Assert.False(await town.TryAsync(zhou, new(new("work"))));
    }

    /// <summary>同样的热心程度和个人经历可产生一次真实借还，两份记忆各自形成。</summary>
    [Fact]
    public async Task TwoMindsCanCooperate()
    {
        await using var town = await TownSession.StartAsync(Scenario.Colleagues());
        var meter = Assert.Single(town.World().Items, i => i.Owner == "zhou");
        await town.RunUntilAsync(Exercise.At(10, 40), new Planner());
        var item = town.World().Items.Single(i => i.Id == meter.Id);
        Assert.Equal("bag:zhou", item.Container);
        Assert.Equal("zhou", item.Owner);
        Assert.Single(town.Events, e => e.Fact.Kind == "loan");
        Assert.Single(town.Events, e => e.Fact.Kind == "returned");
        Assert.Single(town.Events, e => e.Fact.Kind == "reading");
        Assert.Empty(town.Accounts().Recent);
        Assert.Contains(town.Memories("zhou"), m => m is { Kind: MemoryKind.Reflection, Event: "reliable" });
        Assert.DoesNotContain(town.Memories("zhou"), m => m.Event == "reading");
        Assert.True(town.Personality("zhou").Trust > Scenario.Colleagues().People[1].Self.Trust);
    }

    /// <summary>未实现的种类不会产生“搜索失败”的错误世界观，故障设备也不会产生体温真值。</summary>
    [Fact]
    public async Task UnimplementedIsDifferentFromMissingAndBroken()
    {
        await using var town = await TownSession.StartAsync(WorldTests.Meter(0, works: false));
        var view = town.Observe("lin")!;
        Assert.False(await town.TryAsync(view, new(new("search", "quantum", "cabinet"), "世界上没有它。")));
        Assert.Empty(town.Events);
        await town.Do(new("move", "shop"));
        await town.Do(new("buy", "meter"));
        var item = Assert.Single(town.World().Items);
        await town.Do(new("take", item.Id));
        await town.Do(new("use", item.Id));
        Assert.Contains(town.Memories("lin"), m => m.Event == "broken");
        Assert.DoesNotContain(town.Memories("lin"), m => m.Event is "reading" or "miss");
        Assert.DoesNotContain("℃", PromptComposer.Compose(town.Observe("lin")!).User);
    }
}
