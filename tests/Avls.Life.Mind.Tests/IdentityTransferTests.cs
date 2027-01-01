// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：分离抽象价值、尝新风格与具体方法的熟练度，验证能迁移的范围。
// ============================================================================

using Avls.Framework;
using static Avls.Life.Mind.Tests.IdentityRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>以从未出现过的新做法和关联需要验证跨情境迁移。</summary>
public sealed class IdentityTransferTests
{
    /// <summary>同一价值下的其他需要可以承接偏好，不能凭空继承具体手段的成功经验。</summary>
    /// <param name="shared">新需要与原需要是否共享较高层的价值。</param>
    /// <returns>核对同样压力下新需要的优先级和学习来源。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RelatedNeedsShareValuesWithoutSharingSkills(bool shared)
    {
        string[] bundle = shared ? ["beta", "gamma"] : ["beta"];
        PersonalValue[] values = [new("a", "照看身边", ["alpha"]), new("b", "发展自己", bundle)];
        var p = Pair(new(Influence: 100, Values: values));
        var config = p with
        {
            Needs = [.. p.Needs, p.Needs[1] with { Key = "gamma", Wish = "另一种成长" }],
            Links = [.. p.Links, new("gamma", "probe", "a", 100, "third", 1)]
        };
        await using var r = await Two(config);
        // 装配方事后修改传入数组不构成新的成长经历，也不能改变映射。
        bundle[0] = "alpha";
        values[1] = new("x", "换了个人", ["alpha"], 12);
        await r.Pick(1);
        await r.Pick(2);
        await r.Offer(3, "use", "third");
        var goals = r.Agenda.Goals;
        int difference = goals.Single(g => g.Need == "gamma").Score - goals.Single(g => g.Need == "alpha").Score;
        Assert.Equal(r.Axis("b").Applied * (shared ? 2 : 1), difference);
        Assert.DoesNotContain(r.Purpose.Experience, x => x.Option == "third");
        Assert.Contains("发展自己", r.Desk.Prospects);
        await r.Perform(Path("third", 3).Phrase);
        Assert.Equal(shared ? 3 : 2, r.Axis("b").Chosen);
        Assert.Equal(shared ? 3 : 2, r.Person().Recent.Length);
        Assert.Equal(0L, r.Axis(null).Chosen);
    }

    /// <summary>新旧方法必须同场出现。改名保持熟悉，尝新倾向仅在同一需要下改变方法排序。</summary>
    /// <param name="explore">经历偏向接连尝试新路还是沿用熟悉办法。</param>
    /// <param name="influence">本人对学来倾向的采纳程度。</param>
    /// <returns>与零采纳组对照，验证排序变化及行为与价值证据的隔离。</returns>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 100)]
    [InlineData(true, 0)]
    [InlineData(true, 100)]
    public async Task StyleTransfersToAnotherMethodButDoesNotInventAValue(bool explore, int influence)
    {
        string[] keys = ["use", "try", "third", "zero"];
        var p = Pair(new(Influence: influence));
        var config = p with { Needs = [p.Needs[0]], Links = keys.Select(k => p.Links[0] with { Option = k }).ToArray() };
        await using var r = await Rig.Start(profile: config, keys: keys);
        await r.Pick(1, "use");
        Assert.Empty(r.Person().Recent);
        await r.Pick(2, explore ? "try" : "use");
        await r.Pick(3, explore ? "third" : "use", "use", "third");
        Assert.All(r.Person().Recent, e =>
        {
            Assert.Null(e.Origin.Alternative);
            Assert.Equal(!explore, e.Origin.Choice.Known);
            Assert.Equal(explore, e.Origin.Method!.Known);
        });
        Assert.Equal(0, r.Axis("alpha").Periods);
        Assert.Equal(explore ? 1 : -1, Math.Sign(r.Axis(null).Recent));
        string newKey = explore ? "zero" : "try";
        await r.Offer(4, "use", newKey);
        bool suggestNew = influence > 0 ? explore : !explore;
        Assert.Equal(Path(suggestNew ? newKey : "use", 4).Phrase, Assert.Single(r.Agenda.Steps));
        Assert.Equal("alpha", r.Agenda.Focus);
        Assert.Equal(CallStatus.Committed, await r.Say(r.Seen.Turn, "先等等"));
        Assert.Equal(influence > 0, r.Chosen().Voice.Contains("熟悉", StringComparison.Ordinal));
        Assert.Equal(3, r.Count);
    }

