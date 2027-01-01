// ============================================================================
// 模块分层：Tests - Avls.Life.Mind.Tests
// 文件职责：检查同地和异地可见性、公共携带和归还、过期与交付同刻以及多人藏物的发现权限。
// ============================================================================

using Avls.Framework;
using Avls.Life.World;
using static Avls.Life.Mind.Tests.CommunityRig;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.RosterRig;
using static Avls.Life.Mind.Tests.SharedSupplyTests;

namespace Avls.Life.Mind.Tests;

/// <summary>公开事实由 World 按本人的位置和发现情况投递，不能凭另一个人的观察越权。</summary>
public sealed class PublicObjectTests
{
    private static Goods Bottle => new("pot", "清水壶", "a", 2, 250, 200, Use: "喝一份壶里的水", Seconds: 45);

    /// <summary>甲把整壶水从庭院带进屋内，放下以后乙可以喝。改变安装顺序不改变交接。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CarryTransportAndReturn(bool reverse)
    {
        await using var app = await OpenWorld(Seed([Bottle], people: [Person("a"), Person("b", "b")]), reverse);
        var a = new Rig(app, "a.");
        var b = new Rig(app, "b.");
        var remote = await b.Open();
        Assert.DoesNotContain("清水壶", remote.Text);
        Assert.DoesNotContain(Bottle.Use, b.Desk.Choices);
        Assert.Equal(CallStatus.Committed, await b.Say(remote.Turn, "先等等"));
        await Complete(a, "带上清水壶", 30 * Second);
        Assert.Equal(0, Square(app).Supplies[0].Left);
        Assert.Equal(500, Space(a).Grams);
        Assert.Equal("Accepted", await Choose(a, "乘车到屋内"));
        await Pass(app, 3 * Minute);
        Assert.Equal("b", MapOf(a).Here);
        Assert.Equal(500, Space(a).Grams);
        var same = await See(b, "附近还有1人");
        Assert.DoesNotContain("清水壶", same.Text);
        Assert.Equal(CallStatus.Committed, await b.Say(same.Turn, "先等等"));
        await Complete(a, "把清水壶放在这里", 30 * Second);
        var supply = Square(app).Supplies[0];
        Assert.Equal("b", supply.Site);
        Assert.Equal(2, supply.Left);
        Assert.Equal(2, supply.Returned);
        Assert.Equal(0, Space(a).Grams);
        await Complete(b, Bottle.Use, 45 * Second);
        Assert.Equal(1, Square(app).Supplies[0].Left);
        Assert.Equal(200, VitalsOf(b).State.IngestedWater);
        Assert.Equal(0, VitalsOf(a).State.IngestedWater);
        Assert.Equal(1, Item(b, "pot").Used);
        Assert.Equal(0, Item(a, "pot").Left);
    }

    /// <summary>同时领整批和领单份时不允许负库存，也不能把不可拆分的申请暗改成部分获配。</summary>
    [Theory]
    [InlineData(0, 0, 500)]
    [InlineData(1, 1, 0)]
    public async Task WholeOrOne(int offset, int left, int grams)
    {
        await using var app = await OpenWorld(Seed([Bottle], order: offset));
        var a = new Rig(app, "a.");
        var b = new Rig(app, "b.");
        Assert.Equal("Running", await Choose(a, "带上清水壶"));
        Assert.Equal("Running", await Choose(b, Bottle.Use));
        await Pass(app, 45 * Second);
        Assert.Equal(left, Square(app).Supplies[0].Left);
        Assert.Equal(grams, Space(a).Grams);
        Assert.Equal(offset * 200, VitalsOf(b).State.IngestedWater);
    }

    /// <summary>他人搜寻不会揭开本人尚未发现的对象。持有者不能以对方的可见性为领取依据。</summary>
    [Fact]
    public async Task HiddenBelongsToEachObservation()
    {
        var item = Water(2) with { Hidden = true };
        await using var app = await OpenWorld(Seed([item]));
        var a = new Rig(app, "a.");
        var b = new Rig(app, "b.");
        await Complete(a, "仔细查看周围", Minute);
        await Complete(a, item.Use, 45 * Second);
        var view = await b.Open();
        Assert.DoesNotContain(item.Name, view.Text);
        Assert.DoesNotContain(item.Use, b.Desk.Choices);
        Assert.Empty(Space(b).Searched);
        Assert.Equal(1, Square(app).Supplies[0].Left);
        await Complete(b, "仔细查看周围", Minute);
        await Complete(b, item.Use, 45 * Second);
        Assert.Equal(0, Square(app).Supplies[0].Left);
    }

    /// <summary>保质期在交付当刻结束。不能扣费或摄入，也不能将一批过期损耗计入每个人。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpiryBeatsPickup(bool reverse)
    {
        var item = Water(2) with { LifeMinutes = 1, Seconds = 60, Price = new("water", "小摊", 130) };
        await using var app = await OpenWorld(Seed([item]), reverse);
        await Compete(app, "花1.30元接一杯水喝", "b", "a");
        await Pass(app, Minute);
        var supply = Square(app).Supplies[0];
        Assert.Equal(2, supply.Spoiled);
        Assert.Equal(0, supply.Left);
        Assert.Equal(0, supply.Taken);
        Assert.All(Square(app).People, p => Assert.Equal("Released", p.Claim.Phase));
        foreach (var who in new[] { "a.", "b." })
        {
            var r = new Rig(app, who);
            Assert.Empty(Money(r).Market!.Recent);
            Assert.Equal(0, VitalsOf(r).State.IngestedWater);
            Assert.Equal(0, Item(r, item.Id).Lost);
        }
    }

