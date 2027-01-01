// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：从相同机会隔离价值形成对目标和连续计划的影响，验证多个原则的拉力能相互抵消。
// ============================================================================

using Avls.Framework;
using static Avls.Life.Mind.Tests.IdentityRig;
using static Avls.Life.Mind.Tests.ValueFormationRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>让不同的初值、经历和手段分别变化，检查有界而且可解释的决策变化。</summary>
public sealed class ValueFormationDecisionTests
{
    /// <summary>起点没有两种现成价值。共同经历对随后一个从未做过的办法也有影响。</summary>
    /// <param name="gain">新原则采纳比例。</param>
    /// <param name="separate">原有价值是否只覆盖其中一项。</param>
    /// <returns>核对两种不同的先天分组，改变采纳率以及决定顺序。</returns>
    [Theory]
    [InlineData(100, false)]
    [InlineData(80, false)]
    [InlineData(0, false)]
    [InlineData(100, true)]
    [InlineData(0, true)]
    public async Task NewlyLearnedPriorityTransfersToAnotherRoute(int gain, bool separate)
    {
        var p = CreateProfile(gain);
        if (separate) p = p with { Identity = new(Values: [new("early", "原有追求", ["alpha"])]) };
        await using var r = await Two(p with
        {
            Needs = [.. p.Needs.Reverse()],
            Links = [.. p.Links, p.Links[1] with { Option = "third" }]
        }, reverse: true);
        await r.Practice(false);
        Assert.Single(r.Person().Positions, s => s.Value is not null);
        Assert.Empty(r.Person().Recent);
        Assert.Equal(-1, r.Rule().Priority);
        var o = await r.Offer(3, "third", "use");
        Assert.DoesNotContain(r.Purpose.Experience, s => s.Option == "third");
        // 上次缓解在新窗口才被本人感知，给曾经选过的一方留下一分劣势。
        Assert.Equal(new[] { 72, 71 }, r.LastFocus.Needs.Select(n => n.Strength));
        int points = 3 * gain / 100;
        var scores = r.Agenda.Goals.ToDictionary(g => g.Need, g => g.Score);
        Assert.Equal(2 * points - 1, scores["beta"] - scores["alpha"]);
        Assert.Equal(gain == 0 ? "alpha" : "beta", r.Agenda.Focus);
        Assert.Equal(gain > 0, r.Desk.CanName);
        Assert.Equal(CallStatus.Committed, await r.Say(o.Turn, "先等等"));
        Assert.Equal(-points, Assert.Single(r.Decision().Conflicts).Shift);
        Assert.Equal(gain > 0, r.Decision().Voice.Length > 0);
        Assert.Equal(2, r.Count);
    }

    /// <summary>两种需要的先后兼顾会留出下一次机会，处理完第二件后也不要求机械交替。</summary>
    /// <param name="gain">是否采纳新价值。</param>
    /// <returns>同一批输入、成功次数和需要读数下对照计划长度、受让方优先分与实际行动。</returns>
    [Theory]
    [InlineData(100)]
    [InlineData(0)]
    public async Task LeaveRoomUntilTheOtherNeedReallyBenefits(int gain)
    {
        await using var r = await Two(CreateProfile(gain));
        await r.Practice(true);
        Assert.Equal(1, r.Rule().Care);
        Assert.Null(r.Rule().Pending);
        Assert.True(await r.Send(Rig.Signal(version: 5) with
        {
            Options = [Path("use", 5) with { Repeatable = true }, Path("try", 5) with { Repeatable = true }]
        }));
        await r.Open();
        Assert.Equal(gain == 0 ? 6 : 1, r.Agenda.Steps.Length);
        Assert.Equal(gain == 0 ? "Repeat" : "LeaveRoom", r.Agenda.Route);
        await r.Perform(Path("use", 5).Phrase);
        var due = r.Rule().Pending!;
        Assert.Equal(("beta", r.Operation), (due.Need, due.OperationKey));
        await r.At(r.App.Now.Ticks + Gap);
        await r.Offer(6);
        Assert.Equal(5, r.Count);
        await r.Perform(Path("try", 6).Phrase);
        var point = Assert.Single(r.Decision().Conflicts);
        Assert.Equal("Return", point.Reason);
        Assert.Equal(gain == 0 ? 0 : -5, point.Shift);
        Assert.Equal(due.OperationKey, r.Values().Recent[^1].ReturnedFor);
        Assert.Null(r.Rule().Pending);
        Assert.Equal(6, r.Count);
    }

