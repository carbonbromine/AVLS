// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：通过真实 DM 和 Activity 检查发现、物权、时效、进食、补给和权限边界。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.World;
using Avls.MindLab;
using static Avls.Life.Mind.Tests.HabitatRig;

namespace Avls.Life.Mind.Tests;

/// <summary>所有动作都由当前可见机会提出。诊断读取只用于断言。</summary>
public sealed class HabitatTests
{
    private static Goods Sample => new("packet", "谷物包", "a", 2, 600, 90, 270, "尝一份谷物", 90);

    /// <summary>远方和隐蔽物件都不能靠知道名字打开。完成查看仅揭示当时在场的物品。</summary>
    /// <returns>最后一个刻度之前看不到目标，查看后库存原封不动。</returns>
    [Fact]
    public async Task DiscoveryRequiresLocalParticipation()
    {
        var config = Map(Sample with { Hidden = true }, new("remote", "远地罐子", "b", 1, 100));
        await using var r = await Start(config);
        var first = await r.Open();
        Assert.DoesNotContain("谷物", first.Text);
        Assert.DoesNotContain("远地罐子", first.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(first.Turn, "尝一份谷物"));
        Assert.Equal("Unsupported", r.Review.Stage);
        Assert.Equal("Running", await Choose(r, "仔细查看周围"));
        await Advance(r, Minute - 1);
        Assert.False(Item(r, "packet").Found);
        Assert.Empty(Space(r).Searched);
        await Advance(r, 1);
        Assert.Equal("Completed", r.Review.Stage);
        Assert.True(Item(r, "packet").Found);
        Assert.Equal(2, Item(r, "packet").Left);
        Assert.Equal(["a"], Space(r).Searched);
        var after = await r.Open();
        Assert.DoesNotContain("远地罐子", after.Text);
        Assert.Contains("尝一份谷物", r.Desk.Choices);
        Assert.DoesNotContain("仔细查看周围", r.Desk.Choices);
    }

    /// <summary>一次携带、乘车、放下、离开后核对唯一位置和重量。</summary>
    /// <param name="reverse">是否反向注册插件。</param>
    /// <returns>过境期间不读取目的地物品，卸下后不再负重。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InventoryTravelsWithoutDuplicating(bool reverse)
    {
        await using var r = await Start(Map(Sample, new("box", "铁盒", "b", 1, 600)), reverse);
        await Complete(r, "带上谷物包", 30 * Second);
        Assert.Equal(1200, Space(r).Grams);
        Assert.Equal("bag", Item(r, "packet").Location);
        Assert.Equal(95, VitalsOf(r).Capacity.Points);
        Assert.Equal("Accepted", await Choose(r, "乘车到屋内"));
        await Advance(r, 3 * Minute - 1);
        Assert.Equal("enroute", MapOf(r).Here);
        Assert.Equal("enroute", VitalsOf(r).Capacity.Location);
        Assert.Equal(0, VitalsOf(r).Workload);
        Assert.Equal(1200, Space(r).Grams);
        await Advance(r, 1);
        Assert.Equal("b", MapOf(r).Here);
        Assert.Equal(-1, Space(r).Climate);
        var seen = await r.Open();
        Assert.Contains("装不下", seen.Text);
        Assert.DoesNotContain("带上铁盒", r.Desk.Choices);
        await Complete(r, "把谷物包放在这里", 30 * Second);
        Assert.Equal("b", Item(r, "packet").Location);
        Assert.Equal(0, Space(r).Grams);
        Assert.Equal(100, VitalsOf(r).Capacity.Points);
        Assert.Equal("Accepted", await Choose(r, "乘车到庭院"));
        await Advance(r, 2 * Minute);
        Assert.Equal("a", MapOf(r).Here);
        await r.Open();
        Assert.DoesNotContain("尝一份谷物", r.Desk.Choices);
        Assert.Equal(2, Item(r, "packet").Left);
    }

