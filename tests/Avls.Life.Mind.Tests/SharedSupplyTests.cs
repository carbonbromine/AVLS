// ============================================================================
// 模块分层：Tests - Avls.Life.Mind.Tests
// 文件职责：检查最后一份、真实付款和只作用于得主身体的物资效果。
// ============================================================================

using Avls.Framework;
using Avls.Life.World;
using static Avls.Life.Mind.Tests.CommunityRig;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.RosterRig;

namespace Avls.Life.Mind.Tests;

/// <summary>两人看到同一公共来源，只有实际取得的一方能够得到效果。</summary>
public sealed class SharedSupplyTests
{
    internal static Goods Water(int count = 1) =>
        new("tap", "井水", "a", count, 200, 190, Use: "接一杯水喝", Seconds: 45, Portable: false);

    /// <summary>同批饮水只实际摄入一份。补给一次，下一次竞争的顺位前移。</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task WaterRefillsOnce(bool reverse, int offset)
    {
        var water = Water() with { RefillMinutes = 2 };
        await using var app = await OpenWorld(Seed([water], order: offset), reverse);
        var first = new Rig(app, offset == 0 ? "a." : "b.");
        var next = new Rig(app, offset == 0 ? "b." : "a.");
        await Compete(app, water.Use, "b", "a");
        await Pass(app, 1);
        Assert.Equal(1, Square(app).Supplies[0].Left);
        Assert.Single(Square(app).People, p => p.Claim.Phase == "Denied");
        await Pass(app, 45 * Second - 1);
        Assert.Equal(0, Square(app).Supplies[0].Left);
        Assert.Equal(1, Square(app).Supplies[0].Taken);
        Assert.Equal(1, Item(first, water.Id).Used);
        Assert.Equal(0, Item(next, water.Id).Used);
        Assert.Equal(190, VitalsOf(first).State.IngestedWater);
        Assert.Equal(0, VitalsOf(next).State.IngestedWater);
        await Pass(app, 75 * Second);
        Assert.Equal(1, Square(app).Supplies[0].Left);
        Assert.Equal(1, Square(app).Supplies[0].Added);
        await Compete(app, water.Use, "a", "b");
        await Pass(app, 45 * Second);
        Assert.Equal(2, Square(app).Supplies[0].Taken);
        Assert.Equal(1, Item(first, water.Id).Used);
        Assert.Equal(1, Item(next, water.Id).Used);
        Assert.Equal(0, Money(first).Market!.Spent);
    }

    /// <summary>反复见面的一组人同刻申请一份补给。轮候绕过不在场的申请，补一次只能再用一次。</summary>
    /// <param name="reverse">交换装配次序。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScarceWaterRotatesAcrossSuccessiveGroups(bool reverse)
    {
        var source = Water() with { Water = 20, Seconds = 10, RefillMinutes = 1 };
        var members = new[] { Person("d"), Person("a"), Person("c"), Person("b") };
        await using var app = await OpenWorld(Seed([source], order: 3, people: members), reverse);
        string[][] rounds = [["c", "d", "b", "a"], ["b", "c"], ["a"], ["d", "c", "b"], ["d", "c", "b", "a"]];
        string[] expected = ["d", "b", "a", "c", "d"];
        var actual = new Dictionary<string, int>();
        for (int i = 0; i < rounds.Length; i++)
        {
            await Compete(app, source.Use, rounds[i]);
            await Pass(app, 10 * Second);
            var square = Square(app);
            var won = Assert.Single(square.People, p => p.Claim.Phase == "Taken" && p.Claim.Changed == app.Now.Ticks);
            Assert.Equal(expected[i], won.Member);
            actual[won.Member] = actual.GetValueOrDefault(won.Member) + 20;
            foreach (var person in members)
                Assert.Equal(actual.GetValueOrDefault(person.Id), VitalsOf(new(app, person.Id + ".")).State.IngestedWater);
            var stock = Assert.Single(square.Supplies);
            Assert.Equal(0, stock.Left);
            Assert.Equal(i + 1, stock.Taken);
            Assert.Equal(i, stock.Added);
            await Pass(app, 50 * Second);
            Assert.Equal(1, Square(app).Supplies[0].Left);
        }
    }
}
