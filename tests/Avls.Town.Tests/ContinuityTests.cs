// ============================================================================
// 模块分层：Test - 跨日记忆与共同经历（Avls.Town.Tests）
// 文件职责：验证真实到店才得知售罄，重复失败保留地点，电子图卡的素材、跨日创作和同伴感知可追溯。
// ============================================================================

using Avls.Decisions;
using Avls.LifeModel;
using Avls.WorldCore;

namespace Avls.Town.Tests;

/// <summary>不得用全知视角替代人物的跨日记忆，也不能把他人的经历写成自己的经历。</summary>
public sealed class ContinuityTests
{
    /// <summary>故意让两个居民同刻说同一句话。记忆证据按持有人和个人编号定位，不能拿文字或时刻猜。</summary>
    [Fact]
    public async Task MemoryOriginsSurviveForgettingWithoutCrossingPeople()
    {
        var setup = Scenario.Colleagues().Change(p => p with { History = [] });
        await using var town = await TownSession.StartAsync(setup);
        const string guess = "也许柜子里真有一本书。";
        foreach (string who in new[] { "lin", "zhou" })
            Assert.True(await town.TryAsync(town.Observe(who)!, new(new("wait"), guess)));
        await town.RunUntilAsync(Exercise.At(9, 5));
        var events = town.Events;
        foreach (string who in new[] { "lin", "zhou" })
        {
            var belief = Assert.Single(events, e => e.Fact.Actor == who && e.Fact.Kind == "belief");
            Assert.Equal(belief.Id, town.MemoryOrigin(who, 1));
            Assert.Equal(guess, belief.Fact.Detail);
            var episode = Assert.Single(events, e => e.Fact.Actor == who && e.Fact.Kind == "perceived");
            Assert.Equal(episode.Id, town.MemoryOrigin(who, 2));
            Assert.Null(town.MemoryOrigin(who, 3));
        }
        Assert.NotEqual(town.MemoryOrigin("lin", 1), town.MemoryOrigin("zhou", 1));
        for (int i = 0; i < 45; ++i) await town.Do(new("wait"), belief: "再等等吧。");
        Assert.DoesNotContain(town.Memories("lin"), m => m.Id is 1 or 2);
        Assert.False(town.World().Resolved);
        await using var replay = await town.Record().ReplayAsync();
        Assert.Equal(town.MemoryOrigin("lin", 2), replay.MemoryOrigin("lin", 2));
        Assert.Equal(town.MemoryOrigin("zhou", 1), replay.MemoryOrigin("zhou", 1));
    }

    /// <summary>当事人只能引用两条本地经历。回放的审计视角可以继续找到真正的核对和原始录入。</summary>
    [Fact]
    public async Task ReflectionCanBeInspectedBackToTwoRealChecks()
    {
        await using var town = await TownSession.StartAsync(Scenario.Office());
        Assert.Null(town.MemoryOrigin("lin", 1)); // 角色前情
        await town.Do(new("work"));
        await town.RunUntilAsync(Exercise.At(9, 54));
        var view = Assert.IsType<Perspective>(town.Observe("lin"));
        var reflection = Assert.Single(view.Memories, m => m.Event == "accuracy");
        Assert.Null(town.MemoryOrigin("lin", reflection.Id));
        Assert.Equal(2, reflection.Sources.Length);
        var events = town.Events;
        foreach (long local in reflection.Sources)
        {
            long id = Assert.IsType<long>(town.MemoryOrigin("lin", local));
            var perceived = events[(int)id - 1];
            Assert.Equal(local, perceived.MemoryId);
            Assert.Equal("perceived", perceived.Fact.Kind);
            long check = Assert.Single(perceived.Fact.Parents);
            Assert.Equal("detected", events[(int)check - 1].Fact.Kind);
            Assert.Contains(town.Explain(check), e => e.Source == "work" && e.Fact.Kind == "error");
        }
        Assert.DoesNotContain("memoryId", PromptComposer.Compose(view).User);
        Assert.DoesNotContain("origins", PromptComposer.Compose(view).User);
    }

