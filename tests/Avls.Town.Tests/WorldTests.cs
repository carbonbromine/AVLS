// ============================================================================
// 模块分层：Test - 世界与交易（Avls.Town.Tests）
// 文件职责：覆盖隐蔽库存、发现失败、同刻争抢、购买原子性、个人记忆与异地实物的差异。
// ============================================================================

using Avls.LifeModel;
using Avls.WorldCore;

namespace Avls.Town.Tests;

/// <summary>通过真实角色入口交互，绝不直接设置世界状态。</summary>
public sealed class WorldTests
{
    internal static Scenario Meter(int chance, int stock = 1, int visibility = 10000, bool pair = false, bool works = true)
    {
        var scene = pair ? Scenario.Colleagues() : Scenario.Office();
        return scene with
        {
            District = new([new("meter", "耳温仪", Use.Measure, 2, 1800, stock, chance, works)], Visibility: visibility),
            People = scene.People.Select(p => p with { Packing = [], Water = 200, Growth = 0 }).ToArray()
        };
    }

    /// <summary>已知没有、未揭晓后落空和有物没看到都只能形成没有找到的体验。</summary>
    /// <param name="chance">柜中存在概率。</param>
    /// <param name="expected">是否确有隐藏物资。</param>
    [Theory]
    [InlineData(0, false)]
    [InlineData(10000, true)]
    public async Task SearchCostsTimeWithoutRevealingTruth(int chance, bool expected)
    {
        await using var town = await TownSession.StartAsync(Meter(chance, stock: 0, visibility: 0));
        Assert.Equal(!expected, town.World().Resolved);
        for (int n = 0; n < 3; n++) await town.Do(new("search", "meter", "cabinet"));
        Assert.Equal(Exercise.At(9, 15), town.Now);
        Assert.Equal(expected ? 1 : 0, town.World().Items.Count);
        Assert.True(town.World().Resolved);
        Assert.Equal(expected ? 1 : 0, town.Events.Count(e => e.Fact.Kind == "resolve"));
        Assert.Equal(3, town.Memories("lin").Count(m => m.Event == "miss"));
        Assert.Empty(town.Observe("lin")!.Scene.Items);
    }

    /// <summary>两人同刻发现同一件，只有一次拿取成功，后续搜寻不能重新生成。</summary>
    [Fact]
    public async Task OneCabinetOneItem()
    {
        await using var town = await TownSession.StartAsync(Meter(10000, 0, pair: true));
        await town.Do(new("search", "meter", "cabinet"));
        Assert.Empty(town.Observe("zhou")!.Scene.Items);
        await town.Do(new("search", "meter", "cabinet"), "zhou");
        string id = Assert.Single(town.Observe("lin")!.Scene.Items).Id;
        Assert.Equal(id, Assert.Single(town.Observe("zhou")!.Scene.Items).Id);
        foreach (var actor in new[] { "lin", "zhou" })
            Assert.True(await town.TryAsync(town.Observe(actor)!, new(new("take", id))));
        await town.RunUntilAsync(town.Now + TimeSpan.FromMinutes(1));
        var item = Assert.Single(town.World().Items);
        Assert.Equal("hand:lin", item.Container);
        Assert.Equal("public", item.Owner);
        Assert.Single(town.Events, e => e.Fact.Kind == "blocked");
        await town.Do(new("search", "meter", "cabinet"), "zhou");
        Assert.Empty(town.Observe("zhou")!.Scene.Items);
        await town.Do(new("put", id, "cabinet"));
        Assert.Equal(id, Assert.Single(town.Observe("zhou")!.Scene.Items).Id);
    }

    /// <summary>同一货架上的最后一件商品只能交付并扣款一次。</summary>
    [Fact]
    public async Task RaceForLastProduct()
    {
        var scene = Meter(0, pair: true);
        scene = scene with { People = scene.People.Select(p => p with { Place = "shop" }).ToArray() };
        await using var town = await TownSession.StartAsync(scene);
        foreach (var actor in new[] { "lin", "zhou" })
            Assert.True(await town.TryAsync(town.Observe(actor)!, new(new("buy", "meter"))));
        await town.RunUntilAsync(Exercise.At(9, 3));
        var ledger = town.Accounts();
        var t = Assert.Single(ledger.Recent);
        Assert.Equal(1800, t.Cents);
        Assert.Equal(t.Subject, Assert.Single(town.World().Items).Id);
        Assert.Equal("lin", t.From);
        Assert.Equal(scene.People[1].Cash, ledger.Accounts.Single(a => a.Name == "zhou").Cents);
        Assert.Equal(scene.Payroll + scene.People.Sum(p => p.Cash), ledger.Accounts.Sum(a => a.Cents));
        Assert.Single(town.Memories("zhou"), m => m.Event == "unavailable");
    }