    /// <summary>同一份混合补给先入消化队列，再按经过时间进入可用储备。</summary>
    /// <returns>收尾只核销一次，随后仍有基础消耗。</returns>
    [Fact]
    public async Task MealIsDebitedOnceAndAbsorbedLater()
    {
        await using var r = await Start(Map(Sample));
        await Complete(r, "带上谷物包", 30 * Second);
        Assert.Equal("Running", await Choose(r, "尝一份谷物"));
        await Advance(r, 90 * Second - 1);
        Assert.Equal(2, Item(r, "packet").Left);
        Assert.Equal(0, VitalsOf(r).State.PendingEnergy);
        var before = VitalsOf(r).State;
        await Advance(r, 1);
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Equal(1, Item(r, "packet").Used);
        Assert.Equal(1, Item(r, "packet").Left);
        Assert.Equal(600, Space(r).Grams);
        var now = VitalsOf(r).State;
        Assert.True(now.Water < before.Water && now.Energy < before.Energy);
        Assert.Equal(90 * Minute, now.PendingWater);
        Assert.Equal(270 * Minute, now.PendingEnergy);
        await Advance(r, 5 * Minute);
        var later = VitalsOf(r).State;
        Assert.Equal(30 * Minute, later.PendingWater);
        Assert.Equal(230 * Minute, later.PendingEnergy);
        Assert.Equal(now.Water + 50 * Minute, later.Water);
        Assert.Equal(now.Energy + 35 * Minute, later.Energy);
        Assert.Equal(90, later.IngestedWater);
        Assert.Equal(270, later.IngestedEnergy);
        Assert.Equal(1, Item(r, "packet").Used);
    }

    /// <summary>截止是半开区间。先开始、到期前尚未结束也不能制造摄入。</summary>
    /// <param name="duration">实际所需秒数。</param>
    /// <param name="reverse">安装次序。</param>
    /// <returns>在到期前、恰好到期和超过到期三种条件下检查物品守恒。</returns>
    [Theory]
    [InlineData(59, false)]
    [InlineData(60, false)]
    [InlineData(60, true)]
    [InlineData(61, true)]
    public async Task ExpiryIsExclusive(int duration, bool reverse)
    {
        await using var r = await Start(Map(Sample with { Count = 1, LifeMinutes = 1, Seconds = duration }), reverse);
        Assert.Equal("Running", await Choose(r, "尝一份谷物"));
        Assert.Equal(9 * Hour, r.App.Now.Ticks);
        await Advance(r, Math.Max(duration, 60) * Second);
        var s = Item(r, "packet");
        Assert.Equal(0, s.Left);
        Assert.Equal(duration < 60 ? 1 : 0, s.Used);
        Assert.Equal(1, s.Used + s.Lost);
        Assert.Equal(s.Used * Sample.Water, VitalsOf(r).State.IngestedWater);
        Assert.Equal(duration < 60, r.Review.Stage == "Completed");
    }

    /// <summary>固定供给在整点消耗时不能在同一边界多补给，满额不累计隐藏额度。</summary>
    /// <returns>延后一个周期恢复一份，长时间等待不溢出。</returns>
    [Fact]
    public async Task RegenerationUsesLeftEndpointVacancy()
    {
        await using var r = await Start(Map(Sample with { Count = 1, Portable = false, Seconds = 60, RefillMinutes = 1 }));
        await Complete(r, "尝一份谷物", Minute);
        Assert.Equal(0, Item(r, "packet").Left);
        await Advance(r, Minute - 1);
        Assert.Equal(0, Item(r, "packet").Left);
        await Advance(r, 1);
        Assert.Equal(1, Item(r, "packet").Left);
        await Advance(r, 10 * Hour);
        Assert.Equal(1, Item(r, "packet").Added);
        Assert.Equal(1, Item(r, "packet").Used);
    }

    /// <summary>变质只能撤回使用机会。实际处理变质物之前，随身重量仍然存在。</summary>
    /// <returns>丢弃需要完整投入，与进食分别入账。</returns>
    [Fact]
    public async Task SpoiledCargoDoesNotVanish()
    {
        await using var r = await Start(Map(Sample with { LifeMinutes = 2 }));
        await Complete(r, "带上谷物包", 30 * Second);
        await Advance(r, 90 * Second);
        Assert.Equal(1200, Space(r).Grams);
        Assert.Equal(2, Item(r, "packet").Lost);
        Assert.Equal(0, Item(r, "packet").Left);
        Assert.Contains("已变质", (await r.Open()).Text);
        Assert.DoesNotContain("尝一份谷物", r.Desk.Choices);
        Assert.Equal("Running", await Choose(r, "丢弃变质的谷物包"));
        await Advance(r, 30 * Second - 1);
        Assert.Equal(1200, Space(r).Grams);
        await Advance(r, 1);
        Assert.Equal(0, Space(r).Grams);
        Assert.Equal(2, Item(r, "packet").Discarded);
        Assert.Equal(0, Item(r, "packet").Lost);
        Assert.Equal(0, VitalsOf(r).State.IngestedEnergy);
    }

