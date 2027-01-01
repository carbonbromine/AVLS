// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：检验认知策略的装配边界、可见性、个人计划、真实唤醒与非自愿阻碍，防止误学或越权。
// ============================================================================

using Avls.Framework;
using static Avls.Life.Mind.Tests.ReflectionRig;
using static Avls.Life.Mind.Tests.ScaleRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>从插件公开能力验证策略仅能影响未来的判断，任何反思都需要真实输入。</summary>
public sealed class ReflectionBoundaryTests
{
    /// <summary>校准绑定在办尝试。非法个人参数不能静默修补，不能在旧版中偷偷开启。</summary>
    /// <param name="days">证据保留天数。</param>
    /// <param name="minimum">独立尝试门槛。</param>
    /// <param name="gain">调整程度。</param>
    /// <param name="bias">气质偏移。</param>
    /// <param name="engaged">是否启用在办跟踪。</param>
    [Theory]
    [InlineData(0, 2, 80, 0, true)]
    [InlineData(91, 2, 80, 0, true)]
    [InlineData(1, 1, 80, 0, true)]
    [InlineData(1, 7, 80, 0, true)]
    [InlineData(1, 2, -1, 0, true)]
    [InlineData(1, 2, 101, 0, true)]
    [InlineData(1, 2, 80, -31, true)]
    [InlineData(1, 2, 80, 31, true)]
    [InlineData(1, 2, 80, 0, false)]
    public void RejectsInvalidCalibration(int days, int minimum, int gain, int bias, bool engaged)
    {
        var profile = WatchRig.Profile with { Engagement = engaged ? new() : null,
            Reflection = new(days, minimum, gain, bias) };
        var error = Assert.Throws<ArgumentException>(() => new RecordedMindPlugin(
            [new("probe", "a", 100, ["stay"]), new("probe", "b", 100, ["take"])],
            "probe", "我还有些事要处理。", profile: profile));
        Assert.Equal("profile", error.ParamName);
    }

    /// <summary>等待资源、主观自述和没有得到核验的愿望都没有真实尝试资格。</summary>
    /// <returns>核对行动计数、估计和证据为空。</returns>
    [Fact]
    public async Task BlockageAndClaimsCannotSupplyFeedback()
    {
        await using var r = await Start(Calibrating());
        await r.Driver.ExecuteAsync(new("probe.points"), new { amount = 0 });
        var task = await r.Fresh(1);
        Assert.Equal(CallStatus.Committed, await r.Say(r.Seen.Turn, task));
        await r.At();
        await r.Reconcile();
        Assert.Equal("Blocked", r.Review.Stage);
        Assert.Null(r.Self().Current);
        var open = await r.Open();
        Assert.Equal(CallStatus.Committed, await r.Say(open.Turn, "我刚才做完了，而且总是低估自己的能力。"));
        Assert.Equal(0, r.Count);
        Assert.Empty(r.Self().Recent);
        Assert.Empty(r.Used().Findings);
    }

    /// <summary>主动停止保留选择本身。它没有给成功、失败、耗时和记忆难度提供观察。</summary>
    /// <returns>本人表态由真实行动接纳，相同回答幂等、冲突回答被拒，两者都不能再学习。</returns>
    [Fact]
    public async Task StoppingIsNotProofOfIncompetence()
    {
        await using var r = await WatchRig.Start(profile: WatchRig.Profile with { Reflection = new() });
        Assert.NotNull(r.Self().Current);
        await r.At(10 * TimeSpan.TicksPerSecond);
        Assert.True(await r.Send(WatchRig.Alternative()));
        var open = await r.Open();
        Assert.Equal(CallStatus.Committed, await r.Say(open.Turn, ActionChoice.Interrupt));
        await r.Reconcile();
        Assert.Equal("Stopped", r.Review.Stage);
        Assert.True(r.Used().Watching);
        Assert.Null(r.Self().Current);
        var record = System.Text.Json.JsonSerializer.Serialize(r.Self());
        Assert.Equal(CallStatus.Committed, await r.Say(open.Turn, ActionChoice.Interrupt));
        Assert.Equal(CallStatus.Rejected, await r.Say(open.Turn, ActionChoice.Continue));
        Assert.Equal(record, System.Text.Json.JsonSerializer.Serialize(r.Self()));
        Assert.Empty(r.Self().Recent);
    }

    /// <summary>提前复盘确实改变唤醒时钟。收窄的只是自动建议，亲自写下的多步计划与暂时停下的决定照旧。</summary>
    /// <param name="personal">是否由角色另立三步个人计划。</param>
    /// <returns>目标处于持续关注时比较实际下一边界、角色工作记忆和真实执行次数。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EarlyReviewHasRealClockButCannotRewritePersonalPlan(bool personal)
    {
        // 首次失败另有半小时提醒。让未经调整的目标复盘也比它早，隔离本次受检的时钟。
        var profile = Calibrating() with { Planning = new(ReviewMinutes: 20) };
        await using var r = await Rig.Start("No", profile: profile, keys: ["use", "try"], metric: "level",
            rhythm: new(TimeSpan.FromSeconds(2), TimeSpan.FromHours(4)));
        await r.Series(2);
        string item = await r.Fresh(3);
        Assert.Equal("OneStep", r.Agenda.Route);
        long turn = r.Seen.Turn;
        const string text = "先等等";
        if (personal)
        {
            var note = new ThoughtNote("", "start", "我自己的安排", [item, item, item]);
            Assert.Equal(CallStatus.Committed,
                (await r.Driver.ExecuteAsync(new("lc.mind.stage_note"), new { turn, text, note })).Status);
        }
        Assert.Equal(CallStatus.Committed, await r.Say(turn, text));
        var used = r.Used();
        var next = WatchRig.Next(r);
        Assert.Equal("GoalReview", next.Cause);
        Assert.Equal(used.At + used.ReviewMinutes * Minute, next.At);
        Assert.True(used.ReviewMinutes < 20);
        await r.At(next.At!.Value);
        await r.Open();
        Assert.True(r.Agenda.Review);
        Assert.Equal(personal ? "Personal" : "OneStep", r.Agenda.Route);
        Assert.Equal(personal ? 3 : 1, r.Agenda.Steps.Length);
        Assert.Equal(2, r.Count);
    }

    /// <summary>对不同心境的经验保留疑问。情境相同的证据更强，未出现的情境不冒充亲历。</summary>
    /// <returns>权重只影响自我判断，不改造原样本或个人经历。</returns>
    [Fact]
    public async Task EmotionalContextLimitsTransfer()
    {
        var profile = Calibrating() with { Links = [.. Profile.Links, new("progress", "probe", "b", 100)] };
        await using var r = await Start(profile);
        await r.Series(2);
        await r.Fresh(3);
        Assert.Equal(CallStatus.Committed, await r.Say(r.Seen.Turn, "先等等"));
        var calm = r.Finding("Completion");
        Assert.Equal(2, calm.Similar);
        Assert.True(await r.Send(Rig.Signal(topic: "b", score: 60, actionable: false) with { Tone = -60 }));
        var open = await r.Open();
        Assert.Equal(CallStatus.Committed, await r.Say(open.Turn, "先等等"));
        var uneasy = r.Finding("Completion");
        Assert.Equal("Uneasy", r.Used().Context);
        Assert.Equal(0, uneasy.Similar);
        Assert.InRange(uneasy.Adjustment, 1, calm.Adjustment - 1);
        Assert.All(r.Self().Recent, e => Assert.Equal("Steady", e.Context));
    }
}
