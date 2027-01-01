// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：核对行动确认、原尝试接续、决策途中关注和失去进度的边界。
// ============================================================================

using Avls.Framework;
using Avls.Life.Dm;
using static Avls.Life.Mind.Tests.PortfolioRig;
using static Avls.Life.Mind.Tests.IdentityRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>同一个决定可以经历多次交接和确认，归因跟随原选择。</summary>
public sealed class IdentityActionTests
{
    /// <summary>以另一项投入隔开发起与完成，最初可见的机会即使后来消失也有原始依据。</summary>
    /// <param name="semantic">是否经过语义解释和本人确认。</param>
    /// <returns>确认动作键和最初决定不变，先完成的插入项没有当时已暂停的对照。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OriginalOpportunitySurvivesConfirmationAndResumption(bool semantic)
    {
        await using var r = await Start([4, 1], semantic: semantic, reflection: new(), identity: new());
        await r.Begin(0, semantic);
        var original = Assert.IsType<IdentityOrigin>(r.Person().Current);
        Assert.Equal((1L, 0L, semantic ? 2L : 1L), (original.Turn, original.At, original.FromTurn));
        Assert.Equal(Name(0), original.Choice.Phrase);
        Assert.Equal(Name(1), original.Alternative!.Phrase);
        Assert.Equal(r.Review.OperationKey, original.OperationKey);
        var prompt = await r.Disturb(10);
        Assert.Equal(CallStatus.Committed, await r.Say(prompt.Turn, ActionChoice.Pause));
        var held = r.One(0).Work;
        Assert.True(r.Chosen().Watching);
        Assert.Empty(r.Chosen().Options);
        Assert.Null(r.Person().Current);
        Assert.Empty(r.Person().Recent);
        await r.At(r.App.Now.Ticks + Gap);
        await r.Begin(1, semantic);
        Assert.Null(r.Person().Current);
        await ReflectionRig.Finish(r, Minute);
        Assert.Empty(r.Person().Recent);
        var next = await r.Open();
        int pick = Array.IndexOf(r.Desk.Choices, held.Phrase) + 1;
        Assert.Equal(CallStatus.Committed, await r.Say(next.Turn, semantic ? "我想把刚才搁下的那项接着做完" : held.Phrase));
        if (semantic)
        {
            Assert.Equal(CallStatus.Committed, await r.Resolve(r.Request, "now", pick));
            Assert.Equal("Proposed", r.Review.Stage);
            await r.At(r.App.Now.Ticks + Gap);
            Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, "确认这样做"));
        }
        Assert.Equal("Resumed", r.Review.Stage);
        Assert.Equal(original, r.Person().Current);
        await r.Reconcile();
        await ReflectionRig.Finish(r, held.Remaining);
        Assert.Equal(2, r.Book().Finished.Length);
        var actual = Assert.Single(r.Person().Recent);
        Assert.Equal(original, actual.Origin);
        Assert.Equal(r.Book().Finished[1].OperationKey, actual.Origin.OperationKey);
        Assert.Equal(35, actual.Change);
        Assert.Equal(1L, r.Axis("p0").Supported);
        Assert.Equal(1L, r.Axis("p1").Opposed);
    }

    /// <summary>打断或放弃已保存的部分都没有收益终态，重复表态也不会产生另一段经历。</summary>
    /// <param name="shelve">是否先搁置再放弃。</param>
    /// <returns>核对个人判断、真实完成数和未完成事务。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AVoluntaryStopCannotWriteTheSelf(bool shelve)
    {
        await using var r = await Start([4, 3], reflection: new(), identity: new());
        await r.Begin(1);
        Assert.NotNull(r.Person().Current);
        var asked = await r.Disturb(10);
        string text = shelve ? ActionChoice.Pause : ActionChoice.Interrupt;
        Assert.Equal(CallStatus.Committed, await r.Say(asked.Turn, text));
        Assert.Equal(CallStatus.Committed, await r.Say(asked.Turn, text));
        if (shelve)
        {
            await r.At(r.App.Now.Ticks + Gap);
            Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, ActionChoice.DiscardFor(Name(1))));
        }
        else await r.Reconcile();
        Assert.Null(r.Person().Current);
        Assert.Empty(r.Person().Recent);
        Assert.Empty(r.Group().Pending);
        Assert.Empty(r.Book().Finished);
        Assert.All(r.Person().Positions, p => Assert.Equal(0, p.Periods));
    }

    /// <summary>相等需要下改变初始偏好，对比普通注意、目标和在办途中重新权衡使用的偏移。</summary>
    /// <param name="anchor">第二项个人偏重。</param>
    /// <returns>检查偏好不操纵执行，途中观察仍须由本人表态。</returns>
    [Theory]
    [InlineData(12)]
    [InlineData(0)]
    [InlineData(-12)]
    public async Task ValueAffectsAttentionAndReconsiderationWithoutActing(int anchor)
    {
        var policy = new IdentityPolicy(Values: [new("first", "善始善终", ["p0"]),
            new("other", "还有别的想法", ["p1"], anchor)]);
        await using var r = await Start([6, 3], reflection: new(), identity: policy);
        await r.Begin(0);
        Assert.Equal(anchor > 0 ? "p1" : "p0", r.Agenda.Focus);
        Assert.Equal((65 + anchor / 2) * 100 / 125, r.LastFocus.Selected.Single(s => s.Topic == "p1").Interest);
        await r.At(10 * Second);
        Assert.True(await r.Send(new("alarm", 1, "我听见了响动。", 98, Second, [])));
        var call = await r.Driver.ExecuteAsync(new("lc.dm.observe_action"));
        var review = Assert.IsType<WatchMoment>(call.Result.ReadAs<ActionObservation>().Moment);
        Assert.Equal("p1", review.Best!.Other.Need);
        Assert.Equal(anchor, review.Best.Other.Pressure - review.Current!.Pressure);
        Assert.False(r.Chosen().Watching);
        Assert.Equal(CallStatus.Committed, await r.Say(review.Turn, ActionChoice.Continue));
        Assert.True(r.Chosen().Watching);
        Assert.Empty(r.Book().Finished);
        Assert.Equal(Name(0), r.Person().Current!.Choice.Phrase);
        Assert.Empty(r.Person().Recent);
    }
}
