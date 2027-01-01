// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：核验原时间判断、可解释的离开时长、独立结算和新排程预留，测试估计与权限的边界。
// ============================================================================

using Avls.Framework;
using static Avls.Life.Mind.Tests.ReflectionRig;
using static Avls.Life.Mind.Tests.PortfolioRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>真实项目、实测投入和未知用时分别检验，不允许追认早先没有的知识。</summary>
public sealed class ReflectionTimeTests
{
    private static async Task<ResumptionView> Delay(Rig r, int index)
    {
        var prior = await r.Park(index);
        await r.At(prior.At + Minute);
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, Name(index)));
        Assert.Equal("Resumed", r.Review.Stage);
        Assert.Equal(prior.OperationKey, r.Self().Current!.OperationKey);
        await r.Finish(prior.Remaining);
        return prior;
    }

    /// <summary>两次自愿离开各一分钟后，下一次排程需要留量。额外时间只影响计划，不能伪造投入、提前工作或延长有效期。</summary>
    /// <param name="gain">零作为对照。</param>
    /// <returns>核验原判断、本人后果、实际业务时间、未来排程和分段接回。</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(80)]
    public async Task VoluntaryDelayChangesTheGapBetweenFutureSteps(int gain)
    {
        await using var r = await Start([1, 1, 8, 8], reflection: new(Adaptation: gain));
        for (int i = 0; i < 2; i++)
        {
            var prior = await Delay(r, i);
            var sample = Assert.Single(r.Self().Recent, s => s.OperationKey == prior.OperationKey && s.Aspect == "Overrun");
            Assert.Equal(prior.FromTurn, sample.FromTurn);
            Assert.Equal((Minute, Minute, Minute), (sample.Expected, sample.Spent, sample.Away));
            Assert.Equal((0, 100, "Accounted"), (sample.Prediction, sample.Observed, sample.Basis));
            Assert.All(r.Book().Finished, x => Assert.Equal(Minute, x.Effort));
            Assert.Equal(0, r.Used().Reserve);
        }
        var left = await r.Park(2);
        Assert.Equal(gain > 0, r.Used().Reserve >= 12);
        var right = await r.Park(3);
        var plan = await r.Wait();
        var first = plan.Order[0];
        var last = plan.Order[1];
        Assert.Equal(2, plan.Order.Length);
        Assert.Equal(2 * Second + (first.Finish - first.Start) * r.Used().Reserve / 100, last.Start - first.Finish);
        Assert.Equal(left.Remaining, first.Finish - first.Start);
        Assert.Equal(right.Remaining, last.Finish - last.Start);
        Assert.Equal(left.LatestStart, r.One(2).Work.LatestStart);
        Assert.Equal(right.LatestStart, r.One(3).Work.LatestStart);
        Assert.Equal(2, r.Book().Finished.Length);
        Assert.All(r.Group().Pending, p => Assert.Equal(10 * Second, p.Work.Saved));
    }

    /// <summary>原尝试搁置时没有先验。学习两次后才接回，结算仍须与最初判断比较。</summary>
    /// <returns>完成时的预测不受中途另外两次成功污染。</returns>
    [Fact]
    public async Task FrozenEstimateSurvivesNewerBeliefs()
    {
        await using var r = await Start([5, 1, 1], reflection: new());
        var original = await r.Park(0);
        for (int i = 1; i <= 2; i++)
        {
            await r.Begin(i);
            await r.Finish(Minute);
        }
        var next = await r.Open();
        Assert.Contains("低估", next.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(next.Turn, Name(0)));
        var active = Assert.IsType<SelfForecast>(r.Self().Current);
        Assert.Equal((original.OperationKey, original.FromTurn, 50), (active.OperationKey, active.FromTurn, active.Confidence));
        Assert.True(r.Finding("TimedCompletion").Adjustment > 0);
        await r.Finish(original.Remaining);
        var evidence = Assert.Single(r.Self().Recent, s => s.OperationKey == original.OperationKey &&
            s.Aspect == "TimedCompletion");
        Assert.Equal(50, evidence.Prediction);
        Assert.Equal(3, r.Book().Finished.Length);
    }

    /// <summary>未计量的交接如果有额外空档，就不能武断地归给个人。计量已核准时忽略核对延迟。</summary>
    /// <param name="measured">是否确有归属到原操作的用时。</param>
    /// <returns>即便核对滞后，计量明确的原变动及实际成功仍能学习。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnexplainedWaitIsNeverTaughtAsPersonalDelay(bool measured)
    {
        await using var r = await ScaleRig.Start(Calibrating());
        Assert.True(await r.Send(ScaleRig.See(1, 0, choices: [ScaleRig.Act(effort: Minute)])));
        await r.Open();
        var pending = await ScaleRig.Attempt(r, 0);
        await r.At(4 * Minute);
        if (measured)
            Assert.True(await r.Send(ScaleRig.See(2, 10, pending with { EffortTicks = 90 * Second })));
        await r.Reconcile();
        var samples = r.Self().Recent;
        Assert.Equal(100, Assert.Single(samples, s => s.Aspect == "TimedCompletion").Observed);
        if (measured)
        {
            var time = Assert.Single(samples, s => s.Aspect == "Overrun");
            Assert.Equal(("Measured", 50, 90 * Second), (time.Basis, time.Observed, time.Spent));
        }
        else Assert.Single(samples);
    }

    /// <summary>没有预估时长时，成功与未知用时分别保留。</summary>
    /// <returns>没有把后见的耗时或预期收益当作原时间判断。</returns>
    [Fact]
    public async Task UnknownDurationLeavesNoTimingPrediction()
    {
        await using var r = await ScaleRig.Start(Calibrating());
        await r.Series(3);
        Assert.Equal(3, r.Self().Retained);
        Assert.All(r.Self().Recent, s => Assert.Equal("Completion", s.Aspect));
        Assert.Equal(0, r.Used().Reserve);
    }
}
