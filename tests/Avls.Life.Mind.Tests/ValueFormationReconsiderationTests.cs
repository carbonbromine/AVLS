// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：核对价值冲突下的反复纠正、解除焦点和重新自主选择。
// ============================================================================

using Avls.Framework;
using static Avls.Life.Mind.Tests.IdentityRig;
using static Avls.Life.Mind.Tests.ValueFormationRig;

namespace Avls.Life.Mind.Tests;


/// <summary>不限制角色表达方式，用真实独立语义确认流程检查重复核对。</summary>
public sealed class ValueFormationReconsiderationTests
{
    private static async Task Propose(Rig r, bool checking, string kind, int pick)
    {
        var o = await r.Open();
        Assert.Equal(checking, o.Verifying);
        Assert.Equal(CallStatus.Committed, await r.Say(o.Turn, "我还在考虑什么时候动手"));
        Assert.Equal(CallStatus.Committed, await r.Resolve(r.Request, kind, pick));
        Assert.Equal("Proposed", r.Review.Stage);
        Assert.Null(r.Values().Current);
        Assert.Empty(r.Values().Recent);
        Assert.Equal(0, r.Count);
        await r.At(r.App.Now.Ticks + Gap);
    }

    private static Impression Choices(long version = 1) =>
        Rig.Signal(version: version) with { Options = [Path("use", 1), Path("try", 1)] };

    /// <summary>只有同一机会、同一轮连续纠正、双方确实存在竞争时才重新打开选择。</summary>
    /// <param name="gain">新机制采纳程度。</param>
    /// <param name="variant">是否换对象、换版或无可比较的一方。</param>
    /// <param name="reopen">是否退出反复核对。</param>
    /// <returns>核实原确认不可复用，旧建议没有留下失败或取舍记录。</returns>
    [Theory]
    [InlineData(100, "same", true)]
    [InlineData(0, "same", false)]
    [InlineData(80, "other", false)]
    [InlineData(80, "replacement", false)]
    [InlineData(80, "noRival", false)]
    public async Task ReorientAfterRepeatedUnconfirmedReviews(int gain, string variant, bool reopen)
    {
        await using var r = await Rig.Start(semantic: true, profile: CreateProfile(gain), keys: ["use", "try"]);
        Assert.True(await r.Send(variant == "noRival" ? Choices() with { Options = [Path("use", 1)] } : Choices()));
        await Propose(r, false, "later", 1);
        await Propose(r, true, "now", 1);
        if (variant == "replacement") Assert.True(await r.Send(Choices(2)));
        await Propose(r, variant != "replacement", "later", variant == "other" ? 2 : 1);
        var next = await r.Open();
        Assert.Equal(!reopen, next.Verifying);
        Assert.Equal(reopen, r.Desk.Feedback.Contains("两次", StringComparison.Ordinal));
        if (reopen)
        {
            Assert.Null(r.Desk.Unclear);
            Assert.Equal(CallStatus.Committed, await r.Say(next.Turn, "确认这样做"));
            Assert.NotEqual("Admitted", r.Review.Stage);
            Assert.Equal(0, r.Count);
            Assert.Null(r.Values().Current);
            Assert.Empty(r.Values().Principles);
        }
    }

    /// <summary>退出循环时把一个普通注意位置留给其他机会，不能挤掉紧急刺激或扩大注意容量。</summary>
    /// <param name="urgent">重新选择前收到强刺激。</param>
    /// <returns>验证真实视野只包含获得一个有限位置的主题。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnePlaceMayBeUsedForAnUnnoticedAlternative(bool urgent)
    {
        await using var r = await Rig.Start(semantic: true, profile: CreateProfile() with { Breadth = 1 },
            keys: ["use", "try"]);
        Assert.True(await r.Send(Choices()));
        Assert.True(await r.Send(Rig.Signal(topic: "b", score: 10)));
        await Propose(r, false, "now", 1);
        await Propose(r, true, "later", 1);
        await Propose(r, true, "now", 1);
        Assert.Equal("a", Assert.Single(r.LastFocus.Selected).Topic);
        if (urgent) Assert.True(await r.Send(Rig.Signal(topic: "c", score: 99, actionable: false)));
        Assert.False((await r.Open()).Verifying);
        Assert.Equal(1, r.LastFocus.Width);
        var selected = Assert.Single(r.LastFocus.Selected);
        Assert.Equal(urgent ? "c" : "b", selected.Topic);
        Assert.Equal(urgent ? "Urgent" : "Normal", selected.Priority);
        Assert.Empty(r.Values().Recent);
        Assert.Equal(0, r.Count);
    }

    /// <summary>最后一次核对本人确实同意，应当仍能发起且只结算最后一次建议。</summary>
    /// <returns>核对发起轮号与本人原提议。重复读取不能消耗机会。</returns>
    [Fact]
    public async Task RealConfirmationStillWins()
    {
        await using var r = await Rig.Start(semantic: true, profile: CreateProfile(), keys: ["use", "try"]);
        Assert.True(await r.Send(Choices()));
        await Propose(r, false, "later", 1);
        await Propose(r, true, "now", 1);
        for (int i = 0; i < 4; i++) Assert.True((await r.Open()).Verifying);
        await r.Perform("确认这样做");
        var trade = Assert.Single(r.Values().Recent).Trade;
        Assert.Equal((2L, 3L), (trade.Turn, trade.FromTurn));
        Assert.Equal(1, r.Count);
        Assert.Null(r.Rule().Origin);
    }

    /// <summary>释放原焦点后仍由本人发起另一项新的打算，不能沿用旧建议的确认权。</summary>
    /// <returns>新一轮核对后才允许活动开始。</returns>
    [Fact]
    public async Task FreshChoiceGetsANewOpportunity()
    {
        await using var r = await Rig.Start(semantic: true, profile: CreateProfile(), keys: ["use", "try"]);
        Assert.True(await r.Send(Choices()));
        await Propose(r, false, "now", 1);
        await Propose(r, true, "later", 1);
        await Propose(r, true, "now", 1);
        await Propose(r, false, "now", 2);
        Assert.True((await r.Open()).Verifying);
        await r.Perform("确认这样做");
        var evidence = Assert.Single(r.Values().Recent);
        Assert.Equal((4L, 5L, "beta"), (evidence.Trade.Turn, evidence.Trade.FromTurn, evidence.Trade.Chosen.Need));
        Assert.Single(r.Values().Principles);
    }
}