    /// <summary>结账失败也有时间成本，但双方账户和商品位置不能改变。</summary>
    /// <param name="cash">初始资金。</param>
    /// <param name="size">初始格数。</param>
    /// <param name="eventName">能亲历的失败原因。</param>
    [Theory]
    [InlineData(1799, 1, "short")]
    [InlineData(1800, 0, "full")]
    public async Task NoPartialPurchase(int cash, int size, string eventName)
    {
        await using var town = await TownSession.StartAsync(Meter(0).Change(p => p with
            { Cash = cash, BagSize = size, Place = "shop" }));
        await town.Do(new("buy", "meter"));
        Assert.Empty(town.Accounts().Recent);
        Assert.Equal("shelf", Assert.Single(town.World().Items).Container);
        Assert.Contains(town.Memories("lin"), m => m.Event == eventName);
        Assert.Equal(Exercise.At(9, 3), town.Now);
    }

    /// <summary>设备从商店到背包、手、家中药箱；次日人在办公室仍可回忆但无法远程使用。</summary>
    [Fact]
    public async Task SameItemNextDay()
    {
        await using var town = await TownSession.StartAsync(Meter(0));
        string id = Assert.Single(town.World().Items).Id;
        await town.Do(new("move", "shop"));
        await town.Do(new("buy", "meter"));
        Assert.Equal("bag:lin", Assert.Single(town.World().Items).Container);
        Assert.False(await town.TryAsync(town.Observe("lin")!, new(new("use", id))));
        await town.Do(new("take", id));
        await town.Do(new("use", id));
        await town.Do(new("move", "home"));
        await town.Do(new("put", id, "box"));
        await town.RunUntilAsync(TimeSpan.FromHours(32));
        await town.Do(new("move", "office"));
        Assert.Contains(town.Observe("lin")!.Memories, m => m.Event == "stored");
        Assert.Equal("box:lin", Assert.Single(town.World().Items).Container);
        Assert.False(await town.TryAsync(town.Observe("lin")!, new(new("take", id))));
        Assert.False(await town.TryAsync(town.Observe("lin")!, new(new("use", id))));
        await town.Do(new("move", "home"));
        await town.Do(new("take", id));
        await town.Do(new("use", id));
        Assert.Equal(2, town.Events.Count(e => e.Fact.Kind == "reading" && e.Fact.Detail.Contains(id)));
        var last = town.Events.Last(e => e.Fact.Kind == "reading");
        var chain = town.Explain(last.Id);
        var item = Assert.Single(town.World().Items);
        Assert.Contains(item.LastMove, last.Fact.Parents);
        var take = Assert.Single(chain, e => e.Id == item.LastMove);
        Assert.Contains(Assert.Single(chain, e => e.Fact.Kind == "stored").Id, take.Fact.Parents);
        Assert.Single(chain, e => e.Fact.Kind == "purchase");
        Assert.Single(chain, e => e.Fact.Kind == "transfer");
        Assert.Equal(1, town.Accounts().Count);
        Assert.Equal("lin", Assert.Single(town.World().Items).Owner);
    }

    /// <summary>同一用途的两种物品分别搜寻未果，不能合成对某一种物品的重复失败印象。</summary>
    [Fact]
    public async Task AReflectionNeedsTwoMatchingSearches()
    {
        var scene = Meter(0);
        var district = new District([scene.District.Catalog[0], new("backup", "备用测量仪", Use.Measure, 2)]);
        await using var town = await TownSession.StartAsync(scene with { District = district });
        await town.Do(new("search", "meter", "cabinet"));
        await town.Do(new("search", "backup", "cabinet"));
        Assert.DoesNotContain(town.Memories("lin"), m => m.Event == "scarce");
        await town.Do(new("search", "meter", "cabinet"));
        var memories = town.Memories("lin");
        var scarce = Assert.Single(memories, m => m.Event == "scarce");
        Assert.Equal("meter", scarce.Reference);
        Assert.Equal(2, scarce.Sources.Length);
        Assert.All(scarce.Sources, id => Assert.Equal("meter", memories.Single(m => m.Id == id).Reference));
    }

