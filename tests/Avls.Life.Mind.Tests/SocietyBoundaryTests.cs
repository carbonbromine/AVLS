// ============================================================================
// 模块分层：Tests - Avls.Life.Mind.Tests
// 文件职责：使用真实交易与在场变动反例，覆盖拒绝、撤回、抢占、丢失实物、失约和重复履约。
// ============================================================================

using Avls.Framework;
using Avls.Life.Society;
using Avls.MindLab;
using static Avls.Life.Mind.Tests.CommunityRig;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.SocietyRig;

namespace Avls.Life.Mind.Tests;

/// <summary>同一底层经济在临界时刻也必须守恒。预检失败不公布对方的财产细节。</summary>
public sealed class SocietyBoundaryTests
{
    private static async Task Offer(AvlsApplication app)
    {
        var a = AtHome(app, "a");
        await Act(a, "花1.60元买一份果汁", 10);
        await Meet(app);
        await Act(a, "向于二报价卖一份果汁", 6, "2.40");
    }

    /// <summary>两个钱包和两份实物的任一条件不成立时，不能有部分交付。</summary>
    [Theory]
    [InlineData("funds")]
    [InlineData("space")]
    [InlineData("consumed")]
    [InlineData("stored")]
    public async Task MissingMoneySpaceOrGoodsPreventsBothEntries(string cause)
    {
        var town = Village(goods: [Drink()]);
        if (cause == "funds") town.People[1] = Person("b", cash: 239);
        if (cause == "space") town.People[1] = Person("b") with { BagGrams = 239 };
        await using var app = await OpenWorld(town);
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        await Offer(app);
        if (cause == "consumed") await Act(a, "喝果汁", 20);
        if (cause == "stored") await Act(a, "把果汁放在这里", 30);
        Assert.Equal("Running", await StartAction(b, "向林一买果汁付2.40元"));
        await Pass(app, 6 * Second);
        Assert.Equal("Unsettled", Audit(app).Recent[^1].Kind);
        Assert.NotEqual("Completed", b.Review.Stage);
        Assert.Equal(240, Funds(a).Balance);
        Assert.Equal(cause == "funds" ? 239 : 400, Funds(b).Balance);
        Assert.Equal(0, Funds(a).Peers!.Sold);
        Assert.Equal(0, Funds(b).Peers!.Paid);
        Assert.Equal(cause == "consumed" ? 0 : 1, Item(a, "bottle").Left);
        Assert.Equal(0, Item(b, "bottle").Left);
        Assert.DoesNotContain("2.39", (await Find(a, "对于二说")).Text);
    }

    /// <summary>同一时刻的反悔必须使旧接受失败，即使反悔者后提交或插件逆序安装。</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task WithdrawalBeatsSimultaneousAcceptance(bool reverse, bool acceptFirst)
    {
        await using var app = await OpenWorld(Village(goods: [Drink()]), reverse);
        await Offer(app);
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        const string yes = "向林一买果汁付2.40元", no = "撤回给于二的提案";
        await Find(a, no);
        await Find(b, yes);
        long before = app.Now.Ticks;
        Assert.Equal("Running", await StartAction(acceptFirst ? b : a, acceptFirst ? yes : no));
        Assert.Equal("Running", await StartAction(acceptFirst ? a : b, acceptFirst ? no : yes));
        Assert.Equal(before, app.Now.Ticks);
        await Pass(app, 6 * Second);
        Assert.Equal("Withdraw", Audit(app).Recent[^1].Kind);
        Assert.Null(Audit(app).Pairs[0].Offer);
        Assert.Equal(1, Item(a, "bottle").Left);
        Assert.Equal(400, Funds(b).Balance);
        Assert.NotEqual("Completed", b.Review.Stage);
    }

    /// <summary>同一个卖家可以和不同人议价，但只能交出一份。竞争结果仅取决于已发生的事实。</summary>
    [Fact]
    public async Task CompetingSalesCannotDuplicateTheLastUnit()
    {
        static async Task<string> Deal(bool reverse)
        {
            await using var app = await OpenWorld(Village(3, [Drink()]), reverse);
            var a = AtHome(app, "a");
            var b = AtHome(app, "b");
            var c = AtHome(app, "c");
            await Meet(app, 0, 2);
            await Offer(app);
            await Act(a, "向周三报价卖一份果汁", 6, "2.40");
            const string buy = "向林一买果汁付2.40元";
            await Find(b, buy);
            await Find(c, buy);
            long at = app.Now.Ticks;
            Assert.Equal("Running", await StartAction(reverse ? b : c, buy));
            Assert.Equal("Running", await StartAction(reverse ? c : b, buy));
            Assert.Equal(at, app.Now.Ticks);
            await Pass(app, 6 * Second);
            Assert.Single(Audit(app).Recent, e => e.Kind == "Unsettled");
            Assert.Equal(1, new[] { b, c }.Sum(r => Item(r, "bottle").Left));
            Assert.Equal(480, Funds(a).Balance);
            Assert.Equal(1040, new[] { a, b, c }.Sum(r => Funds(r).Balance));
            return Assert.Single(Audit(app).Recent, e => e.Kind == "Traded").From;
        }
        Assert.Equal(await Deal(false), await Deal(true));
    }

