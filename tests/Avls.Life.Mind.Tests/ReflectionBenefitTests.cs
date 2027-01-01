// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：使用两种方向和不同目标的真实变动证据，把能力把握与回报预期分开核对。
// ============================================================================

using Avls.Framework;
using static Avls.Life.Mind.Tests.ReflectionRig;
using static Avls.Life.Mind.Tests.ScaleRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>一次做成也可能只兑现一小部分。检查这会如何改变下一次打算，如何被之后的事实修正。</summary>
public sealed class ReflectionBenefitTests
{
    private static async Task Exchange(Rig r, int index, long before, long amount, long actual)
    {
        var offer = Act(phrase: "方法" + index, amount: amount);
        Assert.True(await r.Send(See(2 * index - 1, before, choices: [offer])));
        var open = await r.Open();
        Assert.Equal(CallStatus.Committed, await r.Say(open.Turn, offer.Phrase));
        await r.At(r.App.Now.Ticks);
        var prediction = Assert.IsType<YieldComparison>(r.Self().Current!.Yield);
        Assert.Null(prediction.Actual);
        Assert.True(await r.Send(See(2 * index, before + actual, new(r.Operation, "use", "origin", before, 0))));
        Assert.Null(r.Self().Current!.Yield!.Actual);
        await r.Reconcile();
        var sample = Assert.Single(r.Self().Recent, s => s.Aspect == "Shortfall" && s.OperationKey == r.Operation);
        Assert.Equal(prediction with { Actual = actual }, sample.Yield);
        await r.At(r.App.Now.Ticks + 2 * TimeSpan.TicksPerSecond);
    }

    /// <summary>两个陌生办法都成功但只兑现五分之一，第三项的预估与个人安排分开，成功信心仍能上升。</summary>
    /// <param name="direction">目标要求增加或减少。</param>
    /// <param name="gain">校准接受程度，零为同条件对照。</param>
    /// <returns>核对次数、剩余差距和调整后的风险。下一份如约兑现的反馈可以修正过度保守。</returns>
    [Theory]
    [InlineData(1, 80)]
    [InlineData(-1, 80)]
    [InlineData(1, 0)]
    [InlineData(-1, 0)]
    public async Task SuccessAndPayoffCanMoveInOppositeDirections(int direction, int gain)
    {
        var rule = direction > 0 ? Rule : Rule with { Baseline = 100, Target = 0 };
        await using var r = await Start(Calibrating(new(Adaptation: gain)) with { Criteria = [rule] });
        long start = rule.Baseline;
        await Exchange(r, 1, start, 50 * direction, 10 * direction);
        await Exchange(r, 2, start + 10 * direction, 50 * direction, 10 * direction);
        Assert.All(r.Self().Recent.Where(s => s.Aspect == "Shortfall"), s => Assert.Equal(80, s.Observed));
        await Exchange(r, 3, start + 20 * direction, 50 * direction, 50 * direction);
        var value = Assert.Single(r.Valuation.Choices);
        Assert.Equal(50L * direction, value.Delta);
        Assert.Equal(80L, Assert.Single(r.Valuation.Readings).Remaining);
        Assert.Equal(gain > 0, value.Confidence > 50);
        Assert.Equal(gain > 0, value.Risk > 0);
        Assert.Equal(gain > 0 ? 3 : 2, r.Agenda.Steps.Length);
        if (gain > 0)
        {
            Assert.InRange(direction * value.BudgetedDelta!.Value, 31, 39);
            Assert.Contains("做打算时先按", r.Used().Voice + r.Agenda.Voice);
        }
        else Assert.Null(value.BudgetedDelta);
        var first = r.Finding("Shortfall");
        Assert.Equal("progress", first.Need);
        Assert.Equal(2, first.Samples);
        await Exchange(r, 4, start + 70 * direction, 30 * direction, 30 * direction);
        var next = r.Finding("Shortfall");
        Assert.Equal(gain == 0 ? 0 : 1, next.Worsened);
        Assert.Equal(gain > 0, next.Adjustment < first.Adjustment);
        Assert.Equal(30L, Assert.Single(r.Valuation.Readings).Remaining);
        var after = await r.Open();
        if (gain > 0)
        {
            Assert.Contains("能不能做完", after.Text);
            Assert.Contains("把收获往少了算", after.Text);
        }
    }

    /// <summary>此前一种量纲的落差不能自动降低另一种量纲的预计回报，旧的具体成功记录仍然保留。</summary>
    /// <returns>核对两个目标在同一窗口的原始量、用于计划的量及按目标独立校准。</returns>
    [Fact]
    public async Task ADisappointmentDoesNotDevalueAnUnrelatedGoal()
    {
        var basis = Calibrating();
        var profile = basis with
        {
            Needs = [.. basis.Needs, new("other", "照顾另外一件事", 90, 80)],
            Links = [.. basis.Links, new("other", "probe", "b", 100, "try")],
            Criteria = [Rule, new("other", "probe", "b", "size", "大小", "份", 0, 100)]
        };
        await using var r = await Rig.Start(profile: profile, keys: ["use", "try"], metric: "level", secondMetric: "size");
        await Exchange(r, 1, 0, 50, 10);
        await Exchange(r, 2, 10, 50, 10);
        Assert.True(await r.Send(See(5, 20, choices: [Act(phrase: "陌生甲", amount: 50)])));
        Assert.True(await r.Send(new("b", 1, "我看清了另外一件事。", 55, Minute,
            [Act("try", amount: 50, phrase: "陌生乙")], Measure: new("size", 20))));
        await r.Open();
        var affected = r.Valuation.Choices.Single(x => x.Need == "progress");
        var separate = r.Valuation.Choices.Single(x => x.Need == "other");
        Assert.NotNull(affected.BudgetedDelta);
        Assert.Null(separate.BudgetedDelta);
        Assert.Equal(affected.Confidence, separate.Confidence);
        Assert.Equal(affected.Delta, separate.Delta);
        Assert.True(affected.Net < separate.Net);
        Assert.Equal(2, r.Count);
    }

    /// <summary>没有核对到的数量不会以零入样。做成的动作仍然可以学习完成把握。</summary>
    /// <returns>新预估没有无凭据的折扣。</returns>
    [Fact]
    public async Task NoReceiptDoesNotMeanNoBenefit()
    {
        await using var r = await Start(Calibrating());
        await r.Series(4);
        await r.Fresh(5);
        Assert.DoesNotContain(r.Used().Findings, f => f.Aspect == "Shortfall");
        Assert.Null(Assert.Single(r.Valuation.Choices).BudgetedDelta);
        Assert.Equal(4, r.Self().Retained);
    }
}
