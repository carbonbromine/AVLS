// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：从本人意向开始，核对工资、收银、手边实物与实际摄入的相互约束。
// ============================================================================

using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Dm;
using Avls.Life.Mind;
using Avls.Life.Payments;
using Avls.Life.Projects;
using Avls.Life.World;
using Avls.MindLab;
using static Avls.Life.Mind.Tests.HabitatRig;

namespace Avls.Life.Mind.Tests;

/// <summary>支付能力、成交时机和货物归属必须由对应领域分别证明。</summary>
public sealed class EconomyTests
{
    private static Goods Packet => new("p", "米糕", "a", 2, 450, Energy: 220, Use: "吃一块米糕",
        Seconds: 120, Price: new("cake", "炊烟店", 450), PickupSeconds: 60);
    private static Goods Meal => new("m", "粥档", "a", 2, 380, 120, 250, "喝一碗米粥", 240,
        Portable: false, Price: new("bowl", "炊烟店", 750));
    private const string Buy = "花4.50元买一份米糕";
    private const string Dine = "花7.50元喝一碗米粥";
    private static LivingEnvironment Shop(long cash, params Goods[] goods) => Map(goods) with
        { Economy = new(cash, 1200) };
    private static Accounts Money(Rig r) => Check<Accounts>(r, "commerce.audit");
    private static PaymentBook Book(Rig r) => Money(r).Market!;

    /// <summary>是否事先说明个人事务的性质只影响所见，任何自述或目的都不能引发发薪。</summary>
    /// <param name="disclose">由项目所有者说明无报酬。</param>
    /// <returns>两条路径完成相同项目，均未产生工资或商户收入。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProjectTermsDoNotIssueWages(bool disclose)
    {
        var env = Shop(0);
        var item = new ProjectSpec("copy", "整理纸样", 1, Salience: 95, DiscloseTerms: disclose);
        await using var app = LifeAssembly.Build(environment: env, projects: [item], profile: MindProfile.Baseline);
        await app.StartAsync();
        await LifeAssembly.OrientAsync(app);
        var r = new Rig(app);
        var view = await r.Open();
        Assert.Equal(disclose, view.Text.Contains("没有报酬"));
        await Complete(r, item.Phrase, Minute);
        Assert.Equal(r.Review.OperationKey, Assert.Single(Check<ProjectView>(r, "projects.audit").Finished).OperationKey);
        Assert.Empty(Money(r).Recent);
        Assert.Equal(0, Money(r).Balance);
        Conserved(r, 0);
    }

    private static void Conserved(Rig r, long opening)
    {
        var a = Money(r);
        var book = a.Market!;
        Assert.Equal(1200 + opening, a.Treasury + a.Balance + book.Spent);
        Assert.Equal(book.Spent, book.Merchants.Sum(m => m.Fen));
        Assert.True(a.Balance >= 0 && a.Treasury >= 0 && book.Merchants.All(m => m.Fen >= 0));
    }