    /// <summary>同伴买走最后一件。本人到达后才能获知用途缺货，如果还有可用替代品就不能宣布整类售罄。</summary>
    /// <param name="alternative">是否存在同用途的另一件商品。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAnEyewitnessKnowsTheShelfIsEmpty(bool alternative)
    {
        var setup = WorldTests.Meter(0, pair: true);
        var items = setup.District.Catalog.ToList();
        if (alternative) items.Add(new ItemType("second", "备用仪表", Use.Measure, 2, 1200, 1));
        var scene = setup with
        {
            People = [setup.People[0] with { Growth = 60 }, setup.People[1] with { Place = "shop" }],
            District = setup.District with { Catalog = items.ToArray() }
        };
        await using var town = await TownSession.StartAsync(scene);
        await town.Do(new("buy", "meter"), "zhou");
        await town.Do(new("take", "stock-meter-1"), "zhou");
        Assert.DoesNotContain(town.Memories("lin"), m => m.Event == "soldout");
        await town.Do(new("move", "shop"));
        Assert.Equal(!alternative, town.Memories("lin").Any(m => m.Event == "soldout"));
        if (!alternative)
        {
            long shelf = Assert.Single(town.Events, e => e.Fact.Kind == "shelf").Id;
            var proof = town.Explain(shelf);
            Assert.Contains(proof, e => e.Fact.Kind == "purchase");
            Assert.DoesNotContain(proof, e => e.Fact.Kind == "take");
            Assert.DoesNotContain("zhou", PromptComposer.Compose(town.Observe("lin")!).User);
        }
        await town.Do(new("move", "home"));
        // 已经超过到店冷却期，仍然需要回忆中的独立缺货线索才能降低再次前往的意愿。
        await town.RunUntilAsync(Exercise.At(14, 0));
        var routes = Planner.Rank(town.Observe("lin")!);
        Assert.Equal(alternative, routes.Any(p => p.Purpose == "measure" && p.First.Act == new Act("move", "shop")));
    }

    /// <summary>大量普通事件挤出短期记忆后，仍能引用之前在相同位置的第一次搜索。</summary>
    [Fact]
    public async Task FailedSearchCanBecomeACrossDayImpression()
    {
        await using var town = await TownSession.StartAsync(WorldTests.Meter(0, 0));
        await town.Do(new("search", "meter", "cabinet"));
        long first = Assert.Single(town.Memories("lin"), m => m.Event == "miss").Id;
        for (int i = 0; i < 42; i++) await town.Do(new("wait"));
        await town.RunUntilAsync(TimeSpan.FromHours(33));
        await town.Do(new("search", "meter", "cabinet"));
        var seen = town.Observe("lin")!;
        var reflection = Assert.Single(seen.Memories, m => m.Event == "scarce");
        Assert.Contains(first, reflection.Sources);
        Assert.Equal("cabinet", reflection.Where);
        Assert.InRange(town.Memories("lin").Length, 1, 40);
    }

    /// <summary>书主离开后才能读完。过夜再相遇时，借阅者记得归还，原主也能形成有凭据的印象。</summary>
    [Fact]
    public async Task BorrowedBookComesBackAtTheNextMeeting()
    {
        var basis = Scenario.Colleagues();
        var scene = basis with { StartMinute = 1110, People = basis.People.Select(p => p with
            { Growth = 0, Packing = p.Id == "lin" ? ["book"] : [], Water = 2400, Drowsiness = 2400, Hunger = 2400 }).ToArray() };
        await using var town = await TownSession.StartAsync(scene);
        await town.Do(new("ask", "book", "lin"), "zhou");
        await town.Do(new("lend", "own-lin-0", "zhou"));
        Assert.DoesNotContain(Planner.Rank(town.Observe("lin")!), p => p.First.Act == new Act("ask", "book", "zhou"));
        Assert.DoesNotContain(Planner.Rank(town.Observe("zhou")!), p => p.First.Act.Verb == "return");
        await town.Do(new("move", "home"));
        await town.Do(new("take", "own-lin-0"), "zhou");
        await town.Do(new("use", "own-lin-0"), "zhou");
        await town.Do(new("put", "own-lin-0", "bag"), "zhou");
        Assert.DoesNotContain(town.Observe("zhou")!.Offers, o => o.Act.Verb == "return");
        for (int n = 0; n < 42; ++n) await town.Do(new("wait"));
        await town.RunUntilAsync(TimeSpan.FromHours(33));
        await town.Do(new("move", "office"));
        var back = Planner.Rank(town.Observe("zhou")!)[0].First.Act;
        Assert.Equal(new Act("return", "own-lin-0", "lin"), back);
        await town.Do(back, "zhou");
        var memories = town.Memories("lin");
        var impression = Assert.Single(memories, m => m.Event == "reliable");
        Assert.Equal(["loan", "received"], impression.Sources.Select(id => memories.Single(m => m.Id == id).Event));
        Assert.Equal("bag:lin", Assert.Single(town.World().Items, i => i.Id == "own-lin-0").Container);
    }

