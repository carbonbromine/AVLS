// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：验证货架、背包与有向收费路线的边界。名称和表述只存在于可替换的测试装配中。
// ============================================================================

using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Payments;
using Avls.Life.Transit;
using Avls.Life.World;
using Avls.MindLab;
using static Avls.Life.Mind.Tests.HabitatRig;

namespace Avls.Life.Mind.Tests;

/// <summary>检验多时刻、不同归属与多个提供者共享一份资金时的实际后果。</summary>
public sealed class MarketTests
{
    private static Goods Unit => new("fruit", "青梨", "a", 3, 520, 120, 75, "吃一个青梨", 45,
        Price: new("single", "树下摊", 225));
    private static Link Fast => new("a", "b", "乘船到屋内", 2, new("across", "码头公司", 150));
    private const string Buy = "花2.25元买一份青梨";
    private const string Board = "花1.50元乘船到屋内";
    private static LivingEnvironment Town(long opening, params Goods[] goods)
    {
        var map = Map(goods);
        return map with { Economy = new(opening), Links = [Fast, .. map.Links] };
    }

    private static Accounts Audit(Rig r) => Check<Accounts>(r, "commerce.audit");
    private static PaymentBook Sales(Rig r) => Audit(r).Market!;

    /// <summary>同一目的地可以有不同耗时和资费。收费服务是出发时交付的乘车资格。</summary>
    /// <param name="paid">是否选择收费票种。</param>
    /// <param name="reverse">插件装配顺序。</param>
    /// <returns>票价和到达时刻都依照所选项目。到站不会再次收费。</returns>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task SameDestinationDifferentContracts(bool paid, bool reverse)
    {
        await using var r = await Start(Town(150), reverse);
        var view = await r.Open();
        Assert.Contains(Board, view.Text);
        Assert.Contains("乘车到屋内", r.Desk.Choices);
        string phrase = paid ? Board : "乘车到屋内";
        Assert.Equal("Accepted", await Choose(r, phrase));
        Assert.Equal("enroute", MapOf(r).Here);
        Assert.Equal(paid ? 0 : 150, Audit(r).Balance);
        long cost = Sales(r).Spent;
        if (paid)
        {
            var receipt = Assert.Single(Sales(r).Recent);
            Assert.Equal("transit", receipt.Provider);
            Assert.Equal(r.Review.OperationKey, receipt.OperationKey);
            Assert.Equal(r.App.Now.Ticks, receipt.At);
        }
        else Assert.Empty(Sales(r).Recent);
        await Advance(r, (paid ? 2 : 3) * Minute - 1);
        Assert.Equal("enroute", MapOf(r).Here);
        await Advance(r, 1);
        Assert.Equal("b", MapOf(r).Here);
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Equal(cost, Sales(r).Spent);
        Assert.Equal(paid ? 1 : 0, Sales(r).Recent.Length);
    }

    /// <summary>票款不足不能自动改乘免费线路。本人重新决定后才开始计时。</summary>
    /// <returns>拒绝期间位置和资金不变。</returns>
    [Fact]
    public async Task DeclineIsNotAnAlternativeRide()
    {
        await using var r = await Start(Town(149));
        Assert.Equal("Declined", await Choose(r, Board));
        await Advance(r, 5 * Minute);
        Assert.Equal("a", MapOf(r).Here);
        Assert.Equal(149, Audit(r).Balance);
        Assert.False(Assert.Single(Sales(r).Recent).Paid);
        Assert.Equal("Accepted", await Choose(r, "乘车到屋内"));
        await Advance(r, 3 * Minute);
        Assert.Equal("b", MapOf(r).Here);
        Assert.Equal(0, Sales(r).Spent);
    }