    /// <summary>从零现金出发，完整经历培训、挣钱、结账、进食。工资和交付都只能在最后一个刻度发生。</summary>
    /// <param name="reverse">反向安装全部领域插件。</param>
    /// <returns>商家入账与配送、进食有不同的时刻和原操作。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkThenPayThenEat(bool reverse)
    {
        await using var r = await Start(Shop(0, Packet), reverse);
        await Complete(r, "练习校对", 3 * Minute);
        Assert.Empty(Money(r).Recent);
        Assert.Equal("Running", await Choose(r, "做一份文字校对"));
        await Advance(r, 5 * Minute - 1);
        Assert.Equal(0, Money(r).Balance);
        Assert.Equal(1200, Money(r).Treasury);
        await Advance(r, 1);
        Assert.Equal("Completed", r.Review.Stage);
        var wage = Assert.Single(Money(r).Recent);
        Assert.Equal(r.Review.OperationKey, wage.OperationKey);
        Assert.Equal(r.App.Now.Ticks, wage.At);
        Assert.Equal(0, Money(r).Treasury);
        Assert.Equal(1200, Money(r).Balance);
        // 可以记得做完的工作。雇主预算耗尽后，同一做法不再属于当前可选的委托。
        var seen = await r.Open();
        Assert.Contains("做一份文字校对", seen.Text);
        Assert.DoesNotContain("做一份文字校对", r.Desk.Choices);
        Assert.Equal("Running", await Choose(r, Buy));
        long payKey = r.Review.OperationKey;
        await Advance(r, Minute - 1);
        Assert.Empty(Book(r).Recent);
        Assert.Equal(1200, Money(r).Balance);
        Assert.Equal(new Shelf(2, 0, 0), Item(r, "p").Shelf);
        Assert.Equal(0, Space(r).Grams);
        await Advance(r, 1);
        Assert.Equal("Completed", r.Review.Stage);
        var payment = Assert.Single(Book(r).Recent);
        Assert.True(payment.Paid);
        Assert.Equal(payKey, payment.OperationKey);
        Assert.Equal(r.App.Now.Ticks, payment.At);
        Assert.NotEqual(wage.OperationKey, payment.OperationKey);
        Assert.Equal("bag", Item(r, "p").Location);
        Assert.Equal(1, Item(r, "p").Left);
        Assert.Equal(450, Space(r).Grams);
        Assert.Equal(750, Money(r).Balance);
        Assert.Equal(0, VitalsOf(r).State.IngestedEnergy);
        await Complete(r, "吃一块米糕", 2 * Minute);
        Assert.Equal(220 * Minute, VitalsOf(r).State.PendingEnergy);
        Assert.Equal(0, Space(r).Grams);
        Assert.Equal(1, Item(r, "p").Used);
        Assert.Equal(new Shelf(1, 1, 0), Item(r, "p").Shelf);
        Assert.Equal(payment, Assert.Single(Book(r).Recent));
        Conserved(r, 0);
    }

    /// <summary>低于价格一分、恰好足额和有结余的比较。拒付留下个人通知。</summary>
    /// <param name="cash">期初钱包。</param>
    /// <param name="paid">是否能得到实物。</param>
    /// <returns>没有负余额、垫付、替代交易或赠送。</returns>
    [Theory]
    [InlineData(0, false)]
    [InlineData(449, false)]
    [InlineData(450, true)]
    [InlineData(451, true)]
    public async Task NoCreditAndNoImplicitGift(int cash, bool paid)
    {
        await using var r = await Start(Shop(cash, Packet));
        if (paid) await Complete(r, Buy, Minute);
        else
        {
            Assert.Equal("Declined", await Choose(r, Buy));
            var seen = await r.Open();
            Assert.Contains("没扣钱", seen.Text);
            Assert.Contains(cash == 449 ? "还差0.01元" : "还差4.50元", seen.Text);
        }
        var entry = Assert.Single(Book(r).Recent);
        Assert.Equal(paid, entry.Paid);
        Assert.Equal(450, entry.Price.Fen);
        Assert.Equal(cash - (paid ? 450 : 0), entry.BalanceAfter);
        Assert.Equal(paid ? 1 : 2, Item(r, "p").Shelf!.Remaining);
        Assert.Equal(paid ? 1 : 0, Item(r, "p").Left);
        Assert.Equal(0, VitalsOf(r).State.IngestedEnergy);
        Conserved(r, cash);
    }

    /// <summary>货架上的东西不能被直接食用、带走或伪造付款。角色和调度者均无直接记账权限。</summary>
    /// <returns>可见报价与内部价表严格分开。</returns>
    [Fact]
    public async Task UnpaidStockIsNotPersonalProperty()
    {
        await using var r = await Start(Shop(980, Packet));
        var first = await r.Open();
        Assert.Contains(Buy, r.Desk.Choices);
        Assert.DoesNotContain("带上米糕", r.Desk.Choices);
        Assert.DoesNotContain("吃一块米糕", r.Desk.Choices);
        Assert.DoesNotContain("cake", first.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(first.Turn, "吃一块米糕"));
        Assert.Equal("Unsupported", r.Review.Stage);
        foreach (string action in new[] { "commerce.check", "commerce.pay", "world.buy", "world.serve" })
        {
            var input = new { code = "cake", operationKey = 1L };
            Assert.NotEqual(CallStatus.Committed, (await r.Actor.ExecuteAsync(new(action), input)).Status);
            Assert.NotEqual(CallStatus.Committed, (await r.Driver.ExecuteAsync(new(action), input)).Status);
        }
        Assert.NotEqual(CallStatus.Succeeded, r.Actor.Query(new("commerce.audit")).Status);
        Assert.Empty(Book(r).Recent);
        Assert.Equal(2, Item(r, "p").Shelf!.Remaining);
        Assert.Equal(980, Money(r).Balance);
    }