    /// <summary>两个地点各自检索，家里的失败与反思不能封死办公室的同类搜索。</summary>
    [Fact]
    public async Task AFailedSearchStaysLocal()
    {
        var scene = Meter(10000, 0).Change(p => p with { Place = "home", Growth = 60 });
        await using var town = await TownSession.StartAsync(scene);
        await town.Do(new("search", "meter", "box"));
        await town.Do(new("search", "meter", "box"));
        var impression = Assert.Single(town.Memories("lin"), m => m.Event == "scarce");
        Assert.Equal("box", impression.Where);
        Assert.Contains("药箱", impression.Text);
        await town.Do(new("move", "office"));
        await town.RunUntilAsync(Exercise.At(9, 56));
        var choice = Decisions.Planner.Rank(town.Observe("lin")!)[0].First.Act;
        Assert.Equal(new Act("search", "meter", "cabinet"), choice);
        await town.Do(choice);
        Assert.Contains(town.Memories("lin"), m => m.Event == "found" && m.Where == "cabinet");
    }

    /// <summary>借方背包满了也不能把愿意出借的同伴记成拒绝，更不能偷偷改变信任或所有权。</summary>
    [Fact]
    public async Task FailedHandoffIsNotARefusal()
    {
        var scene = Scenario.Colleagues().Change(p => p with { BagSize = 1 });
        await using var town = await TownSession.StartAsync(scene);
        var trust = town.Personality("lin").Trust;
        await town.Do(new("ask", "thermometer", "zhou"));
        await town.Do(new("lend", "own-zhou-0", "lin"), "zhou");
        Assert.Empty(town.World().Requests);
        Assert.Equal("bag:zhou", Assert.Single(town.World().Items, i => i.Id == "own-zhou-0").Container);
        Assert.Equal(trust, town.Personality("lin").Trust);
        Assert.Contains(town.Memories("lin"), m => m.Event == "handoff");
        Assert.DoesNotContain(town.Memories("lin"), m => m.Event is "refused" or "borrow");
        Assert.DoesNotContain(Decisions.Planner.Rank(town.Observe("lin")!), p => p.Purpose == "wait");
    }

    /// <summary>交付在十五分钟期限右端点完成时已经超时。预约消耗时间但不能交付实物。</summary>
    [Fact]
    public async Task HandoffExactlyAtExpiryIsTooLate()
    {
        await using var town = await TownSession.StartAsync(Scenario.Colleagues());
        await town.Do(new("ask", "thermometer", "zhou"));
        await town.RunUntilAsync(Exercise.At(9, 16));
        await town.Do(new("lend", "own-zhou-0", "lin"), "zhou");
        Assert.Equal(Exercise.At(9, 17), town.Now);
        Assert.Empty(town.World().Requests);
        Assert.Single(town.Events, e => e.Fact.Kind == "expired");
        Assert.Equal("bag:zhou", Assert.Single(town.World().Items, i => i.Owner == "zhou").Container);
        Assert.DoesNotContain(town.Memories("lin"), m => m.Event is "refused" or "borrow");
        Assert.Contains(town.Memories("lin"), m => m.Event == "timeout");
    }

    /// <summary>已知的故障只对亲自试过的实例有效，备用设备要独立取用后才能得到读数。</summary>
    [Fact]
    public async Task BrokenDeviceDoesNotPoisonItsReplacement()
    {
        var scene = Meter(0, 0, works: false).Change(p => p with
            { Packing = ["meter", "backup"], Growth = 60 });
        var district = new District([scene.District.Catalog[0], new("backup", "备用测量仪", Use.Measure, 2)]);
        await using var town = await TownSession.StartAsync(scene with { District = district });
        await town.RunUntilAsync(Exercise.At(10, 0));
        await town.Do(new("take", "own-lin-0"));
        await town.Do(new("use", "own-lin-0"));
        var plan = Decisions.Planner.Rank(town.Observe("lin")!)[0];
        Assert.Equal(new Act("swap", "own-lin-1", "own-lin-0"), plan.First.Act);
        await town.Do(plan.First.Act);
        await town.Do(new("use", "own-lin-1"));
        var memory = town.Memories("lin");
        Assert.Equal("own-lin-0", Assert.Single(memory, m => m.Event == "broken").Reference);
        Assert.Equal("own-lin-1", Assert.Single(memory, m => m.Event == "reading").Reference);
    }
}