    /// <summary>控制除线路选择外的全部初始条件，核对节省票款、长途消耗和恢复劳动能力的实际代价。</summary>
    /// <param name="reverse">调换插件注册顺序，排除结算顺序影响。</param>
    /// <returns>走慢线到达时无法练习，购买后还要喝下并等待吸收，才能取得资格和报酬。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RouteCostChangesAccessToWorkUntilActualRecovery(bool reverse)
    {
        var bottle = new Goods("drink", "清水", "b", 1, 280, Water: 220, Use: "喝一瓶清水", Seconds: 10,
            Price: new("drink", "补给站", 100), PickupSeconds: 10);
        var setup = Town(300, bottle) with
        {
            Body = new(255, 210, 100),
            Links = [Fast, new("a", "b", "乘慢车到屋内", 43)]
        };
        await using var express = await Start(setup, reverse);
        await using var local = await Start(setup, reverse);
        Assert.Equal("Accepted", await Choose(express, Board));
        Assert.Equal("Accepted", await Choose(local, "乘慢车到屋内"));
        await Advance(express, 2 * Minute);
        await Advance(local, 43 * Minute);
        Assert.Equal(MapOf(express).Here, MapOf(local).Here);
        Assert.Equal(150, Audit(local).Balance - Audit(express).Balance);
        var fast = VitalsOf(express);
        var slow = VitalsOf(local);
        Assert.Equal(82 * Minute, fast.State.Water - slow.State.Water);
        Assert.Equal(41 * Minute, fast.State.Energy - slow.State.Energy);
        Assert.Equal(100, fast.Capacity.Points);
        Assert.Equal(45, slow.Capacity.Points);
        await Complete(express, "练习校对", 3 * Minute);
        Assert.Equal("Blocked", await Choose(local, "练习校对"));
        Assert.Equal(0, Assert.Single(Audit(local).Skills).Level);
        Assert.Empty(Audit(local).Recent);
        await Complete(local, "花1.00元买一份清水", 10 * Second);
        Assert.Equal(200, Audit(local).Balance);
        Assert.Equal(45, VitalsOf(local).Capacity.Points);
        await Complete(local, "喝一瓶清水", 10 * Second);
        var drank = VitalsOf(local);
        Assert.Equal(220 * Minute, drank.State.PendingWater);
        Assert.Equal(45, drank.Capacity.Points);
        // 选择做法前可能需要等待新的观察。以实际喝下时的水分计算剩余时间。
        // 空闲时每刻吸收十二份，消耗两份。临界值前一刻仍然不够。
        long recovery = (200 * Minute - drank.State.Water + 9) / 10;
        Assert.InRange(recovery, 1, drank.State.PendingWater / 12);
        await Advance(local, recovery - 1);
        Assert.Equal(45, VitalsOf(local).Capacity.Points);
        await Advance(local, 1);
        Assert.Equal(75, VitalsOf(local).Capacity.Points);
        await Complete(local, "练习校对", 3 * Minute);
        await Complete(local, "做一份文字校对", 5 * Minute);
        Assert.Equal(1400, Audit(local).Balance);
        Assert.Equal(100, Sales(local).Spent);
        Assert.Equal(1200, Assert.Single(Audit(local).Recent).Fen);
    }

    /// <summary>购买、乘车与到站后的预算联动。同一钱包不能把买过物品的金额再花一回。</summary>
    /// <param name="cash">买完余下一张票价或差一分。</param>
    /// <returns>只有实际商户收到钱，包内物品保留。</returns>
    [Theory]
    [InlineData(374)]
    [InlineData(375)]
    public async Task PurchasesCompeteWithTransport(long cash)
    {
        await using var r = await Start(Town(cash, Unit));
        await Complete(r, Buy, 30 * Second);
        bool paid = cash == 375;
        Assert.Equal(paid ? "Accepted" : "Declined", await Choose(r, Board));
        await Advance(r, 2 * Minute);
        Assert.Equal(paid ? "b" : "a", MapOf(r).Here);
        Assert.Equal(paid ? 0 : 149, Audit(r).Balance);
        Assert.Equal(225, Sales(r).Merchants.Single(m => m.Name == "树下摊").Fen);
        Assert.Equal(paid ? 150 : 0, Sales(r).Merchants.Single(m => m.Name == "码头公司").Fen);
        Assert.Equal(520, Space(r).Grams);
        Assert.Equal(2, Sales(r).Recent.Length);
        Assert.Equal(cash, Sales(r).Spent + Audit(r).Balance);
    }

    /// <summary>结账恰逢过期或晚一分钟均不能转移。提前一秒已带走的商品在包中照样变质。</summary>
    /// <param name="duration">取货所需秒数。</param>
    /// <param name="reverse">安装顺序。</param>
    /// <returns>买方与卖方变质份数之和不受回调顺序影响。</returns>
    [Theory]
    [InlineData(59, true)]
    [InlineData(60, false)]
    [InlineData(60, true)]
    [InlineData(120, false)]
    public async Task ExpiryAndCheckout(int duration, bool reverse)
    {
        await using var r = await Start(Town(525, Unit with { LifeMinutes = 1, PickupSeconds = duration }), reverse);
        Assert.Equal("Running", await Choose(r, Buy));
        await Advance(r, Math.Max(duration, 60) * Second);
        int count = duration < 60 ? 1 : 0;
        var item = Item(r, "fruit");
        Assert.Equal(new Shelf(0, count, 3 - count), item.Shelf);
        Assert.Equal(count, item.Lost);
        Assert.Equal(count * 520, Space(r).Grams);
        Assert.Equal(count * 225, Sales(r).Spent);
        Assert.Equal(count == 1, r.Review.Stage == "Completed");
        if (count == 1)
        {
            await Complete(r, "丢弃变质的青梨", 30 * Second);
            Assert.Equal(0, Space(r).Grams);
            Assert.Equal(1, Item(r, "fruit").Discarded);
            Assert.Equal(300, Audit(r).Balance);
        }
    }

