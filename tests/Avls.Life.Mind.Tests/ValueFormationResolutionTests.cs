// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：验证原则与人格的重合、分歧和途中再次权衡。
// ============================================================================

using Avls.Framework;
using Avls.Life.Dm;
using static Avls.Life.Mind.Tests.IdentityRig;
using static Avls.Life.Mind.Tests.ValueFormationRig;

namespace Avls.Life.Mind.Tests;


/// <summary>用同样的机会核实原取向与新经验怎样共同影响行为。</summary>
public sealed class ValueFormationResolutionTests
{
    /// <summary>同一方向已进入两个原有价值，取舍分数不能重复叠加。</summary>
    /// <param name="gain">原有价值采用的学习比例。</param>
    /// <returns>核实抵扣后的目标分数。</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    [InlineData(100)]
    public async Task AlignedLearningHasOneSymmetricContribution(int gain)
    {
        await using var r = await Two(Pair(new(7, 2, gain)) with { Formation = new(100) });
        await r.Practice(false);
        var o = await r.Offer(3);
        int inherited = r.Axis().Applied;
        Assert.Equal(-inherited, r.Axis("alpha").Applied);
        int expected = Math.Max(3, inherited);
        var scores = r.Agenda.Goals.ToDictionary(g => g.Need, g => g.Score);
        Assert.Equal(2 * expected - 1, scores["beta"] - scores["alpha"]);
        Assert.Equal(CallStatus.Committed, await r.Say(o.Turn, "先等等"));
        var c = Assert.Single(r.Decision().Conflicts);
        Assert.Equal(-2 * inherited, c.Prior);
        Assert.Equal(-3, c.Proposed);
        Assert.Equal(-Math.Min(3, inherited), c.Overlap);
        Assert.Equal(inherited - expected, c.Shift);
        Assert.All(r.Decision().Adjustments, p => Assert.False(p.Divided));
    }

    /// <summary>遇上原有轻重与新经验相反的场合，保留原来的分量，减少自动连续投入。</summary>
    /// <param name="gain">新原则是否参与。</param>
    /// <returns>观察矛盾、自述及自动安排，确认没有代为行动。</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task ARealDisagreementShortensTheCommitment(int gain)
    {
        var p = Pair(new(7, 2, 0, Values: [new("one", "先顾手头", ["alpha"], 6),
            new("two", "另有期待", ["beta"])]));
        await using var r = await Two(p with { Formation = new(gain) });
        await r.Practice(false);
        Assert.True(await r.Send(Rig.Signal(version: 3) with
        {
            Options = [Path("use", 3) with { Repeatable = true }, Path("try", 3) with { Repeatable = true }]
        }));
        var o = await r.Open();
        Assert.Equal(gain == 0 ? "Repeat" : "LeaveRoom", r.Agenda.Route);
        Assert.Equal("alpha", r.Agenda.Focus);
        Assert.Equal(CallStatus.Committed, await r.Say(o.Turn, "先等等"));
        var c = Assert.Single(r.Decision().Conflicts);
        Assert.Equal((6, 0, gain == 0 ? 0 : -3), (c.Prior, c.Overlap, c.Shift));
        Assert.All(r.Decision().Adjustments, p => Assert.Equal(gain > 0, p.Divided));
        Assert.Equal(gain > 0, r.Decision().Voice.Contains("平时", StringComparison.Ordinal));
        Assert.Equal(6, r.Axis("one").Anchor);
        Assert.Equal(2, r.Count);
    }

    /// <summary>同一需要有强弱两条路时，不能忽略实际最强的对手来拼凑可比性。</summary>
    /// <returns>在决策时看见真实竞争，发起明显较弱的做法时不强行归因。</returns>
    [Fact]
    public async Task WeakVariantsCannotManufactureEvidence()
    {
        var p = CreateProfile();
        var profile = p with { Needs = [.. p.Needs.Select(n => n with { Importance = 100 })],
            Links = [.. p.Links, p.Links[0] with { Source = "probe", Topic = "b", Relevance = 45 },
                p.Links[1] with { Option = "third", Relevance = 45 }] };
        await using var r = await Two(profile);
        Assert.True(await r.Send(Rig.Signal(topic: "b") with { Options = [Path("use", 9)] }));
        await r.Pick(1, "third", "use", "try", "third");
        Assert.Equal(4, r.Decision().Options.Length);
        var c = Assert.Single(r.Decision().Conflicts);
        Assert.Equal((100, 100), (c.LeftPressure, c.RightPressure));
        Assert.Empty(r.Values().Recent);
    }

    /// <summary>途中再考虑使用相同的价值分量，不因继续前一项投入多记一笔。</summary>
    /// <returns>同一人自主违背偏好去做另一项，再检查途中机会成本的压力差。</returns>
    [Fact]
    public async Task InProgressComparisonDoesNotRevote()
    {
        // 两次成功还会改变方法熟练度。两次独立运行只改原则采纳，比较差值以隔离这种影响。
        int prior = await Reconsider(0);
        Assert.True(prior > 0);
        Assert.Equal(6, await Reconsider(100) - prior);
    }

    private static async Task<int> Reconsider(int gain)
    {
        var p = WatchRig.Profile;
        var profile = p with
        {
            Needs = [.. p.Needs.Select(n => n with { Importance = 70, Initial = 100, Rise = TimeSpan.FromMinutes(1) })],
            Links = [.. p.Links.Select(l => l with { Relevance = 100, Relief = 1 })],
            Reflection = new(Adaptation: 0), Identity = new(7, 2, 0), Formation = new(gain)
        };
        await using var r = await WatchRig.Start(profile: profile, begin: false, life: 4 * Day);
        for (int i = 1; i <= 2; i++)
        {
            Assert.True(await r.Send(WatchRig.Alternative(version: i)));
            await r.Open();
            await r.Perform(WatchRig.Other);
            await r.At(i * Day);
        }
        Assert.Equal(-1, r.Rule().Priority);
        Assert.True(await r.Send(WatchRig.Alternative(version: 3)));
        var start = await r.Open();
        Assert.Equal(CallStatus.Committed, await r.Say(start.Turn, WatchRig.First));
        await r.At(2 * Day);
        await r.Reconcile();
        Assert.Equal("Running", r.Review.Stage);
        var former = r.Values().Current;
        Assert.NotNull(former);
        await r.At(2 * Day + 10 * WatchRig.Second);
        Assert.True(await r.Send(WatchRig.Alternative(version: 4, salience: 100)));
        var response = await r.Driver.ExecuteAsync(new("lc.dm.observe_action"));
        var review = Assert.IsType<WatchMoment>(response.Result.ReadAs<ActionObservation>().Moment);
        Assert.Equal("b", review.Best!.Other.Need);
        Assert.Equal(CallStatus.Committed, await r.Say(review.Turn, ActionChoice.Continue));
        Assert.True(r.Decision().Watching);
        Assert.Null(r.Decision().Naming);
        Assert.Equal(-3 * gain / 100, Assert.Single(r.Decision().Conflicts).Shift);
        Assert.Equal(former, r.Values().Current);
        Assert.Equal(2, r.Values().Recent.Length);
        return review.Best.Other.Pressure - review.Current!.Pressure;
    }
}
