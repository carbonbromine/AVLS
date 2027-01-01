// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：检查原始取舍跨语义确认、行动中复核和挂起恢复的归属。
// ============================================================================

using Avls.Framework;
using Avls.Life.Dm;
using static Avls.Life.Mind.Tests.PortfolioRig;
using static Avls.Life.Mind.Tests.IdentityRig;
using static Avls.Life.Mind.Tests.ValueFormationRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;


/// <summary>在真实项目活动中验证一项取舍只结算一次。</summary>
public sealed class ValueFormationActionTests
{
    /// <summary>恢复时的其他选择不得替换原始机会，中途复核和插入事务也不平添新证据。</summary>
    /// <param name="semantic">每次发起都经过独立理解和再次确认。</param>
    /// <returns>核对原始提议时刻、尝试键、实际终态与留下的另一方。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PausedWorkKeepsItsOwnDilemma(bool semantic)
    {
        await using var r = await Start([4, 1], semantic: semantic, reflection: new(), identity: new(), formation: new());
        await r.Begin(0, semantic);
        var original = Assert.IsType<ValueTrade>(r.Values().Current);
        Assert.Equal((1L, 0L, semantic ? 2L : 1L), (original.Turn, original.At, original.FromTurn));
        Assert.Equal((Name(0), Name(1)), (original.Chosen.Phrase, original.Foregone.Phrase));
        Assert.Equal(r.Review.OperationKey, original.OperationKey);

        var watch = await r.Disturb(10);
        Assert.Equal(CallStatus.Committed, await r.Say(watch.Turn, ActionChoice.Pause));
        var held = r.One(0).Work;
        Assert.True(r.Decision().Watching);
        Assert.Null(r.Decision().Naming);
        Assert.Null(r.Values().Current);
        Assert.Empty(r.Values().Recent);
        await r.At(r.App.Now.Ticks + Gap);
        await r.Begin(1, semantic);
        Assert.Null(r.Values().Current);
        await ReflectionRig.Finish(r, Minute);
        Assert.Empty(r.Values().Recent);

        var next = await r.Open();
        int pick = Array.IndexOf(r.Desk.Choices, held.Phrase) + 1;
        Assert.Equal(CallStatus.Committed, await r.Say(next.Turn, semantic ? "我想继续做刚才那件事" : held.Phrase));
        if (semantic)
        {
            Assert.Equal(CallStatus.Committed, await r.Resolve(r.Request, "now", pick));
            Assert.Null(r.Values().Current);
            await r.At(r.App.Now.Ticks + Gap);
            Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, "确认这样做"));
        }
        Assert.Equal("Resumed", r.Review.Stage);
        Assert.Equal(original, r.Values().Current);
        await r.Reconcile();
        await ReflectionRig.Finish(r, held.Remaining);
        Assert.Equal(2, r.Book().Finished.Length);
        var evidence = Assert.Single(r.Values().Recent);
        Assert.Equal(original, evidence.Trade);
        Assert.Equal(r.Book().Finished[1].OperationKey, evidence.Trade.OperationKey);
        Assert.Equal(35, evidence.Change);
        Assert.Null(evidence.ReturnedFor);
        Assert.Equal("p1", r.Rule().Pending!.Need);
        Assert.Null(r.Values().Current);
    }

    /// <summary>主动中断与搁置后放弃都不等于一次失败或相反偏好。</summary>
    /// <param name="shelve">先暂停再放弃。</param>
    /// <returns>核对行动、当前权衡、保留期和证据都是空的。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithdrawalIsNotEvidence(bool shelve)
    {
        await using var r = await Start([3, 4], reflection: new(), identity: new(), formation: new());
        await r.Begin(1);
        Assert.NotNull(r.Values().Current);
        var check = await r.Disturb(10);
        string text = shelve ? ActionChoice.Pause : ActionChoice.Interrupt;
        Assert.Equal(CallStatus.Committed, await r.Say(check.Turn, text));
        Assert.Equal(CallStatus.Committed, await r.Say(check.Turn, text));
        if (shelve)
        {
            await r.At(r.App.Now.Ticks + Gap);
            Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, ActionChoice.DiscardFor(Name(1))));
        }
        else await r.Reconcile();
        Assert.Null(r.Values().Current);
        Assert.Empty(r.Values().Recent);
        Assert.Empty(r.Values().Principles);
        Assert.Empty(r.Book().Finished);
    }

    /// <summary>语义建议和核对提示都不是一次已作出的选择。</summary>
    /// <returns>停在核对窗口，检查没有发起、没有生成证据。</returns>
    [Fact]
    public async Task InterpretationDoesNotBindOrSettleATrade()
    {
        await using var r = await Start([4, 2], semantic: true, reflection: new(), identity: new(), formation: new());
        await r.Classify("我在考虑先办第一件事", "now", 1);
        Assert.Equal("Proposed", r.Review.Stage);
        Assert.Single(r.Decision().Conflicts);
        await r.At(Gap);
        Assert.True((await r.Open()).Verifying);
        Assert.False(r.Desk.CanName);
        Assert.Null(r.Values().Current);
        Assert.Empty(r.Values().Recent);
        Assert.Empty(r.Values().Principles);
        Assert.Empty(r.Book().Finished);
    }
}
