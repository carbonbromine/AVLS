// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：验证真实结果的唯一归属、睡眠中的待交反馈、情感适应、撤回与主观余波。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Mind;

namespace Avls.Life.Mind.Tests;

/// <summary>用真实 DM 与 Activity 交接证明主观回报的起点，避免模型自述、查询和重复核对写入情绪。</summary>
public sealed class AppraisalTests
{
    private static MindProfile Profile => new(
        [new("one", "有所收获", 100, 92), new("other", "改变另一件事", 100, 82)],
        [new("one", "probe", "a", 100, "use", Relief: 64), new("other", "probe", "b", 100, "use", Relief: 55)],
        Reactivity: 100);

    private static async Task Width(Rig r, int width) =>
        Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("probe.span"), new { width })).Status);

    /// <summary>接纳、执行和核对分离。只有窗口实际交付已核实反馈时才能形成一次相应的情感。</summary>
    /// <param name="code">提供者给出的业务结果。</param>
    /// <param name="success">是否真实成功。</param>
    /// <returns>原主题的需要变化，其他主题不受同名短语影响。睡眠期间不提前得知结果。</returns>
    [Theory]
    [InlineData("OK", true)]
    [InlineData("No", false)]
    public async Task FeedbackBelongsToItsOriginalOpportunity(string code, bool success)
    {
        await using var r = await Rig.Start(result: code, profile: Profile);
        Assert.True(await r.Send(Rig.Signal()));
        var first = await r.Open();
        Assert.Equal("one", r.LastFocus.Lead);
        string before = JsonSerializer.Serialize(r.Dynamics);
        Assert.Equal(CallStatus.Committed, await r.Say(first.Turn, "碰一下"));
        Assert.Equal("Admitted", r.Review.Stage);
        Assert.Equal(before, JsonSerializer.Serialize(r.Dynamics));
        await r.At();
        Assert.Equal(1, r.Count);
        await Width(r, 0);
        await r.Reconcile();
        await r.Reconcile();
        Assert.Equal(success ? "Completed" : "Declined", r.Review.Stage);
        Assert.Equal(0, (await r.Open()).Turn);
        Assert.Equal(before, JsonSerializer.Serialize(r.Dynamics));

        await r.At(7 * TimeSpan.TicksPerMinute);
        await Width(r, 4);
        var result = await r.Open();
        Assert.Equal(success ? "other" : "one", r.LastFocus.Lead);
        Assert.Equal(success ? 28 : 92, r.Dynamics.Needs.Single(n => n.Key == "one").Internal);
        Assert.Equal(82, r.Dynamics.Needs.Single(n => n.Key == "other").Internal);
        var feeling = r.Dynamics.Feeling;
        Assert.Equal(success ? 1 : -1, Math.Sign(feeling.Valence));
        Assert.Equal(success ? 1 : -1, Math.Sign(feeling.Control));
        Assert.Equal(success ? 1 : -1, Math.Sign(Assert.Single(r.LastFocus.Selected).History));
        Assert.Contains(success ? "做完了" : "没能完成", result.Text);
        string after = JsonSerializer.Serialize(r.Dynamics);
        await r.Reconcile();
        Assert.Equal(result, await r.Open());
        Assert.Equal(after, JsonSerializer.Serialize(r.Dynamics));
        Assert.Equal(1, r.Count);

        await r.At(20 * TimeSpan.TicksPerMinute);
        var fading = r.Dynamics.Feeling;
        Assert.Equal(0, fading.Arousal);
        Assert.True(Math.Abs(fading.Valence) < Math.Abs(feeling.Valence));
        Assert.NotEqual(0, fading.Control);
        await r.At(67 * TimeSpan.TicksPerMinute);
        Assert.Equal(new Affect(0, 0, 0), r.Dynamics.Feeling);
        Assert.Equal(feeling, r.LastFocus.Feeling);
    }

    /// <summary>自称成功与失联的真实尝试都不能记为满足，也不能擅自解释成一次失败。</summary>
    /// <param name="unknown">是否实际发出一笔结果未知的操作。</param>
    /// <returns>反复核对均不伪造个人结果。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClaimsAndUncertainOutcomesHaveNoReward(bool unknown)
    {
        await using var r = await Rig.Start("Unknown", profile: Profile);
        await r.Send(Rig.Signal());
        var o = await r.Open();
        Assert.Equal(CallStatus.Committed, await r.Say(o.Turn, unknown ? "碰一下" : "我已经做完了，目标都达成了。"));
        await r.At();
        await r.Reconcile();
        await r.Open();
        Assert.Equal(unknown ? 1 : 0, r.Count);
        Assert.Equal(92, r.Dynamics.Needs.Single(n => n.Key == "one").Internal);
        Assert.Equal(new Affect(0, 0, 0), r.Dynamics.Feeling);
    }

    /// <summary>持续不适不会每次重读都重新刺激。撤回立即终止相应压力，短期情绪独立衰退。</summary>
    /// <returns>真实压力与情感余波彼此分离，不看见的撤回不凭空增加满足感。</returns>
    [Fact]
    public async Task PersistentFeelingIsNotARepeatedShock()
    {
        var profile = new MindProfile([new("ease", "自在一点", 100)], [new("ease", "probe", "a", 100)], Reactivity: 100);
        await using var r = await Rig.Start(profile: profile);
        var item = Rig.Signal(score: 70, actionable: false) with { Tone = -70 };
        for (int v = 1; v <= 3; v++)
        {
            Assert.True(await r.Send(item with { Version = v }));
            var o = await r.Open();
            Assert.Equal(70, Assert.Single(r.Dynamics.Needs).Felt);
            Assert.Equal(-35, r.Dynamics.Feeling.Valence);
            Assert.Equal((v - 1) * 12, Assert.Single(r.LastFocus.Selected).Familiarity);
            await r.Say(o.Turn, "先等等");
        }
        var before = r.Dynamics.Feeling;
        Assert.True(await r.Send(new("a", 4, "", 0, 0, [])));
        Assert.Equal(0, Assert.Single(r.Dynamics.Needs).Felt);
        Assert.Equal(before, r.Dynamics.Feeling);
        Assert.Equal(0, (await r.Open()).Turn);
    }

    /// <summary>相同动作连续成功时，已形成的预期降低同方向冲击，不能把日常成功简单线性相加。</summary>
    /// <returns>连续三次实际结果仍然可区分，主观效价增量逐次变小。</returns>
    [Fact]
    public async Task ExpectedSuccessLosesSurprise()
    {
        var profile = Profile with { Links = [new("one", "probe", "a", 100, "use")] };
        await using var r = await Rig.Start(profile: profile);
        await r.Send(Rig.Signal());
        int prior = 0, previousGain = 100;
        var current = await r.Open();
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(CallStatus.Committed, await r.Say(current.Turn, "碰一下"));
            await r.At();
            await r.Reconcile();
            current = await r.Open();
            int next = r.Dynamics.Feeling.Valence;
            Assert.InRange(next - prior, 1, previousGain - 1);
            previousGain = next - prior;
            prior = next;
        }
        Assert.True(prior < 100);
        Assert.Equal(3, r.Count);
    }

    /// <summary>实际缓解后从本次反馈重新积累。失去感知机会也能再次感到需要，不能恢复旧行动。</summary>
    /// <returns>覆盖首次跨档、消费后降档、精确再唤醒和零自动副作用。</returns>
    [Fact]
    public async Task SatisfiedDriveCanWakeAgainWithoutRestoringOpportunity()
    {
        var profile = new MindProfile([new("need", "找回从容的感觉", 100, 80, TimeSpan.FromMinutes(10))],
            [new("need", "probe", "a", 100, "use", 60)]);
        await using var r = await Rig.Start(profile: profile);
        await r.Send(Rig.Signal());
        await r.Say((await r.Open()).Turn, "碰一下");
        await r.At();
        await r.Reconcile();
        await r.Send(new("a", 2, "", 0, 0, []));
        var feedback = await r.Open();
        Assert.Equal(20, Assert.Single(r.LastFocus.Needs).Internal);
        await r.Say(feedback.Turn, "先等等");
        await r.At(3 * TimeSpan.TicksPerMinute - 1);
        Assert.Equal(0, (await r.Open()).Turn);
        await r.At(3 * TimeSpan.TicksPerMinute);
        var again = await r.Open();
        Assert.True(again.Turn > feedback.Turn);
        Assert.Equal(50, Assert.Single(r.LastFocus.Needs).Internal);
        Assert.Empty(r.LastFocus.Selected);
        Assert.DoesNotContain("此刻我想得到的做法", again.Text);
        Assert.Equal(1, r.Count);
    }
}