    /// <summary>有个明显不合适的新办法而沿用老办法，并不能说明求稳。主动选择较弱的路仍有信息。</summary>
    /// <param name="relevance">新手段的相关程度，折算后恰好低二十五或二十六分。</param>
    /// <param name="chosen">实际使用的方法。</param>
    /// <param name="observations">可以用于认识自己的选择次数。</param>
    /// <returns>核对方法差异有可比较的真实来源。</returns>
    [Theory]
    [InlineData(65, "use", 0)]
    [InlineData(66, "use", 1)]
    [InlineData(65, "try", 1)]
    public async Task ATokenAlternativeDoesNotShowResistanceToChange(int relevance, string chosen, int observations)
    {
        var p = Pair();
        var config = p with { Needs = [p.Needs[0]], Links = [
            p.Links[0] with { Relief = 0 }, p.Links[1] with { Need = "alpha", Relevance = relevance }] };
        await using var r = await Two(config);
        await r.Pick(1, "use", "use");
        await r.Pick(2, chosen);
        Assert.Equal(2, r.Chosen().Options.Length);
        Assert.Equal(72, r.Chosen().Options.Single(o => o.Known).Pressure);
        Assert.Equal(relevance == 65 ? 46 : 47, r.Chosen().Options.Single(o => !o.Known).Pressure);
        Assert.Equal(observations, r.Person().Recent.Length);
        Assert.Equal(observations, r.Axis(null).Periods);
        Assert.Equal(0, r.Axis("alpha").Periods);
    }

    /// <summary>初始人格不会被重写。近期取舍可以同它产生张力，经历淡出后真正稳定的改变仍有影响。</summary>
    /// <param name="gain">是否将后天学习投入选择。</param>
    /// <returns>核验冲突表达、偏好构成和证据消退。</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task StartingAnchorAndAcquiredSelfStayDistinct(int gain)
    {
        var profile = Pair(new(4, 2, gain, Values: [new("left", "照管周围", ["alpha"]),
            new("right", "试着迈出一步", ["beta"], -7)]));
        await using var r = await Two(profile);
        await r.Pick(1);
        await r.Pick(2);
        var p = r.Axis("right");
        Assert.True(p.Tension);
        Assert.Equal(-7 + gain * p.Recent / 100, p.Applied);
        await r.At(Day);
        await r.Pick(3);
        Assert.Equal(gain > 0, r.Chosen().Voice.Length > 0);
        if (gain > 0)
        {
            Assert.Contains("最近", r.Chosen().Voice);
            Assert.DoesNotContain("以前常", r.Chosen().Voice);
            Assert.Contains("看得那么重", r.Chosen().Voice);
        }
        await r.At(6 * Day);
        Assert.Empty(r.Person().Recent);
        var aged = r.Axis("right");
        Assert.Equal((-7, 3, 0, -7 + gain * 3 / 100, false),
            (aged.Anchor, aged.Core, aged.Recent, aged.Applied, aged.Tension));
    }

    /// <summary>反复在一天内使用同一种方法，仅说明行为倾向。很久以前用过的做法不再算熟悉。</summary>
    /// <returns>检查跨方法判断随原始经验过期。</returns>
    [Fact]
    public async Task ExpiredFamiliarityCannotSupportFreshMethodEvidence()
    {
        var p = Pair();
        await using var r = await Two(p with { Planning = new(MemoryDays: 2), Needs = [p.Needs[0]],
            Links = [p.Links[0], p.Links[1] with { Need = "alpha" }] });
        await r.Pick(1, "use");
        await r.Pick(2, "use");
        Assert.Single(r.Person().Recent);
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, "先等等"));
        await r.At(3 * Day);
        await r.Pick(3);
        Assert.All(r.Chosen().Options, o => Assert.False(o.Known));
        Assert.Single(r.Person().Recent);
        Assert.Equal(0, r.Axis(null).Applied);
    }
}
