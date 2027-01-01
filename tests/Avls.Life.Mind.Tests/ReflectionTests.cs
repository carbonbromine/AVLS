// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：用新动作、相反结局、切换情境和过期边界核对自评的来源、跨项迁移和可撤销性。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using static Avls.Life.Mind.Tests.ReflectionRig;
using static Avls.Life.Mind.Tests.ScaleRig;

namespace Avls.Life.Mind.Tests;

/// <summary>检验反思如何随经历形成，又如何在证据不足或出现反例时收敛。</summary>
public sealed class ReflectionTests
{
    /// <summary>同样的两次亲历能够向两个方向校准。第三项从未尝试，也没有伪造具体成败经验。</summary>
    /// <param name="outcome">业务方实际交付的稳定结果。</param>
    /// <param name="sign">校准方向。</param>
    /// <param name="prior">本人最初倾向。</param>
    /// <returns>核实同类新选择的估计、当时语言、后续的复检以及独立原键。</returns>
    [Theory]
    [InlineData("OK", 1, 0)]
    [InlineData("No", -1, 0)]
    [InlineData("No", -1, 25)]
    [InlineData("OK", 1, -25)]
    public async Task TransfersCalibrationButNeverInventsExperience(string outcome, int sign, int prior)
    {
        await using var r = await Start(Calibrating(new(Optimism: prior)), result: outcome);
        await r.Series(1);
        Assert.Empty(r.Used().Findings);
        var first = Assert.Single(r.Self().Recent);
        Assert.Equal((50 + prior, 50 + prior), (first.Baseline, first.Prediction));
        await r.Series(1, 2);
        Assert.Equal(0, r.Finding("Completion").Adjustment);
        Assert.Equal("", r.Used().Voice);
        string fresh = await r.Fresh(3);
        var choice = Assert.Single(r.Valuation.Choices);
        Assert.Equal(sign, Math.Sign(choice.Confidence - first.Prediction));
        Assert.DoesNotContain(r.Purpose.Experience, e => e.Phrase == fresh);
        Assert.Equal(0, choice.Samples);
        Assert.Contains(sign < 0 ? "高估" : "低估", r.Desk.Prospects);
        if (sign < 0)
        {
            Assert.Equal("OneStep", r.Agenda.Route);
            Assert.Single(r.Agenda.Steps);
            Assert.Equal(3L, choice.Repetitions);
        }
        await r.Perform(fresh);
        var third = r.Self().Recent[^1];
        Assert.Equal(choice.Confidence, third.Prediction);
        Assert.Equal(2, r.Finding("Completion").Samples);
        Assert.Equal(3, r.Self().Recent.Select(e => e.OperationKey).Distinct().Count());
        await r.At(r.App.Now.Ticks + 2 * TimeSpan.TicksPerSecond);
        await r.Series(1, 4);
        var updated = r.Finding("Completion");
        Assert.Equal((3, 3, 1, 0), (updated.Samples, updated.Similar, updated.Improved, updated.Worsened));
        Assert.InRange(Math.Abs(updated.Adjustment), 1, 20);
    }

    /// <summary>相同业务输入下，对照组保留误差但不改计划。短事的把握不能迁移给已知需要投入的事务。</summary>
    /// <param name="gain">采用自评的程度。</param>
    /// <param name="timed">下一项是否属于需要明确投入时间的做法。</param>
    /// <returns>核对原估计和动作价值，没有把没有尝试过的长事降权。</returns>
    [Theory]
    [InlineData(0, false)]
    [InlineData(80, false)]
    [InlineData(80, true)]
    public async Task ObservationOnlyAndDistinctScope(int gain, bool timed)
    {
        await using var r = await Start(Calibrating(new(Adaptation: gain)), "No");
        await r.Series(2);
        await r.Fresh(3, timed ? Minute : null);
        bool transfer = gain > 0 && !timed;
        Assert.Equal(transfer, Assert.Single(r.Valuation.Choices).Confidence < 50);
        Assert.Equal(transfer ? 1 : 3, r.Agenda.Steps.Length);
        Assert.Equal(gain > 0, r.Desk.Prospects.Contains("高估", StringComparison.Ordinal));
        Assert.Equal(2, r.Self().Retained);
        Assert.Equal(2, r.Count);
    }

    /// <summary>原先的乐观修正受到反证后缩小，随后反向。错误修正本身不会被当成新的成功。</summary>
    /// <returns>新结果可撤销早先的把握并提前复盘，最后只安排一步。</returns>
    [Fact]
    public async Task CounterexamplesReverseTheBiasAndAdvanceReview()
    {
        await using var r = await Start(Calibrating(), "OK|OK|No");
        await r.Series(3);
        int earlier = r.Finding("Completion").Adjustment;
        Assert.True(earlier > 0);
        await r.Series(1, 4);
        Assert.Equal(1, r.Finding("Completion").Worsened);
        Assert.True(r.Finding("Completion").Adjustment < earlier);
        await r.Series(6, 5);
        Assert.True(r.Finding("Completion").Adjustment < -8);
        Assert.True(r.Finding("Completion").Improved > 0);
        var model = r.Used();
        Assert.True(model.ReviewMinutes < Profile.Planning!.ReviewMinutes);
        Assert.True(Assert.Single(r.Agenda.Goals).ReviewAt <= model.At + model.ReviewMinutes * Minute);
        Assert.Single(r.Agenda.Steps);
    }