    /// <summary>对于三种需要，独立习得的两项原则可能在共同需要上正好相反。</summary>
    /// <param name="reverse">交换插件和关联声明顺序。</param>
    /// <returns>核对相抵、受益和让位方向，以及并列时一次行动不应产生多个新原则。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IndependentPrinciplesCanDisagree(bool reverse)
    {
        var p = CreateProfile();
        var profile = p with
        {
            Needs = [.. p.Needs, p.Needs[0] with { Key = "gamma", Wish = "顾及第三件事" }],
            Links = [.. p.Links, p.Links[0] with { Option = "third", Need = "gamma" }]
        };
        if (reverse) profile = profile with { Links = [.. profile.Links.Reverse()] };
        await using var r = await Two(profile, reverse: reverse);
        for (int i = 0; i < 2; i++)
        {
            await r.Pick(2 * i + 1, "use", "use", "try");
            await r.Pick(2 * i + 2, "third", "third", "use");
            await r.At((i + 1) * (Day + Gap));
        }
        // 先让上次结果进入主观体验，再等需要自然恢复，确保两个对手同等迫切。
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Offer(5)).Turn, "先等等"));
        await r.At(r.App.Now.Ticks + TimeSpan.TicksPerMinute);
        var before = r.Values();
        Assert.Equal(2, before.Principles.Length);
        await r.Pick(6, "use", "third", "use", "try");
        Assert.All(r.LastFocus.Needs, n => Assert.Equal(72, n.Strength));
        Assert.Equal(3, r.Decision().Conflicts.Length);
        Assert.All(profile.Needs, n => Assert.Contains(n.Wish, r.Decision().Voice));
        Assert.Null(r.Decision().Naming);
        Assert.Equal(new ValueAdjustment[] { new("alpha", 2, 0, true), new("beta", 1, -3, false), new("gamma", 1, 3, false) },
            r.Decision().Adjustments);
        Assert.Equal(before.Recent, r.Values().Recent);
        Assert.Equal(before.Principles.Select(p => p.Revision), r.Values().Principles.Select(p => p.Revision));
        Assert.Equal(5, r.Count);
    }

    /// <summary>在另一种两难、一条路、明确身体急迫时，不把特定新原则扩展到无关决定。</summary>
    /// <param name="context">改变眼前的比较条件。</param>
    /// <returns>历史完整保留，新情形没有得到旧偏移。</returns>
    [Theory]
    [InlineData("other")]
    [InlineData("sole")]
    [InlineData("acute")]
    public async Task ConditionedValueDoesNotOverrideOtherCircumstances(string context)
    {
        var p = CreateProfile();
        await using var r = await Two(p with
        {
            Needs = [.. p.Needs, p.Needs[0] with { Key = "gamma", Wish = "第三件事" }],
            Links = [.. p.Links, new("gamma", "probe", "a", 100, "third", 1), new("beta", "probe", "c", 100)]
        });
        await r.Practice(false);
        var former = r.Rule();
        if (context == "acute")
            Assert.True(await r.Send(Rig.Signal(topic: "c", score: 100, actionable: false) with { Tone = -80 }));
        string[] choices = context switch { "other" => ["try", "third"], "sole" => ["try"], _ => ["use", "try"] };
        await r.Pick(3, "try", choices);
        Assert.Equal(context == "acute", r.Decision().Guarded);
        Assert.Empty(r.Decision().Adjustments);
        Assert.Null(r.Decision().Naming);
        Assert.Equal(former, r.Values().Principles.Single(p => p.Left == "alpha"));
        Assert.Equal(context == "other" ? 2 : 1, r.Values().Principles.Length);
    }
}