    /// <summary>闭店与现场服务的完成同刻。超出时段不能享用或支付，已投入的时间确实流逝。</summary>
    /// <param name="service">外带或就地食用。</param>
    /// <returns>恢复营业后须重新选择。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingDoesNotTransferTitle(bool service)
    {
        var g = Unit with { Hours = new(17, 10), Portable = !service, Seconds = 120, PickupSeconds = service ? null : 120 };
        await using var r = await Start(Town(400, g));
        await Advance(r, 58 * Minute);
        Assert.Equal("Running", await Choose(r, service ? "花2.25元吃一个青梨" : Buy));
        await Advance(r, 2 * Minute);
        Assert.Equal(10 * Hour, r.App.Now.Ticks);
        Assert.NotEqual("Completed", r.Review.Stage);
        Assert.Equal(400, Audit(r).Balance);
        Assert.Empty(Sales(r).Recent);
        Assert.Equal(3, Item(r, "fruit").Shelf!.Remaining);
        Assert.Equal(0, VitalsOf(r).State.IngestedEnergy);
        Assert.Contains("没开门", (await r.Open()).Text);
    }

    /// <summary>打烊只约束销售。包里的已购物品在打烊后照常使用，不会被再次收费。</summary>
    /// <returns>商户库存和个人摄入可分别核对。</returns>
    [Fact]
    public async Task OwnedGoodsSurviveClosing()
    {
        await using var r = await Start(Town(500, Unit with { Hours = new(17, 10) }));
        await Complete(r, Buy, 30 * Second);
        await Advance(r, Hour);
        await r.Open();
        Assert.DoesNotContain(Buy, r.Desk.Choices);
        await Complete(r, "吃一个青梨", 45 * Second);
        Assert.Equal(120, VitalsOf(r).State.IngestedWater);
        Assert.Equal(75, VitalsOf(r).State.IngestedEnergy);
        Assert.Equal(225, Sales(r).Spent);
        Assert.Equal(2, Item(r, "fruit").Shelf!.Remaining);
    }

    /// <summary>周期只补货架。出售与补给同刻时先前满架不能获得额外一份。</summary>
    /// <param name="reverse">反向注册领域。</param>
    /// <returns>不能因多个时段经过而重复补给或转入背包。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestockIsNotAGift(bool reverse)
    {
        var g = Unit with { Count = 1, PickupSeconds = 60, RefillMinutes = 1 };
        await using var r = await Start(Town(600, g), reverse);
        await Complete(r, Buy, Minute);
        Assert.Equal(new Shelf(0, 1, 0), Item(r, "fruit").Shelf);
        Assert.Contains("售罄", (await r.Open()).Text);
        Assert.DoesNotContain(Buy, r.Desk.Choices);
        await Advance(r, Minute);
        Assert.Equal(new Shelf(1, 1, 0), Item(r, "fruit").Shelf);
        Assert.Equal(520, Space(r).Grams);
        await Complete(r, Buy, Minute);
        await Advance(r, 10 * Minute);
        Assert.Equal(1040, Space(r).Grams);
        Assert.Equal(2, Item(r, "fruit").Added);
        Assert.Equal(new Shelf(1, 2, 0), Item(r, "fruit").Shelf);
        Assert.Equal(450, Sales(r).Spent);
        await r.Open();
        Assert.DoesNotContain(Buy, r.Desk.Choices);
    }

    /// <summary>把货物放到异地再回来不能隔空叠加，也不能由店家重复取得所有权。</summary>
    /// <returns>原地重新取回不扣款。</returns>
    [Fact]
    public async Task StoringElsewherePreventsRemoteStacking()
    {
        await using var r = await Start(Town(800, Unit));
        await Complete(r, Buy, 30 * Second);
        Assert.Equal("Accepted", await Choose(r, "乘车到屋内"));
        await Advance(r, 3 * Minute);
        await Complete(r, "把青梨放在这里", 30 * Second);
        Assert.Equal("Accepted", await Choose(r, "乘车到庭院"));
        await Advance(r, 2 * Minute);
        await r.Open();
        Assert.DoesNotContain(Buy, r.Desk.Choices);
        Assert.DoesNotContain("吃一个青梨", r.Desk.Choices);
        Assert.Equal("b", Item(r, "fruit").Location);
        Assert.Equal("Accepted", await Choose(r, "乘车到屋内"));
        await Advance(r, 3 * Minute);
        await Complete(r, "带上青梨", 30 * Second);
        Assert.Equal(520, Space(r).Grams);
        Assert.Equal(225, Sales(r).Spent);
    }

