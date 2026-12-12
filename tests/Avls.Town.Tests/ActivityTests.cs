// ============================================================================
// 模块分层：Test - 共享街区的活动（Avls.Town.Tests）
// 文件职责：验证出发的即时效果、占用、同刻交互、物件换拿、消耗与跨日创作，所有操作都通过人物入口。
// ============================================================================

using Avls.Decisions;
using Avls.LifeModel;
using Avls.WorldCore;

namespace Avls.Town.Tests;

/// <summary>不用领域内部对象写入状态，通过可见机会和独立审计检查活动之间的关联。</summary>
public sealed class ActivityTests
{
    /// <summary>原地的同伴立即失去现场交互机会。已经发起的请求同样要在完成时检查距离。</summary>
    [Fact]
    public async Task NoFaceToFaceWhileOnTheRoad()
    {
        await using var town = await TownSession.StartAsync(Scenario.Colleagues());
        var first = town.Observe("lin")!;
        Assert.True(await town.TryAsync(first, new(new("ask", "thermometer", "zhou"))));
        Assert.True(await town.TryAsync(town.Observe("zhou")!, new(new("move", "shop"))));
        var traveling = town.World().People.Single(p => p.Actor == "zhou");
        Assert.Equal("road", traveling.Place);
        Assert.Equal("shop", traveling.Destination);
        Assert.Null(town.Observe("zhou"));
        await town.RunUntilAsync(Exercise.At(9, 2));
        var lin = town.Observe("lin")!;
        Assert.Empty(lin.Scene.Peers);
        Assert.DoesNotContain(lin.Offers, o => o.Act.Verb == "ask");
        Assert.Empty(town.World().Requests);
        Assert.DoesNotContain(town.Memories("zhou"), m => m.Event == "request");
        Assert.Contains(town.Memories("lin"), m => m.Event == "unavailable");
        await town.RunUntilAsync(Exercise.At(9, 7));
        Assert.Equal("shop", town.Observe("zhou")!.Scene.Place);
        long id = Assert.Single(town.Events, e => e.Fact.Kind == "arrive").Id;
        Assert.Equal(["decision", "depart", "arrive"], town.Explain(id).Select(e => e.Fact.Kind).ToArray());
        Assert.All(town.Frames, f => Assert.Equal("decision", town.Events[(int)f.EntryId - 1].Fact.Kind));
    }

    /// <summary>背包满而手上拿着书时，可以从包里换拿已有的水，不重新花钱购买。</summary>
    [Fact]
    public async Task FullBagCanExchangeItsOnlySlot()
    {
        var scene = Scenario.Office().Change(p => p with
            { Place = "shop", Packing = ["book"], BagSize = 1, Growth = 0, Water = 4 });
        await using var town = await TownSession.StartAsync(scene);
        await town.Do(new("take", "own-lin-0"));
        await town.Do(new("buy", "bottle"));
        var view = town.Observe("lin")!;
        var choice = Planner.Rank(view)[0].First.Act;
        Assert.Equal(new Act("swap", "stock-bottle-1", "own-lin-0"), choice);
        await town.Do(choice);
        await town.Do(new("use", choice.Target));
        Assert.Single(town.Accounts().Recent);
        Assert.Empty(town.Observe("lin")!.Needs);
        Assert.Contains(town.World().Items, i => i is { Kind: "book", Container: "bag:lin" });
        Assert.Contains(town.World().Items, i => i is { Id: "stock-bottle-1", Container: "spent" });
    }

    /// <summary>仅靠配置可以增加公共饮品。用掉的那一件不会在下次寻找时重新出现。</summary>
    [Fact]
    public async Task PublicConsumableHasOnlyOneUse()
    {
        var scene = WorldTests.Meter(0);
        var tea = new ItemType("tea", "罐装茶", Use.Hydrate, 3, CabinetChance: 10000);
        await using var town = await TownSession.StartAsync(scene with { District = new([tea], Visibility: 10000) });
        await town.Do(new("search", "tea", "cabinet"));
        await town.Do(new("take", "shared-tea"));
        await town.Do(new("use", "shared-tea"));
        await town.Do(new("search", "tea", "cabinet"));
        Assert.Equal("spent", Assert.Single(town.World().Items).Container);
        Assert.Single(town.Memories("lin"), m => m.Event == "drink");
        Assert.Single(town.Memories("lin"), m => m.Event == "miss");
        Assert.False(await town.TryAsync(town.Observe("lin")!, new(new("use", "shared-tea"))));
    }

    /// <summary>两个人面对同一处公园。未整理的素材可以过夜，下一天在家办完才能变成独立的一页。</summary>
    [Fact]
    public async Task DraftSurvivesTheNight()
    {
        var scene = Scenario.Colleagues();
        scene = scene with { People = scene.People.Select(p => p with
            { Place = "park", Growth = 0, Water = 100, Debt = 0 }).ToArray() };
        await using var town = await TownSession.StartAsync(scene);
        foreach (string actor in new[] { "lin", "zhou" })
            Assert.True(await town.TryAsync(town.Observe(actor)!, new(new("watch"))));
        await town.RunUntilAsync(Exercise.At(9, 40));
        var lin = town.Notebook("lin");
        Assert.NotEmpty(lin.Draft);
        Assert.Equal(town.Notebook("zhou").Draft, lin.Draft);
        Assert.Equal(0, lin.Pages);
        Assert.DoesNotContain(town.Observe("lin")!.Offers, o => o.Act.Verb is "write" or "watch");
        await town.Do(new("move", "home"));
        await town.RunUntilAsync(TimeSpan.FromHours(32));
        await town.Do(new("write"));
        var book = town.Notebook("lin");
        Assert.Equal(lin.Draft, Assert.Single(book.Species));
        Assert.Empty(book.Draft);
        Assert.Equal(0, book.Source);
        Assert.Equal(1, book.Pages);
        Assert.Contains(lin.Source, Assert.Single(town.Events, e => e.Fact.Kind == "page").Fact.Parents);
        Assert.False(await town.TryAsync(town.Observe("lin")!, new(new("write"))));
        Assert.Equal(0, town.Notebook("zhou").Pages);
    }
}
