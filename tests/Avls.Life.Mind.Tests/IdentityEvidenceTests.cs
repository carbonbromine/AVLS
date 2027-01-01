// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：锁定取舍与真实结果的关系，排除没有比较条件、含混或未执行的假证据。
// ============================================================================

using Avls.Framework;
using static Avls.Life.Mind.Tests.IdentityRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>从决策输入到本人核对的真实终态检查归因。</summary>
public sealed class IdentityEvidenceTests
{
    /// <summary>有目标刻度时只看本人缺口实际变化。预报、做成和外界变化均不能冒充进展。</summary>
    /// <param name="sign">目标方向。</param>
    /// <param name="delta">本次沿目标方向的变动，允许缺失、反向和越过目标。</param>
    /// <param name="basis">期望的证据种类。</param>
    /// <param name="change">缺口的有效缩小量。</param>
    /// <returns>验证替换当前可见量、重复核对均不改变已签发的原始结果。</returns>
    [Theory]
    [InlineData(1, 50, "Progress", 50)]
    [InlineData(-1, 40, "Progress", 40)]
    [InlineData(1, 120, "Progress", 100)]
    [InlineData(1, 0, "NotAdvanced", 0)]
    [InlineData(-1, -5, "NotAdvanced", -5)]
    [InlineData(1, null, "Unverified", null)]
    public async Task OnlyPersonalProgressSupportsAValue(int sign, int? delta, string basis, int? change)
    {
        var p = Pair(relief: 0);
        var rule = ScaleRig.Rule with { Need = "alpha", Baseline = sign > 0 ? 0 : 100, Target = sign > 0 ? 100 : 0 };
        var profile = p with { Criteria = [rule], Links = [p.Links[0], p.Links[1] with { Topic = "b" }] };
        await using var r = await ScaleRig.Start(profile);
        Assert.True(await r.Send(ScaleRig.See(1, rule.Baseline, choices: [ScaleRig.Act(amount: 90 * sign)])));
        Assert.True(await r.Send(Rig.Signal(topic: "b") with { Options = [Path("try", 1)] }));
        await r.Open();
        var receipt = await ScaleRig.Attempt(r, rule.Baseline);
        var original = Assert.IsType<IdentityOrigin>(r.Person().Current);
        Assert.Equal(r.Operation, original.OperationKey);
        Assert.Equal("beta", original.Alternative!.Need);
        if (delta.HasValue) Assert.True(await r.Send(ScaleRig.See(2, rule.Baseline + sign * delta.Value, receipt)));
        Assert.True(await r.Send(ScaleRig.See(3, rule.Target)));
        Assert.Empty(r.Person().Recent);
        await r.Reconcile();
        Assert.Null(r.Person().Current);
        var entry = Assert.Single(r.Person().Recent);
        Assert.Equal(original, entry.Origin);
        Assert.Equal(basis, entry.Basis);
        Assert.Equal((long?)change, entry.Change);
        Assert.Equal(1, r.Axis("alpha").Chosen);
        Assert.Equal(1, r.Axis().Passed);
        Assert.Equal(change > 0 ? 1 : 0, r.Axis("alpha").Supported);
        Assert.Equal(change > 0 ? 1 : 0, r.Axis().Opposed);
        await r.Reconcile();
        Assert.Equal(entry, Assert.Single(r.Person().Recent));
    }

    /// <summary>有确实尝试但没有收获时可以注意到自己一再这样选，不能学到“有益”或贬低另一边。</summary>
    /// <param name="result">实际执行结果。</param>
    /// <param name="basis">行为证据说明。</param>
    /// <returns>核对跨期的自我描述和稳定性。</returns>
    [Theory]
    [InlineData("OK", "Unverified")]
    [InlineData("No", "Failed")]
    public async Task AttemptsWithoutBenefitOnlyDescribeBehavior(string result, string basis)
    {
        await using var r = await Two(Pair(relief: 0), result);
        for (int i = 1; i <= 3; i++)
        {
            await r.Pick(i);
            await r.At(i * Day);
        }
        Assert.Equal(3, r.Person().Recent.Length);
        Assert.All(r.Person().Recent, e => { Assert.Equal(basis, e.Basis); Assert.Null(e.Change); });
        Assert.Equal(3, r.Axis().Chosen);
        Assert.Equal(3, r.Axis("alpha").Passed);
        Assert.All(r.Person().Positions, p => Assert.Equal((0L, 0L, 0, 0), (p.Supported, p.Opposed, p.Recent, p.Core)));
        Assert.Contains("说不准", r.Chosen().Voice);
    }

