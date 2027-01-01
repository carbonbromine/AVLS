// ============================================================================
// 模块分层：Tests - Avls.Life.Mind.Tests
// 文件职责：在真实语义窗口下核对正文隔离、附言与业务条件独立、禁止隔句追认。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind;
using static Avls.Life.Mind.Tests.CommunityRig;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.SocietyRig;

namespace Avls.Life.Mind.Tests;

/// <summary>解释服务只拿到当前动作与是否附言，原话不经过解释服务改写。</summary>
public sealed class SocietyMeaningTests
{
    private static async Task Present(Rig actor, string phrase, string? words = null)
    {
        var view = await Find(actor, phrase);
        string sentence = words is null ? phrase : $"{phrase}「{words}」";
        Assert.Equal(CallStatus.Committed, await actor.Say(view.Turn, sentence));
        var request = actor.Request;
        int index = Array.FindIndex(request.Input.Options, x => x.Phrase == phrase);
        Assert.True(index >= 0);
        Assert.Equal(phrase, request.Input.Utterance);
        Assert.Equal(words is not null, request.Input.HasWords);
        Assert.Equal(words is not null, request.Input.Options[index].NeedsWords);
        Assert.Equal(CallStatus.Committed, await actor.Resolve(request, "now", index + 1));
    }

    private static async Task Confirm(Rig actor)
    {
        Assert.Equal("Proposed", actor.Review.Stage);
        await Pass(actor.App, 2 * Second);
        var view = await actor.Open();
        Assert.True(view.Verifying);
        Assert.Equal(CallStatus.Committed, await actor.Say(view.Turn, "确认这样做"));
        Assert.Equal("Admitted", actor.Review.Stage);
        await Pass(actor.App, 0);
    }

    private static async Task Introduce(Rig actor, string phrase)
    {
        await Present(actor, phrase, "你好");
        Assert.Equal("Admitted", actor.Review.Stage);
        await Pass(actor.App, 0);
        await Pass(actor.App, 6 * Second);
    }

    /// <summary>发邀请时可以同时说一句话，不泄露正文给 DM 模型。附言不能改变平分条款或替对方接受。</summary>
    [Fact]
    public async Task AccompanyingMessageNeedsConfirmationAndCannotChangeTerms()
    {
        await using var app = await OpenWorld(Village(), semantic: true);
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        await Introduce(a, "向穿白衣的人自我介绍并说");
        await Introduce(b, "向林一自我介绍并说");
        const string extra = "分我八元怎么样";
        await Present(a, "邀请于二合做编织", extra);
        Assert.Null(Audit(app).Pairs[0].Offer);
        await Confirm(a);
        await Pass(app, 9 * Second - 1);
        Assert.Null(Audit(app).Pairs[0].Offer);
        await Pass(app, 1);
        Assert.Equal(450, Audit(app).Pairs[0].Offer!.FirstFen);
        Assert.False(Audit(app).Pairs[0].Offer!.Accepted);
        Assert.Equal(extra, People(b)[0].Recent[^1].Words);
        await Present(b, "和林一接下编织我分4.51元", "我分六元");
        await Confirm(b);
        await Pass(app, 7 * Second);
        Assert.True(Audit(app).Pairs[0].Offer!.Accepted);
        Assert.Equal(451, Audit(app).Pairs[0].Offer!.SecondFen);
        Assert.Equal(400, Funds(b).Balance);
    }

    /// <summary>不允许以附言延后发言，也不能让误选的候选直接换掉对方。</summary>
    [Fact]
    public async Task InterpreterCannotRedirectSpeechWithoutAnExplicitNewChoice()
    {
        await using var app = await OpenWorld(Village(3), semantic: true);
        var a = AtHome(app, "a");
        var o = await Find(a, "对穿白衣的人说");
        Assert.Equal(CallStatus.Committed, await a.Say(o.Turn, "对穿白衣的人说「只告诉你」"));
        int other = Array.FindIndex(a.Request.Input.Options, x => x.Phrase == "对背包的人说");
        Assert.True(other >= 0);
        Assert.Equal(CallStatus.Committed, await a.Resolve(a.Request, "now", other + 1));
        Assert.Equal("Proposed", a.Review.Stage);
        await Pass(app, 2 * Second);
        var check = await a.Open();
        Assert.True(check.Verifying);
        Assert.Contains("对背包的人说", check.Text);
        Assert.Equal(CallStatus.Committed, await a.Say(check.Turn, "先等等"));
        Assert.Equal(CallStatus.Committed, await a.Resolve(a.Request, "wait", 0));
        await Pass(app, 20 * Second);
        Assert.Empty(Audit(app).Recent);
    }

    /// <summary>引语里说了两个数，不能靠解释器挑一个。保留本人重报的机会，账本和对方经历不动。</summary>
    [Fact]
    public async Task ConflictingAmountsNeedAFreshDecisionBeforeAnyOffer()
    {
        await using var app = await OpenWorld(Village(goods: [Drink()]), semantic: true);
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        await Introduce(a, "向穿白衣的人自我介绍并说");
        await Introduce(b, "向林一自我介绍并说");
        const string phrase = "向林一报价求购一份果汁";
        await Present(b, phrase, "1.20元太低，1.50元如何");
        Assert.Equal("Clarify", b.Review.Stage);
        Assert.Equal(0, b.Review.ActivityId);
        await Pass(app, 2 * Second);
        var o = await b.Open();
        Assert.False(o.Verifying);
        Assert.Contains("只填一个正数", o.Text);
        Assert.Equal(2, Audit(app).High);
        Assert.Equal(1, People(a)[0].Heard);
        Assert.Null(Audit(app).Pairs[0].Offer);
        await Present(b, phrase, "1.46元");
        Assert.Equal("Admitted", b.Review.Stage);
        await Pass(app, 6 * Second);
        Assert.Equal(146, Audit(app).Pairs[0].Offer!.FirstFen);
        Assert.Equal(400, Funds(b).Balance);
    }

    /// <summary>换成另一种单位和精度后，仍然只按本次声明无损读取。</summary>
    [Fact]
    public void QuantityIsGenericAndExact()
    {
        var form = new QuantityInput("克", 3, 2350);
        Assert.Equal(2350, form.Read("2.35克"));
        Assert.Equal(1, form.Read("0.001"));
        foreach (var value in new[] { "", "2.351", "2.0001", "1e-3", "+2", "0", "1..5", "2元", ".2", "2.", "1和2", "1 2" })
            Assert.Equal(0, form.Read(value));
    }
}
