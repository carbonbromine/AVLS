// ============================================================================
// 模块分层：Tests - Avls.Life.Mind.Tests
// 文件职责：复核交易、个人持有、工作资格与有限资金的跨居民影响。
// ============================================================================

using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Mind;
using Avls.Life.World;
using static Avls.Life.Mind.Tests.CommunityRig;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.RosterRig;
using static Avls.Life.Mind.Tests.SharedSupplyTests;

namespace Avls.Life.Mind.Tests;

/// <summary>共同的商户和雇主不能替任一个人付账或练习。</summary>
public sealed class SharedEconomyTests
{
    internal static Goods Pen(int count = 1) => new("pen", "扫描笔", "a", count, 180, Tool: "扫码器",
        Price: new("pen", "设备行", 100), PickupSeconds: 30);

    private const string Buy = "花1.00元买一份扫描笔";

    /// <summary>最后一份工具归一人。另一人未被扣费，拿不到同事的工具资格；放下私产也不开放领取。</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task OneToolOneWorker(bool reverse, int offset)
    {
        var job = JobAt() with { RequiredTool = "扫码器" };
        await using var app = await OpenWorld(Seed([Pen()], [job], order: offset), reverse);
        var winner = new Rig(app, offset == 0 ? "a." : "b.");
        var other = new Rig(app, offset == 0 ? "b." : "a.");
        await Compete(app, Buy, "b", "a");
        await Pass(app, 29 * Second);
        Assert.All(new[] { winner, other }, p => Assert.Empty(Money(p).Market!.Recent));
        Assert.Equal(1, Square(app).Supplies[0].Left);
        await Pass(app, Second);
        Assert.Equal(0, Square(app).Supplies[0].Left);
        Assert.Equal(300, Money(winner).Balance);
        Assert.Equal(400, Money(other).Balance);
        Assert.Equal(100, Money(winner).Market!.Spent);
        Assert.Empty(Money(other).Market!.Recent);
        Assert.Equal(180, Space(winner).Grams);
        Assert.Equal(0, Space(other).Grams);
        await See(other, "需带扫码器");
        Assert.DoesNotContain(Work, other.Desk.Choices);
        await Complete(winner, Work, 4 * Minute);
        Assert.Equal(1600, Money(winner).Balance);
        Assert.Equal(3700, Firm(app).Cash);
        await Complete(winner, "把扫描笔放在这里", 30 * Second);
        Assert.Equal("a", Item(winner, "pen").Location);
        Assert.Equal(0, Item(other, "pen").Left);
        Assert.Equal(0, Square(app).Supplies[0].Returned);
        Assert.Equal(0, Square(app).Supplies[0].Left);
    }

    /// <summary>差一分的申请不进入待分配集。后到的有钱人仍可按原价买到。</summary>
    [Fact]
    public async Task PoorApplicantDoesNotBlockAnother()
    {
        await using var app = await OpenWorld(Seed([Pen()], people: [Person("a", cash: 99), Person("b", cash: 100)]));
        var a = new Rig(app, "a.");
        var b = new Rig(app, "b.");
        Assert.Equal("Declined", await Choose(a, Buy));
        Assert.False(Assert.Single(Money(a).Market!.Recent).Paid);
        Assert.Equal(99, Money(a).Balance);
        Assert.Equal("None", Square(app).People[0].Claim.Phase);
        await Complete(b, Buy, 30 * Second);
        Assert.Equal(0, Money(b).Balance);
        Assert.Equal(180, Space(b).Grams);
        Assert.Equal(1, Square(app).Supplies[0].Taken);
    }

    /// <summary>一份收费餐点不能进入两个人的消化过程。补货与新摄入均按物理事实计算。</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task PaidIntake(int count, bool both)
    {
        var g = Water(count) with { Name = "豆浆", Use = "在摊上喝杯豆浆", Energy = 100, Price = new("drink", "小摊", 230) };
        await using var app = await OpenWorld(Seed([g]));
        await Compete(app, "花2.30元在摊上喝杯豆浆", "a", "b");
        await Pass(app, 45 * Second);
        var a = new Rig(app, "a.");
        var b = new Rig(app, "b.");
        Assert.Equal(190, VitalsOf(a).State.IngestedWater);
        Assert.Equal(100, VitalsOf(a).State.IngestedEnergy);
        Assert.Equal(both ? 190 : 0, VitalsOf(b).State.IngestedWater);
        Assert.Equal(both ? 100 : 0, VitalsOf(b).State.IngestedEnergy);
        Assert.Equal(170, Money(a).Balance);
        Assert.Equal(both ? 170 : 400, Money(b).Balance);
        Assert.Equal(count * 230, Money(a).Market!.Spent + Money(b).Market!.Spent);
        Assert.Equal(count, Square(app).Supplies[0].Taken);
    }

    /// <summary>远程单和到岗单可以争用雇主最后一笔预算。名额和余额任一不足都不能开出工资。</summary>
    [Theory]
    [InlineData(2000, 0, 1300)]
    [InlineData(2000, 1, 900)]
    [InlineData(2200, 0, 2200)]
    public async Task CommonBudgetAcrossJobs(int budget, int offset, int paid)
    {
        Job remote = new("copy", "抄录", "抄写", 0, 2, 4, 900);
        await using var app = await OpenWorld(Seed(jobs: [JobAt(), remote], funding: budget, order: offset));
        var a = new Rig(app, "a.");
        var b = new Rig(app, "b.");
        Assert.Equal("Running", await Choose(a, Work));
        Assert.Equal("Running", await Choose(b, "做一份抄录"));
        Assert.Equal(Nine, app.Now.Ticks);
        await Pass(app, 1);
        Assert.Equal(paid, Firm(app).Reserved);
        Assert.Equal(budget, Firm(app).Cash);
        await Pass(app, 4 * Minute - 1);
        Assert.Equal(budget - paid, Firm(app).Cash);
        Assert.Equal(paid + 800, Money(a).Balance + Money(b).Balance);
        Assert.Equal(0, Firm(app).Reserved);
        Assert.Equal(paid is 1300 or 2200 ? 1 : 0, Firm(app).Payroll[0].Units);
        Assert.Equal(paid is 900 or 2200 ? 1 : 0, Firm(app).Payroll[1].Total);
    }
}
