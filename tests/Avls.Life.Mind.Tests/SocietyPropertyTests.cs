// ============================================================================
// 模块分层：Tests - Avls.Life.Mind.Tests
// 文件职责：核对期初产权、工具和背包来源，买方可用见过的货名求购，不能借此读取他人库存。
// ============================================================================

using Avls.Life.Commerce;
using Avls.Life.World;
using Avls.MindLab;
using static Avls.Life.Mind.Tests.CommunityRig;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.SocietyRig;

namespace Avls.Life.Mind.Tests;

/// <summary>改变同一件物品的初始所有人，对方事先能看到的求购机会相同，实际交割条件不同。</summary>
public sealed class SocietyPropertyTests
{
    private static Community Market(int owner = 0)
    {
        var tool = Drink() with { Name = "量尺", Tool = "测量尺", Water = 0, Energy = 0, Use = "" };
        var seed = Village(3, [tool], []) with
        {
            Jobs = [new Job("measure", "测量", "量距", 0, 2, 3, 780, RequiredTool: "测量尺")]
        };
        seed.People[owner] = seed.People[owner] with { OpeningBag = [new("bottle", 1)] };
        return seed;
    }

    /// <summary>已开工者仍能履行不损害工作条件的承诺。只有最后一件在用工具受保护。</summary>
    [Theory]
    [InlineData(1, "Unsettled")]
    [InlineData(2, "Traded")]
    public async Task OnlyTheLastToolBeingUsedIsReserved(int count, string terminal)
    {
        var seed = Market();
        seed.Environment.World.Goods[0] = seed.Environment.World.Goods[0] with { Count = count };
        seed.People[0] = seed.People[0] with { OpeningBag = [new("bottle", count)] };
        await using var app = await OpenWorld(seed);
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        await Meet(app);
        await Act(a, "向于二报价卖一份量尺", 6, "2.00");
        Assert.Equal("Running", await StartAction(a, "做一份测量"));
        Assert.Equal("Running", await StartAction(b, "向林一买量尺付2.00元"));
        await Pass(app, 6 * Second);
        Assert.Equal(terminal, Audit(app).Recent[^1].Kind);
        Assert.Equal(240, Space(a).Grams);
        Assert.Equal(240 * (count - 1), Space(b).Grams);
        await Pass(app, 180 * Second);
        Assert.Equal(780, Assert.Single(Funds(a).Recent).Fen);
        Assert.Equal(1180 + 200 * (count - 1), Funds(a).Balance);
    }

    /// <summary>同一批量尺没有再造一件。买方先开价，卖家改价，买方认可后工作条件才发生变化。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuyerMayInitiateWithoutReadingAnotherBag(bool reverse)
    {
        await using var app = await OpenWorld(Market(), reverse);
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        Assert.Equal(0, Square(app).Supplies[0].Left);
        Assert.Equal(1, Square(app).Supplies[0].Taken);
        Assert.Equal(240, Space(a).Grams);
        Assert.Equal(0, Funds(a).Market!.Spent);
        await Meet(app);
        await Act(b, "向林一报价求购一份量尺", 6, "2.00");
        var t = Audit(app).Pairs[0].Offer!;
        Assert.Equal("b", t.Author);
        Assert.Equal("a", t.First);
        Assert.Equal(0, Space(b).Grams);
        await Act(a, "向于二还价卖量尺", 6, "2.55");
        Assert.Equal(0, Space(b).Grams);
        await Act(b, "向林一买量尺付2.55元", 6);
        Assert.Equal(145, Funds(b).Balance);
        Assert.Equal(655, Funds(a).Balance);
        Assert.Equal(0, Space(a).Grams);
        Assert.Equal(240, Space(b).Grams);
        Assert.Equal(1, Square(app).Supplies[0].Taken);
        await Act(b, "做一份测量", 180);
        Assert.Equal(925, Funds(b).Balance);
        Assert.Equal(780, Assert.Single(Funds(b).Recent).Fen);
        Assert.Equal(255, Funds(b).Peers!.Paid);
        Assert.Equal(4220, Firm(app).Cash);
    }

    /// <summary>由第三个人持有时买方仍能询价，收件人不能承诺卖掉第三人的东西。</summary>
    [Fact]
    public async Task InquiringDoesNotRevealWhoHasIt()
    {
        await using var app = await OpenWorld(Market(2));
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        await Meet(app);
        await Act(b, "向林一报价求购一份量尺", 6, "2.00");
        var seen = await Find(a, "谢绝于二的提案");
        Assert.DoesNotContain("卖给于二量尺收2.00元", a.Desk.Choices);
        Assert.DoesNotContain("周三", seen.Text);
        await Act(a, "谢绝于二的提案", 6);
        Assert.Null(Audit(app).Pairs[0].Offer);
        Assert.Equal(240, Space(AtHome(app, "c")).Grams);
        Assert.Equal(400, Funds(a).Balance);
        Assert.Equal(400, Funds(b).Balance);
    }

    /// <summary>分配超过原批次、持有人容量或所有权范围必须在启动前拒绝。</summary>
    [Fact]
    public void NoManufacturedInitialPossessions()
    {
        var excessive = Market();
        excessive.People[0] = excessive.People[0] with { OpeningFen = long.MaxValue - 5000 };
        Assert.Throws<ArgumentException>(() => LifeAssembly.BuildCommunity(excessive));
        var duplicate = Market();
        duplicate.People[1] = duplicate.People[1] with { OpeningBag = [new("bottle", 1)] };
        Assert.Throws<ArgumentException>(() => LifeAssembly.BuildCommunity(duplicate));
        var heavy = Market();
        heavy.People[0] = heavy.People[0] with { BagGrams = 239 };
        Assert.Throws<ArgumentException>(() => LifeAssembly.BuildCommunity(heavy));
        var shared = Village(goods: [SharedSupplyTests.Water()]);
        shared.People[0] = shared.People[0] with { OpeningBag = [new("tap", 1)] };
        Assert.Throws<ArgumentException>(() => LifeAssembly.BuildCommunity(shared));
    }
}