    /// <summary>正式接单之前可以谢绝。接单以后只有第一人付出，退出或到期都要释放预留。</summary>
    [Theory]
    [InlineData("Decline")]
    [InlineData("Expired")]
    [InlineData("Quit")]
    [InlineData("Separated")]
    public async Task EndingAPromiseCanNeverInventTheSecondContribution(string outcome)
    {
        await using var app = await OpenWorld(Village());
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        await Meet(app);
        await Act(a, "邀请于二合做编织", 7);
        if (outcome == "Decline") await Act(b, "谢绝林一的提案", 6);
        else
        {
            await Act(b, "和林一接下编织我分4.51元", 6);
            await Act(a, "为和于二约好的编织出力", 35);
            if (outcome == "Expired")
            {
                long until = Audit(app).Pairs[0].Offer!.Until;
                await Pass(app, until - app.Now.Ticks - 1);
                Assert.Equal(1, Audit(app).Orders[0].Held);
                await Pass(app, 1);
            }
            if (outcome == "Quit") await Act(b, "退出和林一的编织合作", 6);
            if (outcome == "Separated")
            {
                await StartAction(b, "乘车到屋内");
                await Pass(app, 1);
            }
        }
        Assert.Equal(outcome, Audit(app).Recent[^1].Kind);
        Assert.Equal(new OrderBook("pair", 0, 0, 901), Audit(app).Orders[0]);
        Assert.Null(Audit(app).Pairs[0].Offer);
        Assert.Equal(0, Funds(a).Peers!.Shares + Funds(b).Peers!.Shares);
    }

    /// <summary>报价到期和接受完成恰好同刻时，采用半开有效期。</summary>
    [Fact]
    public async Task AcceptanceExactlyAtDeadlineIsTooLate()
    {
        await using var app = await OpenWorld(Village(goods: [Drink()]));
        await Offer(app);
        var b = AtHome(app, "b");
        long deadline = Audit(app).Pairs[0].Offer!.Until;
        await Pass(app, deadline - app.Now.Ticks - 6 * Second);
        Assert.Equal("Running", await StartAction(b, "向林一买果汁付2.40元"));
        Assert.Equal(deadline - 6 * Second, app.Now.Ticks);
        await Pass(app, 6 * Second);
        Assert.Equal("Expired", Audit(app).Recent[^1].Kind);
        Assert.Equal(400, Funds(b).Balance);
        Assert.Equal(0, Item(b, "bottle").Left);
    }

    /// <summary>交流过程中离场，即便原信息已经由本人说出，也不能在重逢后自动补投。</summary>
    [Fact]
    public async Task InterruptedPresenceDoesNotDeliverSpeechOrForgetAnIntroducedName()
    {
        await using var app = await OpenWorld(Village());
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        await Meet(app);
        await Find(b, "乘车到屋内");
        Assert.Equal("Running", await StartAction(a, "对于二说", "你听到了吗"));
        await StartAction(b, "乘车到屋内");
        await Pass(app, 3 * Minute);
        Assert.NotEqual("Completed", a.Review.Stage);
        Assert.False(People(b)[0].Here);
        Assert.Equal(1, People(b)[0].Heard);
        await StartAction(b, "乘车到庭院");
        await Pass(app, 2 * Minute);
        Assert.Equal(2, People(b)[0].Visits);
        Assert.Contains("林一", (await Find(b, "对林一说")).Text);
        Assert.DoesNotContain("你听到了吗", b.Seen.Text);
        Assert.Equal(1, People(b)[0].Heard);
    }