    /// <summary>尚未见到物主时，想还书不等于反复收书。取出后应能使用它，不应在取放之间循环。</summary>
    [Fact]
    public async Task NoEndlessPackingWhileOwnerIsAway()
    {
        var basis = Scenario.Colleagues();
        var scene = basis with { StartMinute = 1080, People = basis.People.Select(p => p with
            { Growth = 0, Packing = p.Id == "lin" ? ["book"] : [], Water = 480, Drowsiness = 480, Hunger = 480 }).ToArray() };
        await using var town = await TownSession.StartAsync(scene);
        await town.Do(new("ask", "book", "lin"), "zhou");
        await town.Do(new("lend", "own-lin-0", "zhou"));
        await town.Do(new("move", "home"));
        await town.RunUntilAsync(Exercise.At(19, 10));
        var take = Planner.Rank(town.Observe("zhou")!)[0].First.Act;
        Assert.Equal(new Act("take", "own-lin-0"), take);
        await town.Do(take, "zhou");
        Assert.Equal(new Act("use", "own-lin-0"), Planner.Rank(town.Observe("zhou")!)[0].First.Act);
    }

    /// <summary>跨过夜晚再上色。展示取决于两人结束时是否在场，不替接收者制造辨认或创作经历。</summary>
    /// <param name="leaves">开始展示后同伴是否离开。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RealPageToDrawingToSharedCard(bool leaves)
    {
        var basis = Scenario.Colleagues();
        var scene = basis with { People = basis.People.Select(p => p with
            { Place = "park", Growth = 0, Water = 2400, Hunger = 2400, Drowsiness = 2400, Debt = 0 }).ToArray() };
        await using var morning = await TownSession.StartAsync(scene);
        Assert.False(await morning.TryAsync(morning.Observe("lin")!, new(new("paint"))));
        await morning.Do(new("watch"));
        await morning.Do(new("move", "home"));
        await morning.Do(new("write"));
        await morning.Do(new("sketch"));
        var draft = morning.Album("lin");
        Assert.True(draft.Outline > 0 && draft.Page > 0);
        Assert.Equal(0, draft.Cards);

        await using var town = await morning.Record().ReplayAsync();
        await town.RunUntilAsync(TimeSpan.FromHours(32));
        Assert.Equal(draft, town.Album("lin"));
        await town.Do(new("paint"));
        var finished = town.Album("lin");
        Assert.Equal(1, finished.Cards);
        Assert.Equal(draft.Subject, finished.Latest);
        Assert.DoesNotContain(town.Observe("lin")!.Offers, o => o.Act.Verb == "show");
        await town.Do(new("move", "park"));
        Assert.True(await town.TryAsync(town.Observe("lin")!, new(new("show", "zhou"))));
        if (leaves) Assert.True(await town.TryAsync(town.Observe("zhou")!, new(new("move", "office"))));
        await town.RunUntilAsync(town.Now + TimeSpan.FromMinutes(3));
        Assert.Equal(!leaves, town.Album("lin").Shared);
        Assert.Equal(1, town.Album("lin").Cards);
        Assert.Equal(0, town.Notebook("zhou").Pages);
        Assert.Equal(0, town.Album("zhou").Cards);
        Assert.DoesNotContain(town.Memories("zhou"), m => m.Event == "sighting");
        Assert.Equal(!leaves, town.Memories("zhou").Any(m => m.Event == "viewcard"));
        if (!leaves)
        {
            var proof = town.Explain(Assert.Single(town.Events, e => e.Fact.Kind == "show").Id);
            foreach (string kind in new[] { "watch", "page", "sketch", "card" })
                Assert.Contains(proof, e => e.Fact.Kind == kind);
            Assert.DoesNotContain(town.Observe("lin")!.Offers, o => o.Act.Verb == "show");
        }
    }
}