    /// <summary>没有实际选择、归属不唯一、其他方向并列、差距过大，或同一价值下两项需要均不能推断轻重。</summary>
    /// <param name="kind">不能形成对照的原因或有效边界。</param>
    /// <param name="valid">是否可以比较。</param>
    /// <returns>核对真实执行一次与形成价值取舍一次的区别。</returns>
    [Theory]
    [InlineData("only", false)]
    [InlineData("ambiguous", false)]
    [InlineData("tie", false)]
    [InlineData("weak", false)]
    [InlineData("same", false)]
    [InlineData("edge", true)]
    [InlineData("stronger", true)]
    public async Task OpportunityIsRequired(string kind, bool valid)
    {
        var p = kind == "same" ? Pair(new(Values: [new("together", "把两头顾好", ["alpha", "beta"])])) : Pair();
        if (kind == "ambiguous") p = p with { Links = [.. p.Links, p.Links[0] with { Option = "try" }] };
        if (kind == "tie") p = p with { Needs = [.. p.Needs, p.Needs[0] with { Key = "other" }],
            Links = [.. p.Links, p.Links[0] with { Need = "other", Option = "third" }] };
        if (kind is "weak" or "edge" or "stronger")
            p = p with { Needs = [p.Needs[0] with { Importance = kind == "weak" ? 46 : kind == "edge" ? 47 : 100 },
                p.Needs[1]] };
        await using var r = await Two(p);
        string[] keys = kind switch { "only" => ["try"], "tie" => ["use", "try", "third"], _ => ["use", "try"] };
        await r.Pick(1, "try", keys);
        Assert.Equal(1, r.Count);
        Assert.Equal(valid ? 1 : 0, r.Person().Recent.Length);
        Assert.Equal(valid ? 2 : 0, r.Person().Positions.Sum(p => p.Periods));
    }

    /// <summary>准备动作不能先收获未来才会有的价值。资源不足也不能当作个人的取向。</summary>
    /// <param name="blocked">资源拦截或只提供间接准备。</param>
    /// <returns>实际执行次数与自我认识分别核验。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NeitherPreparationNorDeniedParticipationProvesPreference(bool blocked)
    {
        await using var r = await Two();
        if (blocked) await r.Driver.ExecuteAsync(new("probe.points"), new { amount = 0 });
        var item = blocked ? Path("try", 1) : Path("third", 1) with { Prepares = "try" };
        Assert.True(await r.Send(Rig.Signal() with { Options = [Path("use", 1), item] }));
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, item.Phrase));
        await r.At();
        await r.Reconcile();
        Assert.Equal(blocked ? 0 : 1, r.Count);
        Assert.Empty(r.Person().Recent);
        Assert.Null(r.Person().Current);
    }

    /// <summary>原始感受越过保护线时不根据被迫的取舍给人定性。缓解后自动恢复长期偏好。</summary>
    /// <param name="tone">真正入选的感受。</param>
    /// <returns>两个相邻强度只在保护边界上改变是否采纳。</returns>
    [Theory]
    [InlineData(-79)]
    [InlineData(-80)]
    [InlineData(-99)]
    public async Task AcuteDiscomfortIsNotPersonality(int tone)
    {
        var p = Pair(new(Values: [new("a", "第一件事", ["alpha"]), new("b", "第二件事", ["beta"], 12)]));
        await using var r = await Two(p with { Links = [.. p.Links, new("alpha", "probe", "c", 100)] });
        Assert.True(await r.Send(Rig.Signal(topic: "c", score: 100, actionable: false, life: Gap) with { Tone = tone }));
        await r.Pick(1);
        Assert.Equal(tone <= -80, r.Chosen().Guarded);
        Assert.Equal(tone <= -80 ? "alpha" : "beta", r.Agenda.Focus);
        Assert.Equal(tone <= -80 ? 0 : 1, r.Person().Recent.Length);
        await r.Pick(2);
        Assert.False(r.Chosen().Guarded);
        Assert.Equal("beta", r.Agenda.Focus);
        Assert.Equal(12, r.Axis("b").Anchor);
    }
}