    /// <summary>亲自前往、查看后才可能购买。未被看见的商品不会由价格进入主观观察。</summary>
    /// <returns>初始不得知道另一地点的收款方和价目。</returns>
    [Fact]
    public async Task HiddenStoreRequiresDiscoveryAtTheSite()
    {
        await using var r = await Start(Shop(800, Packet with { Site = "b", Hidden = true }));
        Assert.DoesNotContain("炊烟店", (await r.Open()).Text);
        Assert.Equal("Accepted", await Choose(r, "乘车到屋内"));
        await Advance(r, 3 * Minute);
        Assert.DoesNotContain("米糕", (await r.Open()).Text);
        await Complete(r, "仔细查看周围", Minute);
        await Complete(r, Buy, Minute);
        Assert.Equal(350, Money(r).Balance);
        Assert.Equal(450, Space(r).Grams);
        Assert.Equal("b", MapOf(r).Here);
    }

    /// <summary>余额不同的现场服务，一次完整获得的服务才同时产生摄入、支出和商家的营业收入。</summary>
    /// <param name="cash">期初可用分数。</param>
    /// <returns>不在场或余额不足都不交付，正常服务在完成刻度发生。</returns>
    [Theory]
    [InlineData(749)]
    [InlineData(750)]
    public async Task ServiceIsSettledOnlyOnDelivery(int cash)
    {
        await using var r = await Start(Shop(cash, Meal));
        if (cash < 750) Assert.Equal("Declined", await Choose(r, Dine));
        else
        {
            Assert.Equal("Running", await Choose(r, Dine));
            await Advance(r, 4 * Minute - 1);
            Assert.Empty(Book(r).Recent);
            Assert.Equal(750, Money(r).Balance);
            Assert.Equal(0, Item(r, "m").Used);
            Assert.Equal(0, VitalsOf(r).State.IngestedEnergy);
            await Advance(r, 1);
            Assert.Equal("Completed", r.Review.Stage);
        }
        int count = cash / 750;
        Assert.Equal(0, Space(r).Grams);
        Assert.Equal(0, Item(r, "m").Left);
        Assert.Equal(count, Item(r, "m").Used);
        Assert.Equal(new Shelf(2 - count, count, 0), Item(r, "m").Shelf);
        Assert.Equal(count * 750, Book(r).Spent);
        Assert.Equal(count * 120 * Minute, VitalsOf(r).State.PendingWater);
        Assert.Equal(count * 250 * Minute, VitalsOf(r).State.PendingEnergy);
        Conserved(r, cash);
    }