    /// <summary>先查过的地点仍能看见后来有人拿来放下的物件。在包中和异地都不会透出该物件。</summary>
    [Fact]
    public async Task LaterDropInASearchedRoom()
    {
        var people = new[] { Person("a"), Person("b", "b"), Person("c") };
        await using var app = await OpenWorld(Seed([Bottle with { Hidden = true }], people: people));
        var a = new Rig(app, "a.");
        var b = new Rig(app, "b.");
        var c = new Rig(app, "c.");
        await Complete(b, "仔细查看周围", Minute);
        await Complete(a, "仔细查看周围", Minute);
        await Complete(a, "带上清水壶", 30 * Second);
        Assert.Equal("Accepted", await Choose(a, "乘车到屋内"));
        await Pass(app, 3 * Minute);
        Assert.False(Item(b, Bottle.Id).Found);
        Assert.False(Item(c, Bottle.Id).Found);
        await Complete(a, "把清水壶放在这里", 30 * Second);
        Assert.False(Item(c, Bottle.Id).Found);
        Assert.True(Item(b, Bottle.Id).Found);
        await Complete(b, Bottle.Use, 45 * Second);
        Assert.Equal(200, VitalsOf(b).State.IngestedWater);
        Assert.Equal(1, Square(app).Supplies[0].Left);
    }

    /// <summary>领取还需九十秒，提前过期或关门会结束原操作。未领到物件的人不付钱，不再占位。</summary>
    /// <param name="close">关门时保留实物，失效时计入公共损耗。</param>
    /// <param name="reverse">互换装配次序。</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AvailabilityEndsBeforeDelivery(bool close, bool reverse)
    {
        var item = Water() with
        {
            LifeMinutes = close ? 0 : 1, Seconds = 90,
            Hours = close ? new ServiceHours(20, 10) : null, Price = new("water", "小摊", 130)
        };
        await using var app = await OpenWorld(Seed([item]), reverse);
        const string choice = "花1.30元接一杯水喝";
        if (close) await Pass(app, 59 * Minute);
        var start = app.Now;
        await Compete(app, choice, "b", "a");
        await Pass(app, Minute - 1);
        Assert.Equal(["Held", "Denied"], Square(app).People.Select(p => p.Claim.Phase));
        await Pass(app, 1);
        var square = Square(app);
        Assert.Equal(["Released", "Denied"], square.People.Select(p => p.Claim.Phase));
        Assert.Equal(start.Ticks + Minute, square.People[0].Claim.Changed);
        Assert.Equal(close ? 1 : 0, square.Supplies[0].Left);
        Assert.Equal(close ? 0 : 1, square.Supplies[0].Spoiled);
        Assert.Equal(0, square.Supplies[0].Taken);
        var a = new Rig(app, "a.");
        Assert.Equal("Interrupted", a.Review.Stage);
        Assert.Equal(0, VitalsOf(a).State.IngestedWater);
        Assert.Empty(Money(a).Market!.Recent);
        Assert.Equal(400, Money(a).Balance);

        if (close)
        {
            await Pass(app, 10 * Hour);
            var b = new Rig(app, "b.");
            await Complete(b, choice, 90 * Second);
            Assert.Equal(190, VitalsOf(b).State.IngestedWater);
            Assert.Equal(270, Money(b).Balance);
            Assert.Equal(1, Square(app).Supplies[0].Taken);
        }
    }

    /// <summary>资源的最后一个可用刻度只够登记申请。过期与裁决同刻时无人获配，也不消耗轮候顺位。</summary>
    /// <param name="reverse">交换插件安装先后。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiryAtTheAllocationBoundary(bool reverse)
    {
        var source = Water() with { LifeMinutes = 1 };
        await using var app = await OpenWorld(Seed([source]), reverse);
        await Pass(app, Minute - 1);
        await Compete(app, source.Use, "a", "b");
        Assert.All(Square(app).People, p => Assert.Equal("Pending", p.Claim.Phase));
        await Pass(app, 1);

        var square = Square(app);
        var supply = Assert.Single(square.Supplies);
        Assert.Equal("", supply.Last);
        Assert.Equal(0, supply.Taken);
        Assert.Equal(1, supply.Spoiled);
        Assert.Equal(0, supply.Left);
        foreach (var p in square.People)
        {
            Assert.Equal("Released", p.Claim.Phase);
            Assert.Equal(app.Now.Ticks, p.Claim.Changed);
            Assert.Equal(p.Claim.At + 1, p.Claim.Changed);
            var person = new Rig(app, p.Member + ".");
            Assert.Equal("Interrupted", person.Review.Stage);
            Assert.Equal(0, VitalsOf(person).State.IngestedWater);
        }
    }
}