    /// <summary>装配不容许与他人相同的称呼、无主姓名或来不及完成的委托。</summary>
    [Fact]
    public void InvalidProfilesAndImpossibleOrdersFailBeforeStartup()
    {
        var village = Village();
        var s = village.Society!;
        void Invalid(SocietySettings bad) => Assert.Throws<ArgumentException>(() =>
            LifeAssembly.BuildCommunity(village with { Society = bad }));
        Invalid(s with { Faces = [Faces[0], Faces[1] with { Name = Faces[0].Appearance }] });
        Invalid(s with { Faces = [Faces[0], Faces[1] with { Member = "elsewhere" }] });
        Invalid(s with { WorkSeconds = 35 });
        Invalid(s with { Orders = [s.Orders[0] with { Site = "unreachable" }] });
    }

    /// <summary>当剩余时间接近完整投入，原承诺重新进入注意。提醒本身不能替人劳动或重复改变评价。</summary>
    [Fact]
    public async Task JointDeadlineRaisesAttentionButDoesNotIssueWork()
    {
        await using var app = await OpenWorld(Village());
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        await Meet(app);
        await Act(a, "邀请于二合做编织", 7);
        await Act(b, "和林一接下编织我分4.51元", 6);
        var e = Audit(app);
        long near = e.Pairs[0].Offer!.Until - 95 * Second;
        await Pass(app, near - app.Now.Ticks - 1);
        var normal = await a.Open();
        Assert.DoesNotContain("离约定的交付时间不远了", normal.Text);
        await Pass(app, 1);
        Assert.Equal(0, a.Seen.Turn);
        Assert.Contains("离约定的交付时间不远了", (await a.Open()).Text);
        Assert.Equal(e.High, Audit(app).High);
        Assert.Equal(0, Audit(app).Pairs[0].Offer!.FirstKey);
        Assert.Equal(0, Funds(a).Peers!.Shares);
    }

    /// <summary>两个独立小组都收到邀请，只有双方接受后才占用数量。相同时间按固定公共顺序裁决。</summary>
    [Fact]
    public async Task TeamsCompeteForTheLastOrderAtAcceptance()
    {
        static async Task<string> Reserve(bool reverse)
        {
            await using var app = await OpenWorld(Village(4), reverse);
            var a = AtHome(app, "a");
            var b = AtHome(app, "b");
            var c = AtHome(app, "c");
            var d = AtHome(app, "d");
            await Meet(app, 0, 1);
            await Meet(app, 2, 3);
            await Act(a, "邀请于二合做编织", 7);
            await Act(c, "邀请田四合做编织", 7);
            Assert.Equal(0, Audit(app).Orders[0].Held);
            const string first = "和林一接下编织我分4.51元";
            const string second = "和周三接下编织我分4.51元";
            await Find(b, first);
            await Find(d, second);
            var stamp = app.Now;
            Assert.Equal("Running", await StartAction(reverse ? b : d, reverse ? first : second));
            Assert.Equal("Running", await StartAction(reverse ? d : b, reverse ? second : first));
            Assert.Equal(stamp, app.Now);
            await Pass(app, 6 * Second);
            var book = Audit(app);
            Assert.Equal(new OrderBook("pair", Done: 0, Held: 1, RemainingFen: 901), book.Orders[0]);
            Assert.Single(book.Recent, e => e.Kind == "Unavailable");
            Assert.Single(book.Pairs, p => p.Offer is { Accepted: true });
            Assert.All(new[] { a, b, c, d }, r => Assert.Equal(400, Funds(r).Balance));
            return Assert.Single(book.Recent, e => e.Kind == "Accepted").From;
        }

        Assert.Equal(await Reserve(false), await Reserve(true));
    }

    /// <summary>提案没有冻结物品寿命。在交接的最后一个刻度过期也不能扣款或重置寿命。</summary>
    [Fact]
    public async Task ExpiringFoodCannotBeSoldAtTheSameInstant()
    {
        var village = Village(goods: [Drink() with { LifeMinutes = 2 }]);
        await using var app = await OpenWorld(village);
        var start = app.Now.Ticks;
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        await Offer(app);
        await Pass(app, start + 2 * Minute - app.Now.Ticks - 6 * Second);
        Assert.Equal("Running", await StartAction(b, "向林一买果汁付2.40元"));
        await Pass(app, 6 * Second);
        Assert.Equal(start + 2 * Minute, app.Now.Ticks);
        Assert.Equal("Unsettled", Audit(app).Recent[^1].Kind);
        Assert.Equal(1, Item(a, "bottle").Lost);
        Assert.Equal(0, Item(b, "bottle").Left);
        Assert.Equal(240, Funds(a).Balance);
        Assert.Equal(400, Funds(b).Balance);
        Assert.Equal(0, Funds(b).Peers!.Paid);
    }
}