    /// <summary>设施在使用最后一刻关闭时拒绝本次结算。下一开放期仍须重新选择。</summary>
    /// <param name="reverse">是否反向装配。</param>
    /// <returns>正确处理跨越午夜的营业时段和端点。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingTimeInvalidatesAnUnfinishedUse(bool reverse)
    {
        var config = Map(Sample with { Portable = false, Seconds = 120, Hours = new(17, 10) });
        await using var r = await Start(config, reverse);
        await Advance(r, 58 * Minute);
        Assert.Equal("Running", await Choose(r, "尝一份谷物"));
        await Advance(r, 2 * Minute);
        Assert.NotEqual("Completed", r.Review.Stage);
        Assert.Equal(2, Item(r, "packet").Left);
        Assert.Contains("没有开放", (await r.Open()).Text);
        Assert.DoesNotContain("尝一份谷物", r.Desk.Choices);
        await Advance(r, 7 * Hour);
        Assert.Equal(2, Item(r, "packet").Left);
        await Complete(r, "尝一份谷物", 120 * Second);
        Assert.Equal(1, Item(r, "packet").Left);
    }

    /// <summary>同名设施可以位于不同地点。标识与地点决定实际扣减，不能按说法替换当前批次。</summary>
    /// <returns>同一句意向在不同位置落到不同物品和成分上。</returns>
    [Fact]
    public async Task SameWordsReferOnlyToTheLocalSupply()
    {
        var a = new Goods("one", "茶水台", "a", 2, 100, 50, Use: "接一杯茶喝", Seconds: 10, Portable: false);
        var b = a with { Id = "two", Site = "b", Water = 90, Seconds = 12 };
        await using var r = await Start(Map(b, a));
        await Complete(r, a.Use, 10 * Second);
        Assert.Equal(50, VitalsOf(r).State.IngestedWater);
        Assert.Equal(1, Item(r, "one").Left);
        Assert.Equal(2, Item(r, "two").Left);
        Assert.Equal("Accepted", await Choose(r, "乘车到屋内"));
        await Advance(r, 3 * Minute);
        await Complete(r, a.Use, 12 * Second);
        Assert.Equal(140, VitalsOf(r).State.IngestedWater);
        Assert.Equal(1, Item(r, "one").Left);
        Assert.Equal(1, Item(r, "two").Left);
    }

    /// <summary>不提供摄入成分的物品只能搬运，固定来源不能携带。</summary>
    [Fact]
    public void PhysicalCapabilitiesBoundThePort()
    {
        var w = new WorldPlugin(Map(new("x", "行囊", "a", 1, 200), Sample with { Portable = false }).World);
        Assert.Equal(["carry", "store"], w.Ports.Single(p => p.Topic == "item_x").Keys);
        Assert.Equal(["consume"], w.Ports.Single(p => p.Topic == "item_packet").Keys);
    }