    /// <summary>选择后才形成的偏差不会倒灌进当时的判断。先撤窗再开窗不重复记分。</summary>
    /// <returns>校准记录、失效回答、只读性和角色可见性都在公开路径检查。</returns>
    [Fact]
    public async Task ReadingOrInvalidatingAViewCannotCountAsThinkingTwice()
    {
        await using var r = await Start(Calibrating());
        await r.Series(2);
        long before = r.Used().Turn;
        string phrase = await r.Fresh(3);
        var cancelled = r.Seen;
        long revision = r.App.Revision;
        string audited = JsonSerializer.Serialize(r.Self());
        for (int i = 0; i < 5; i++)
        {
            _ = WatchRig.Next(r);
            Assert.Equal(audited, JsonSerializer.Serialize(r.Self()));
            Assert.Equal(cancelled, r.Seen);
        }
        Assert.Equal(revision, r.App.Revision);
        Assert.DoesNotContain(r.Actor.Discover(Access.Query), x => x.Name == "lc.mind.reflection");
        Assert.NotEqual(CallStatus.Succeeded, r.Actor.Query(new("lc.mind.reflection")).Status);
        Assert.DoesNotContain("OperationKey", cancelled.Text);
        Assert.DoesNotContain("Adjustment", r.Desk.Prospects);
        Assert.True(await r.Send(See(4, 0)));
        Assert.NotEqual(CallStatus.Committed, await r.Say(cancelled.Turn, phrase));
        Assert.Equal(before, r.Used().Turn);
        Assert.Equal(2, r.Self().Retained);
        var active = await r.Open();
        Assert.Contains("低估", active.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(active.Turn, "先等等"));
        Assert.Equal(active.Turn, r.Used().Turn);
        Assert.Equal(2, r.Finding("Completion").Samples);
        Assert.Equal(2, r.Count);
    }

    /// <summary>经历四段相反的环境。每件事只做一次，自我评价能先变谨慎，再恢复尝试。</summary>
    /// <param name="firstWins">首段连续成功或连续落空。</param>
    /// <returns>任一方向均能反转三次，逐轮只使用此前十二个真实终态。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatedChangesInConditionsDoNotLockInTheFirstOpinion(bool firstWins)
    {
        const int span = 16;
        bool Wins(int n) => (n / span % 2 == 0) == firstWins;
        var results = Enumerable.Range(0, 4 * span).Select(i => Wins(i) ? "OK" : "No");
        await using var r = await Start(Calibrating(), string.Join("|", results));
        for (int i = 0; i < 4 * span; i++)
        {
            string next = await r.Fresh(i + 1);
            var choice = Assert.Single(r.Valuation.Choices);
            Assert.Equal(0, choice.Samples);
            int step = i % span;
            if (step == span - 1 || i > 0 && step == 0)
            {
                // 刚进入新环境时没有全知视角。只有经历实际反例后才能调整方向。
                bool optimistic = step == 0 ? !Wins(i) : Wins(i);
                Assert.Equal(optimistic, choice.Confidence > 50);
                Assert.Equal(optimistic ? 3 : 1, r.Agenda.Steps.Length);
            }
            await r.Perform(next);
            var end = r.Self();
            Assert.Equal(Math.Min(i + 1, 12), end.Retained);
            Assert.Equal(Math.Min(i, 12), end.Last!.Findings.SingleOrDefault()?.Samples ?? 0);
            Assert.Equal(Wins(i) ? 100 : 0, end.Recent[^1].Observed);
            Assert.Equal(choice.Confidence, end.Recent[^1].Prediction);
            await r.At(r.App.Now.Ticks + 2 * TimeSpan.TicksPerSecond);
        }
        Assert.Equal(4 * span, r.Count);
    }

    /// <summary>接近寿命终点的往事仍在记录里，但权重已经降为零，不能替近期的孤例凑数。</summary>
    /// <returns>满六次有效证据才开始调整。旧记录到期后保留新证据。</returns>
    [Fact]
    public async Task ZeroWeightHistoryDoesNotSupplyIndependentSupport()
    {
        await using var r = await Start(Calibrating(new(MemoryDays: 1, MinimumSamples: 6)));
        await r.Series(5);
        long last = r.Self().Recent[^1].At;
        await r.At(last + TimeSpan.TicksPerDay - Minute);
        await r.Series(6, 6);
        var current = r.Finding("Completion");
        Assert.Equal(10, current.Samples);
        Assert.Equal(0, current.Adjustment);
        Assert.Equal(50, Assert.Single(r.Valuation.Choices).Confidence);
        await r.Series(1, 12);
        Assert.True(r.Finding("Completion").Adjustment > 0);
        await r.At(last + TimeSpan.TicksPerDay);
        Assert.Equal(7, r.Self().Retained);
    }

    /// <summary>证据独立限长，旧判断可以审计。时间推进和重读不能保活。</summary>
    /// <returns>在确切的排他寿命端点重新以中性先验评价新机会。</returns>
    [Fact]
    public async Task BoundedEvidenceExpiresWithoutDeletingPersonalExperience()
    {
        await using var r = await Start(Calibrating(new(MemoryDays: 1)));
        await r.Series(18);
        Assert.Equal(12, r.Self().Retained);
        Assert.Equal(6, r.Self().Recent.Length);
        long last = r.Self().Recent[^1].At;
        await r.At(last + TimeSpan.TicksPerDay - 1);
        Assert.Single(r.Self().Recent);
        await r.At(last + TimeSpan.TicksPerDay);
        Assert.Equal(0, r.Self().Retained);
        Assert.Equal(12, r.Finding("Completion").Samples);
        await r.Fresh(19);
        Assert.Equal(50, Assert.Single(r.Valuation.Choices).Confidence);
        Assert.NotEmpty(r.Purpose.Experience);
        Assert.Equal(CallStatus.Committed, await r.Say(r.Seen.Turn, "先等等"));
        Assert.Empty(r.Used().Findings);
    }
}