    /// <summary>在另一个地方放下并吃完，空批次不再代表异地有实物。回原址可再次购买。</summary>
    /// <returns>只有新成交的一份出现在包中，旧批次的摄入历史不变。</returns>
    [Fact]
    public async Task EmptyStackDoesNotBindFuturePurchases()
    {
        await using var r = await Start(Town(800, Unit));
        await Complete(r, Buy, 30 * Second);
        Assert.Equal("Accepted", await Choose(r, "乘车到屋内"));
        await Advance(r, 3 * Minute);
        await Complete(r, "把青梨放在这里", 30 * Second);
        await Complete(r, "吃一个青梨", 45 * Second);
        Assert.Equal(0, Item(r, "fruit").Left);
        Assert.Equal("Accepted", await Choose(r, "乘车到庭院"));
        await Advance(r, 2 * Minute);
        await Complete(r, Buy, 30 * Second);
        var stock = Item(r, "fruit");
        Assert.Equal(1, stock.Used);
        Assert.Equal(1, stock.Left);
        Assert.Equal(2, stock.Shelf!.Sold);
        Assert.Equal(520, Space(r).Grams);
        Assert.Equal(450, Sales(r).Spent);
    }

    /// <summary>商家原地补货与第二次购买在同一刻，按段首确实存在的空位补一份。</summary>
    /// <param name="reverse">插件安装顺序。</param>
    /// <returns>两笔钱、两份私有实物，余量加实际补给仍守恒。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefillAndSaleAtSameTick(bool reverse)
    {
        await using var r = await Start(Town(900, Unit with { RefillMinutes = 1 }), reverse);
        await Complete(r, Buy, 30 * Second);
        await Complete(r, Buy, 30 * Second);
        Assert.Equal(9 * Hour + Minute, r.App.Now.Ticks);
        Assert.Equal(new Shelf(2, 2, 0), Item(r, "fruit").Shelf);
        Assert.Equal(1, Item(r, "fruit").Added);
        Assert.Equal(450, Audit(r).Balance);
        Assert.Equal(1040, Space(r).Grams);
    }

    /// <summary>超过最近流水容量后，以实际库存和总支出核对流水号未复用。</summary>
    /// <returns>旧回执被淘汰，个人资产与商户收入仍守恒。</returns>
    [Fact]
    public async Task TrimmingReceiptsCannotMintMoney()
    {
        var g = Unit with { Count = 20, Grams = 1, PickupSeconds = 1 };
        await using var r = await Start(Town(4500, g));
        for (int i = 0; i < 20; i++) await Complete(r, Buy, Second);
        var end = Sales(r);
        Assert.Equal(0, Audit(r).Balance);
        Assert.Equal(4500, end.Spent);
        Assert.Equal(Enumerable.Range(5, 16).Select(i => (long)i), end.Recent.Select(x => x.Number));
        Assert.Equal(16, end.Recent.DistinctBy(x => x.OperationKey).Count());
        Assert.Equal(new Shelf(0, 20, 0), Item(r, "fruit").Shelf);
        Assert.Equal(20, Space(r).Grams);
    }

    /// <summary>非法配置在装配时拒绝。不得将本应收费的来源无声视为免费。</summary>
    [Fact]
    public void InvalidEconomiesCannotStart()
    {
        foreach (var price in new Price[] { new("", "店", 1), new("sku", "店", 0),
            new("s", "店", 10000001), new("s", "店，", 35), new("s", "店", -1) })
            Assert.Throws<ArgumentException>(() => new WorldPlugin(Map(Unit with { Price = price }).World));
        Assert.Throws<ArgumentException>(() => LifeAssembly.Build(environment: Map(Unit)));
        Assert.Throws<ArgumentException>(() => LifeAssembly.Build(environment: Town(-1)));
        Assert.Throws<ArgumentException>(() => LifeAssembly.Build(environment: Town(long.MaxValue)));
        Assert.Throws<ArgumentException>(() => LifeAssembly.Build(environment: Town(10, Unit with { Price = Fast.Fare })));
        Assert.Throws<ArgumentException>(() => new WorldPlugin(Map(Unit with { PickupSeconds = 0 }).World));
        Assert.Throws<ArgumentException>(() => new WorldPlugin(Map(Unit with { Portable = false, PickupSeconds = 60 }).World));
        Assert.Throws<ArgumentException>(() => new TransitPlugin([Fast, Fast]));
    }
}