    /// <summary>安装后修改输入数组不能把远端物品挪到身边。角色无审计、授予或写入权限。</summary>
    /// <returns>外部变更和无权命令都不影响快照。</returns>
    [Fact]
    public async Task ModelCannotForgeStateOrSeeAudit()
    {
        var config = Map(Sample);
        await using var r = await Start(config);
        config.World.Goods[0] = Sample with { Site = "b", Water = 3 };
        config.Links[0] = config.Links[0] with { Minutes = 100 };
        var initial = JsonSerializer.Serialize(Space(r));
        Assert.Equal(["lc.mind.observe"], r.Actor.Discover(Access.Query).Select(c => c.Name));
        Assert.Equal(["lc.dm.intend"], r.Actor.Discover(Access.Execute).Select(c => c.Name));
        Assert.NotEqual(CallStatus.Succeeded, r.Actor.Query(new("world.habitat")).Status);
        Assert.NotEqual(CallStatus.Succeeded, r.Actor.Query(new("body.physiology")).Status);
        Assert.NotEqual(CallStatus.Committed, (await r.Actor.ExecuteAsync(new("body.intake"),
            new { water = 400, energy = 0 })).Status);
        Assert.NotEqual(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("world.consume"),
            new { target = "packet", operationKey = 1L })).Status);
        Assert.Equal(initial, JsonSerializer.Serialize(Space(r)));
        await Complete(r, "尝一份谷物", 90 * Second);
        Assert.Equal(90, VitalsOf(r).State.IngestedWater);
    }

    /// <summary>同一逻辑时刻，远端与未发现物品变质都不能打断当前问题。眼前机会失效则必须拒绝旧回答。</summary>
    /// <param name="visible">是否在当事人的当前视野内。</param>
    /// <returns>比较同一轮在物理可达性不同时的存活和提交结果。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyVisibleChangesInvalidateTheWindow(bool visible)
    {
        var target = Sample with { LifeMinutes = 1, Site = visible ? "a" : "b" };
        var hidden = new Goods("hidden", "橱中干粮", "a", 1, 330, Energy: 100,
            Use: "吃点干粮", Hidden: true, LifeMinutes: 1);
        await using var r = await Start(Map(target, hidden));
        var initial = await r.Open();
        Assert.True(initial.Turn > 0);
        Assert.Equal(visible, r.Desk.Choices.Contains(target.Use));
        await r.At(r.App.Now.Ticks + Minute);
        Assert.Equal(2, Item(r, "packet").Lost);
        Assert.Equal(1, Item(r, "hidden").Lost);
        Assert.Equal(visible ? 0 : initial.Turn, r.Seen.Turn);
        Assert.Equal(visible ? CallStatus.Rejected : CallStatus.Committed,
            await r.Say(initial.Turn, visible ? target.Use : "仔细查看周围"));
        Assert.Equal(0, VitalsOf(r).State.IngestedWater);
    }

    /// <summary>容量上限按整批余量计算。使用一份后其余物品才装得下。</summary>
    /// <returns>没有假装少拿几份或无故复制的机会。</returns>
    [Fact]
    public async Task CarryPermissionTracksRemainingMass()
    {
        var config = Map(Sample);
        await using var r = await Start(config with { World = config.World with { BagGrams = 600 } });
        Assert.Contains("装不下", (await r.Open()).Text);
        Assert.DoesNotContain("带上谷物包", r.Desk.Choices);
        await Complete(r, "尝一份谷物", 90 * Second);
        await Complete(r, "带上谷物包", 30 * Second);
        Assert.Equal(600, Space(r).Grams);
        Assert.Equal(1, Item(r, "packet").Left);
        Assert.Equal(1, Item(r, "packet").Used);
    }

    /// <summary>对不明确、无限搬运或越界的初始条件在装配时拒绝。</summary>
    [Fact]
    public void RejectsInvalidDefinitions()
    {
        var config = Map(Sample);
        foreach (var bad in new[] { Sample with { Energy = 490 }, Sample with { LifeMinutes = -1 },
            Sample with { Grams = 0 }, Sample with { Hours = new(7, 12) },
            Sample with { Portable = false, Hours = new(6, 6) }, Sample with { RefillMinutes = 2 }, Sample with { Use = "行\n动" },
            Sample with { Use = "" }, Sample with { Site = "absent" }, Sample with { Id = "x:y" },
            Sample with { RefillMinutes = 10, Portable = false, LifeMinutes = 10 } })
            Assert.Throws<ArgumentException>(() => new WorldPlugin(Map(bad).World));
        Assert.Throws<ArgumentException>(() => new WorldPlugin(Map(Sample, Sample).World));
        Assert.Throws<ArgumentException>(() => new WorldPlugin(config.World with { BagGrams = -1 }));
        Assert.Throws<ArgumentException>(() => new WorldPlugin(config.World with { Dawn = 22, Dusk = 16 }));
        Assert.Throws<ArgumentException>(() => LifeAssembly.Build(environment: config with { StartHour = 24 }));
        Assert.Throws<ArgumentException>(() => LifeAssembly.Build(environment: config with
            { Links = [new("a", "unknown", "去别处", 2)] }));
    }
}