    /// <summary>独立查询与实际付款互不替代。只有完整操作才能获得个人摘要。</summary>
    /// <param name="reverse">反向安装可选的钱包和业务方。</param>
    /// <returns>收款凭证与金额保持不变，账户明细没有内部操作键和雇主资金。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StatementCostsTimeAndDisclosesOnlyMyMoney(bool reverse)
    {
        var config = Shop(1000, Packet) with { Economy = new(1000, 1200, 15) };
        await using var r = await Start(config, reverse);
        await Complete(r, Buy, Minute);
        var first = Assert.Single(Book(r).Recent);
        Assert.Equal("Running", await Choose(r, "查看钱包收支"));
        await Advance(r, 15 * Second - 1);
        Assert.Equal("Running", r.Review.Stage);
        Assert.True(VitalsOf(r).Workload > 0);
        await Advance(r, 1);
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Equal(first, Assert.Single(Book(r).Recent));
        Assert.Equal(550, Money(r).Balance);
        var text = (await r.Open()).Text;
        Assert.Contains("刚查到钱包余额5.50元", text);
        Assert.Contains("累计消费4.50元", text);
        Assert.DoesNotContain("雇主", text);
        Assert.DoesNotContain("OperationKey", text);
        Assert.DoesNotContain("cake", text);
        Assert.NotEqual(CallStatus.Committed, (await r.Actor.ExecuteAsync(new("commerce.statement"))).Status);
        Assert.NotEqual(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("wallet.open"),
            new { target = "self", operationKey = 9L })).Status);
    }

    /// <summary>查询打断不生成账单。之前没有工资或支付时也没有虚构流水。</summary>
    /// <returns>保留实际投入，未看到摘要且资金未变。</returns>
    [Fact]
    public async Task InterruptedWalletHasNoStatement()
    {
        var config = Shop(125) with { Economy = new(125, 1200, 180) };
        var profile = new MindProfile([new("n", "关注收支", 90)],
            [new("n", "wallet", "account", 100, "statement")]) { During = new(ReviewMinutes: 1) };
        await using var r = await Start(config, profile: profile);
        Assert.Equal("Running", await Choose(r, "查看钱包收支"));
        await r.At(r.App.Now.Ticks + Minute);
        var check = await r.Driver.ExecuteAsync(new("lc.dm.observe_action"));
        var watch = Assert.IsType<WatchMoment>(check.Result.ReadAs<ActionObservation>().Moment);
        Assert.Equal(CallStatus.Committed, await r.Say(watch.Turn, ActionChoice.Interrupt));
        await Advance(r, 4 * Minute);
        Assert.Equal("Stopped", r.Review.Stage);
        Assert.DoesNotContain("刚查到", (await r.Open()).Text);
        Assert.Empty(Book(r).Recent);
        Assert.Equal(125, Money(r).Balance);
    }

    /// <summary>由身体状态关停吞咽，不能用付款绕过。消化后重新出现能力。</summary>
    /// <returns>第三次被阻塞不记为付款尝试，剩余一份仍在店内。</returns>
    [Fact]
    public async Task CannotPayToBypassSwallowing()
    {
        await using var r = await Start(Shop(3000, Meal with { Count = 3, Seconds = 20 }));
        await Complete(r, Dine, 20 * Second);
        await Complete(r, Dine, 20 * Second);
        Assert.False(VitalsOf(r).Capacity.Swallow);
        Assert.Equal("Blocked", await Choose(r, Dine));
        Assert.Equal(1, Item(r, "m").Shelf!.Remaining);
        Assert.Equal(1500, Book(r).Spent);
        await Advance(r, 40 * Minute);
        await Complete(r, Dine, 20 * Second);
        Assert.Equal(2250, Book(r).Spent);
        Conserved(r, 3000);
    }

    /// <summary>中断持续交易，保留时间与体力消耗。即使再推进多个结算周期也不能扣款。</summary>
    /// <param name="service">选择现场服务或外带结账。</param>
    /// <returns>两条路径都没有半笔成交。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptBeforeDelivery(bool service)
    {
        var g = service ? Meal : Packet with { PickupSeconds = 240 };
        var profile = new MindProfile([new("n", "留意眼前的事", 90)],
            [new("n", "world", "item_" + g.Id, 100, service ? "serve" : "buy")]) { During = new(ReviewMinutes: 1) };
        await using var r = await Start(Shop(2000, g), profile: profile);
        Assert.Equal("Running", await Choose(r, service ? Dine : Buy));
        var start = r.App.Now.Ticks;
        await r.At(start + Minute);
        var check = await r.Driver.ExecuteAsync(new("lc.dm.observe_action"));
        var watch = Assert.IsType<WatchMoment>(check.Result.ReadAs<ActionObservation>().Moment);
        Assert.True(watch.Pulse.CanInterrupt);
        Assert.Equal(Minute, watch.Pulse.Effective);
        Assert.Equal(CallStatus.Committed, await r.Say(watch.Turn, ActionChoice.Interrupt));
        await Advance(r, 18 * Minute);
        Assert.Equal("Stopped", r.Review.Stage);
        Assert.Empty(Book(r).Recent);
        Assert.Equal(2000, Money(r).Balance);
        Assert.Equal(new Shelf(2, 0, 0), Item(r, g.Id).Shelf);
        Assert.Equal(0, VitalsOf(r).State.IngestedEnergy);
        Assert.True(VitalsOf(r).State.Energy < 760 * Minute);
    }
}
