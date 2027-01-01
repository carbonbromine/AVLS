// ============================================================================
// 模块分层：Tests - Avls.Life.Mind.Tests
// 文件职责：核验真实定向交谈、相互认识、双边成交与共同投入的边界。
// ============================================================================

using Avls.Framework;
using Avls.Life.Society;
using static Avls.Life.Mind.Tests.CommunityRig;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.SocietyRig;

namespace Avls.Life.Mind.Tests;

/// <summary>只有当事人能投递或确认，原话、个人看法和实际交割彼此独立。</summary>
public sealed class SocietyTests
{
    /// <summary>最后一刻之前不能得知称呼，谈话内容不会交给第三人或直接变成合同。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SpeechHasASenderAnAudienceAndADuration(bool reverse)
    {
        await using var app = await OpenWorld(Village(3), reverse);
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        var c = AtHome(app, "c");
        var view = await Find(a, "向穿白衣的人自我介绍并说");
        Assert.DoesNotContain("于二", view.Text);
        Assert.DoesNotContain("周三", view.Text);
        const string words = "你已经收了我的钱了。";
        Assert.Equal("Running", await StartAction(a, "向穿白衣的人自我介绍并说", words));
        await Pass(app, (5 + (words.Length + 3) / 4) * Second - 1);
        Assert.Empty(Audit(app).Recent);
        Assert.All(People(b), p => Assert.False(p.Named));
        await Pass(app, 1);
        Assert.Equal("Introduced", Assert.Single(Audit(app).Recent).Kind);
        Assert.Null(Audit(app).Pairs[0].Offer);
        Assert.Equal(words, Assert.Single(People(b).Single(p => p.Named).Recent).Words);
        Assert.DoesNotContain(People(a), p => p.Named);
        Assert.All(People(c), p => Assert.Empty(p.Recent));
        Assert.Contains(words, (await Find(b, "向林一自我介绍并说")).Text);
        Assert.DoesNotContain(words, (await c.Open()).Text);
        Assert.Equal(400, Funds(a).Balance);
        Assert.Equal(400, Funds(b).Balance);
        Assert.Empty(Beliefs(b));
        Assert.Equal(CallStatus.Unauthorized, a.Actor.Query(new("social.contacts")).Status);
        Assert.Equal(CallStatus.Unauthorized, a.Actor.Query(new("lc.mind.opinions")).Status);
    }

    /// <summary>还价后由原卖家决定，货架只出一份，价差不计入工资，实物到买家后可以真正使用。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CounterofferChangesWhoseConsentIsMissing(bool reverse)
    {
        await using var app = await OpenWorld(Village(goods: [Drink()]), reverse);
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        await Act(a, "花1.60元买一份果汁", 10);
        await Meet(app);
        await Act(a, "向于二报价卖一份果汁", 6, "2.40");
        var first = Audit(app).Pairs[0].Offer!;
        Assert.Equal(240, first.FirstFen);
        Assert.Equal(240, Funds(a).Balance);
        Assert.Equal(0, Item(b, "bottle").Left);
        await Act(b, "向林一还价买果汁", 6, "1.90元");
        var latest = Audit(app).Pairs[0].Offer!;
        Assert.True(latest.Number > first.Number);
        Assert.Equal("b", latest.Author);
        Assert.Equal(400, Funds(b).Balance);
        await Act(a, "卖给于二果汁收1.90元", 6);
        var log = Audit(app);
        Assert.Equal("Traded", log.Recent[^1].Kind);
        Assert.Equal(latest.Number, log.Recent[^1].First!.Agreement);
        Assert.Equal(430, Funds(a).Balance);
        Assert.Equal(210, Funds(b).Balance);
        Assert.Equal(190, Funds(b).Peers!.Paid);
        Assert.Equal(190, Funds(a).Peers!.Sold);
        Assert.Empty(Funds(a).Recent);
        Assert.Empty(Funds(b).Recent);
        Assert.Equal(1, Assert.Single(Square(app).Supplies).Taken);
        Assert.Equal(160, Funds(a).Market!.Spent);
        Assert.Equal(0, Space(a).Grams);
        Assert.Equal(240, Space(b).Grams);
        await Act(b, "喝果汁", 20);
        Assert.Equal(180, VitalsOf(b).State.IngestedWater);
        Assert.Equal(0, Space(b).Grams);
    }

    /// <summary>接受不等于履约，双方分次交付后才能支取商定报酬。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JointRewardRequiresTwoSeparateCompletedEfforts(bool reverse)
    {
        await using var app = await OpenWorld(Village(), reverse);
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        await Meet(app);
        await Act(a, "邀请于二合做编织", 7);
        await Act(b, "向林一提出改分成我拿", 6, "5.01");
        await Act(a, "和于二接下编织我分4.00元", 6);
        Assert.Equal(new OrderBook("pair", 0, 1, 901), Audit(app).Orders[0]);
        await Act(a, "为和于二约好的编织出力", 35);
        Assert.True(Audit(app).Pairs[0].Offer!.FirstKey > 0);
        Assert.Equal(400, Funds(a).Balance);
        Assert.Equal("Running", await StartAction(b, "为和林一约好的编织出力"));
        await Pass(app, 35 * Second - 1);
        Assert.Equal(0, Funds(a).Peers!.Shares);
        Assert.Equal(0, Funds(b).Peers!.Shares);
        await Pass(app, 1);
        Assert.Equal(new OrderBook("pair", 1, 0, 0), Audit(app).Orders[0]);
        Assert.Equal(800, Funds(a).Balance);
        Assert.Equal(901, Funds(b).Balance);
        Assert.Equal(501, Funds(b).Peers!.Shares);
        Assert.Equal(5000, Firm(app).Cash);
        Assert.All(new[] { a, b }, r => Assert.Equal(1, Assert.Single(People(r)).Jobs));
    }
}
