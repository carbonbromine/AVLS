// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：核实主动取舍的可比条件、本人刻度与无根据的结果。
// ============================================================================

using Avls.Framework;
using static Avls.Life.Mind.Tests.IdentityRig;
using static Avls.Life.Mind.Tests.ValueFormationRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;


/// <summary>只有本人实际有选择，且行动带来可核实的改变，才有依据形成原则。</summary>
public sealed class ValueFormationEvidenceTests
{
    /// <summary>预期、行动成功以及换掉的最新读数都不证明本人获益。</summary>
    /// <param name="direction">向上或向下追求。</param>
    /// <param name="delta">实际往目标方向改变的原始量，空表示无本人回执。</param>
    /// <param name="basis">证据类别。</param>
    /// <param name="change">缺口净缩小量。</param>
    /// <returns>检查真实发起定位、首次核对、重复核对及是否留下候选。</returns>
    [Theory]
    [InlineData(1, 40, "Progress", 40)]
    [InlineData(-1, 120, "Progress", 100)]
    [InlineData(-1, 0, "NotAdvanced", 0)]
    [InlineData(1, -5, "NotAdvanced", -5)]
    [InlineData(1, null, "Unverified", null)]
    public async Task OnlyPersonalProgressCanStartAPrinciple(int direction, int? delta, string basis, int? change)
    {
        var p = CreateProfile();
        var rule = ScaleRig.Rule with
        {
            Need = "alpha", Baseline = direction > 0 ? 100 : 200, Target = direction > 0 ? 200 : 100
        };
        var profile = p with
        {
            Criteria = [rule], Links = [p.Links[0] with { Relief = 0 }, p.Links[1] with { Topic = "b" }]
        };
        await using var r = await ScaleRig.Start(profile);
        Assert.True(await r.Send(ScaleRig.See(1, rule.Baseline, choices: [ScaleRig.Act(amount: 90 * direction)])));
        Assert.True(await r.Send(Rig.Signal(topic: "b") with { Options = [Path("try", 1)] }));
        await r.Open();
        var receipt = await ScaleRig.Attempt(r, rule.Baseline);
        var trade = Assert.IsType<ValueTrade>(r.Values().Current);
        Assert.Equal((r.Operation, "alpha", "beta"), (trade.OperationKey, trade.Chosen.Need, trade.Foregone.Need));
        if (delta.HasValue) Assert.True(await r.Send(ScaleRig.See(2, rule.Baseline + direction * delta.Value, receipt)));
        Assert.True(await r.Send(ScaleRig.See(3, rule.Target)));
        Assert.Empty(r.Values().Recent);
        await r.Reconcile();
        Assert.Null(r.Values().Current);
        var item = Assert.Single(r.Values().Recent);
        Assert.Equal(new ValueEvidence(trade, r.App.Now.Ticks, basis, change, null), item);
        await r.Reconcile();
        Assert.Equal(item, Assert.Single(r.Values().Recent));
        Assert.Equal(change > 0 ? 1 : 0, r.Values().Principles.Length);
        Assert.Empty(r.Person().Recent);
    }

    /// <summary>没有个人收益的同向尝试，次数再多也不应造出原则或悬念。</summary>
    /// <param name="status">受理后的真实业务结果。</param>
    /// <param name="basis">可报告的尝试性质。</param>
    /// <returns>确认没有生成候选或权重。</returns>
    [Theory]
    [InlineData("OK", "Unverified")]
    [InlineData("No", "Failed")]
    public async Task RepetitionByItselfIsInsufficient(string status, string basis)
    {
        var p = CreateProfile();
        await using var r = await Two(p with { Links = [p.Links[0], p.Links[1] with { Relief = 0 }] }, status);
        await r.Practice(false, 4);
        Assert.Empty(r.Values().Principles);
        Assert.Equal(4, r.Values().Recent.Length);
        Assert.All(r.Values().Recent, e => Assert.Equal((basis, (long?)null), (e.Basis, e.Change)));
        Assert.All(r.Decision().Conflicts, c => Assert.Equal("Open", c.Reason));
        Assert.Null(r.Decision().Naming);
    }

    /// <summary>按原始压力对称比较，只把唯一能确定的另一需要视作让步。</summary>
    /// <param name="left">第一项的压力。</param>
    /// <param name="right">第二项的压力。</param>
    /// <param name="eligible">是否应当保留取舍。</param>
    /// <returns>核对边界上下两侧。</returns>
    [Theory]
    [InlineData(29, 30, false)]
    [InlineData(30, 30, true)]
    [InlineData(30, 55, true)]
    [InlineData(55, 30, true)]
    [InlineData(30, 56, false)]
    [InlineData(56, 30, false)]
    public async Task OnlyComparablePressuresCount(int left, int right, bool eligible)
    {
        var p = CreateProfile();
        await using var r = await Two(p with
        {
            Needs = [p.Needs[0] with { Importance = left }, p.Needs[1] with { Importance = right }]
        });
        await r.Pick(1);
        Assert.Equal(eligible ? 1 : 0, r.Decision().Conflicts.Length);
        Assert.Equal(eligible ? 1 : 0, r.Values().Recent.Length);
        if (eligible) Assert.Equal("alpha", r.Rule().Pending!.Need);
    }

    /// <summary>没有对手、只有准备、不能唯一归因或活动没获准都不记取舍。</summary>
    /// <param name="condition">影响归因的一项条件。</param>
    /// <returns>核对真实尝试数与空白历史。</returns>
    [Theory]
    [InlineData("sole")]
    [InlineData("ambiguous")]
    [InlineData("prepares")]
    [InlineData("denied")]
    public async Task SpecificChoiceIsRequired(string condition)
    {
        var p = CreateProfile();
        if (condition == "ambiguous") p = p with { Links = [.. p.Links, p.Links[0] with { Option = "try" }] };
        await using var r = await Two(p);
        if (condition == "denied") await r.Driver.ExecuteAsync(new("probe.points"), new { amount = 0 });
        var item = condition == "prepares" ? Path("third", 1) with { Prepares = "try" } : Path("try", 1);
        Assert.True(await r.Send(Rig.Signal() with { Options = condition == "sole" ? [item] : [Path("use", 1), item] }));
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, item.Phrase));
        await r.At();
        await r.Reconcile();
        Assert.Equal(condition == "denied" ? 0 : 1, r.Count);
        Assert.Empty(r.Values().Recent);
        Assert.Empty(r.Values().Principles);
        Assert.Null(r.Values().Current);
    }
}
