// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：通过无业务含义的投递检查截止点、未知、同名项、迟到表态和重规划时的重新绑定。
// ============================================================================

using Avls.Framework;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using static Avls.Life.Mind.Tests.WatchRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>只改变独立的输入，使用真实 Mind、DM、Activity、业务时钟和原键。</summary>
public sealed class OpportunityTests
{
    private static async Task<WatchMoment> PauseAtChoice(Rig r, long when = 60 * Second)
    {
        await using var session = new MindSession(r.App, new Responses());
        var run = await session.RunUntilAsync(TimeSpan.FromTicks(when), maxTurns: 0);
        Assert.Equal(LifeStop.TurnLimit, run.Stop);
        Assert.Equal(DriveMode.Reconsider, run.Next!.Mode);
        Assert.Equal(when, r.App.Now.Ticks);
        return Assert.Single(run.Events, e => e.Watch is { Turn: > 0 }).Watch!;
    }

    /// <summary>半开边界精确到一刻度。来不及另作决定的机会不应被算作主动换事的收益。</summary>
    /// <param name="life">替代项在到达后的剩余寿命。</param>
    /// <param name="visible">能否在真实新窗口重新选择。</param>
    /// <param name="expires">等原行动做完是否可能错过。</param>
    /// <returns>同一需要和同一做法只因寿命不同而有不同的损失。</returns>
    [Theory]
    [InlineData(2 * Second - 1, false, false)]
    [InlineData(2 * Second, false, false)]
    [InlineData(2 * Second + 1, true, true)]
    [InlineData(240 * Second, true, true)]
    [InlineData(240 * Second + 1, true, false)]
    [InlineData(600 * Second, true, false)]
    public async Task DelayingAMutuallyExclusiveOpportunity(long life, bool visible, bool expires)
    {
        await using var r = await Start();
        await Schedule(r, 60 * Second, Alternative(life));
        var w = await PauseAtChoice(r);
        Assert.Equal(visible, w.Best is not null);
        Assert.Equal(expires, w.PreferSwitch);
        if (w.Best is { } best)
        {
            Assert.Equal(expires, best.AtRisk);
            Assert.Equal(Other, best.Other.Phrase);
            Assert.Equal(expires, best.DelayCost == best.Other.Net);
            Assert.Equal(240 * Second, w.Current!.Effort);
        }
        Assert.Equal(expires ? ActionChoice.Interrupt : ActionChoice.Continue, r.Seen.Preference);
        Assert.Equal(0, r.Count);
    }

    /// <summary>调高转换成本不会改变真实时长、机会或注意，能够改变倾向。</summary>
    /// <param name="cost">个人转换成本。</param>
    /// <param name="margin">本人不愿来回切换时的额外余量。</param>
    /// <param name="prefer">是否更愿意换件事。</param>
    /// <returns>核对分项而不只看最后一个布尔值。</returns>
    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(50, 0, false)]
    [InlineData(0, 30, false)]
    public async Task ChangingOnlySwitchFriction(int cost, int margin, bool prefer)
    {
        await using var r = await Start(profile: Profile with { Engagement = new(SwitchCost: cost, Margin: margin) });
        await Schedule(r, 60 * Second, Alternative(90 * Second));
        var w = await PauseAtChoice(r);
        Assert.Equal(60 * Second, w.Pulse.Effective);
        Assert.Equal(margin, w.Margin);
        Assert.InRange(w.Friction - cost, 0, Profile.Persistence / 2);
        Assert.Equal(prefer, w.PreferSwitch);
        Assert.Equal(Other, w.Best!.Other.Phrase);
        Assert.Equal(2, w.Selected.Length);
    }

    /// <summary>并列机会只能做一件。交换投递顺序、改名和改变显著度，仍按延误损失比较。</summary>
    [Theory]
    [InlineData(false, "折起纸页", "走近窗边")]
    [InlineData(true, "走近窗边", "折起纸页")]
    public async Task MutuallyExclusiveLossesNeverStack(bool reverse, string lasting, string closing)
    {
        var profile = Profile with { Breadth = 4, Engagement = new(SwitchCost: 24),
            Links = [.. Profile.Links, new("b", "probe", "c", 100, "take", 50)] };
        var one = Alternative(600 * Second, salience: 100, phrase: lasting);
        var two = Alternative(60 * Second, salience: 70, phrase: closing, topic: "c");
        async Task<WatchMoment> Compare(params Impression[] changes)
        {
            await using var r = await Start(profile: profile, reverse: reverse);
            foreach (var change in changes) await Schedule(r, 60 * Second, change);
            return await PauseAtChoice(r);
        }
        var first = (await Compare(one)).Best!;
        var second = (await Compare(two)).Best!;
        var together = reverse ? await Compare(two, one) : await Compare(one, two);
        Assert.Equal(3, together.Selected.Length);
        Assert.True(second.AtRisk);
        Assert.False(first.AtRisk);
        Assert.True(second.DelayCost > first.DelayCost);
        Assert.Equal(second, together.Best);
        Assert.False(together.PreferSwitch);
        Assert.True(first.DelayCost + second.Advantage > together.Margin);
        var ambiguous = await Compare(one, two with { Options = [new("take", "origin", lasting)] });
        Assert.Null(ambiguous.Best);
        Assert.False(ambiguous.PreferSwitch);
    }

    /// <summary>在通知和新窗口之间撤回、换版、缩短或增加歧义。记住的短语没有许可。</summary>
    /// <param name="change">只改变在办表态之后的环境。</param>
    /// <param name="expected">重新注意后的实际状态。</param>
    /// <returns>重规划只能依靠此刻能辨明的证据，无自动启动、收益或失败学习。</returns>
    [Theory]
    [InlineData("same", "Visible")]
    [InlineData("replace", "Changed")]
    [InlineData("withdraw", "Unseen")]
    [InlineData("duplicate", "Ambiguous")]
    [InlineData("expired", "Expired")]
    public async Task AConsideredOptionHasNoAuthority(string change, string expected)
    {
        await using var r = await Start();
        await Schedule(r, 60 * Second, Alternative(3 * Second));
        var w = await PauseAtChoice(r);
        Assert.Equal(CallStatus.Committed, await r.Say(w.Turn, ActionChoice.Interrupt));
        Assert.Equal(0, r.Count);
        if (change == "withdraw") Assert.True(await r.Send(new("b", 2, "", 0, 0, [])));
        if (change == "replace") Assert.True(await r.Send(Alternative(version: 2)));
        if (change == "duplicate") Assert.True(await r.Send(Alternative(topic: "c")));
        await r.At((change == "expired" ? 63 : 62) * Second);
        var current = await r.Open();
        var plan = Revision(r);
        Assert.Equal(expected, plan.Availability);
        Assert.Equal(w.Turn, plan.ReviewTurn);
        Assert.Equal(w.FromTurn, plan.FromTurn);
        Assert.Equal(current.Turn, plan.Turn);
        Assert.True(plan.Interrupted);
        Assert.Equal(Other, plan.Alternative);
        Assert.Equal(plan.Steps, r.Agenda.Steps);
        Assert.Equal(0, r.Count);
        Assert.Equal("Interrupted", r.Agenda.Update!.Kind);
        Assert.Empty(r.Purpose.Experience);
        Assert.DoesNotContain(r.Agenda.Goals, g => g.Progress > 0 || g.Setbacks > 0);
        if (expected is "Visible" or "Changed")
        {
            Assert.Equal(Other, Assert.Single(plan.Steps));
            Assert.Equal(CallStatus.Committed, await r.Say(current.Turn, Other));
            await r.At(r.App.Now.Ticks);
            Assert.Equal(1, r.Count);
            Assert.NotEqual(w.Pulse.OperationKey, r.Operation);
        }
        else
        {
            Assert.DoesNotContain(Other, plan.Steps);
            Assert.Equal(CallStatus.Committed, await r.Say(current.Turn, Other));
            await r.At(r.App.Now.Ticks);
            Assert.Equal(0, r.Count);
        }
    }

    /// <summary>一次亲自定下的安排不因中断被自动改写，也不会凭空多走一步。</summary>
    /// <returns>核对本人下一轮还能看到原计划和重新考虑的提示。</returns>
    [Fact]
    public async Task KeepsThePersonalPlanAndSuggestsRevision()
    {
        await using var r = await Start(personal: true);
        await Schedule(r, 60 * Second, Alternative(90 * Second));
        var w = await PauseAtChoice(r);
        Assert.Equal(CallStatus.Committed, await r.Say(w.Turn, ActionChoice.Interrupt));
        await r.At(62 * Second);
        var next = await r.Open();
        Assert.Equal("Preserved", Revision(r).Plan);
        Assert.Equal("Personal", r.Agenda.Route);
        Assert.Equal([First, First], r.Agenda.Steps);
        Assert.Contains("自己的打算", r.Desk.Plan);
        Assert.Contains("0步", r.Desk.Plan);
        Assert.Contains("可以重新安排", next.Text);
        Assert.Empty(r.Purpose.Experience);
    }

    /// <summary>中途放下与主动约定稍后再做是两种意图。定时提醒不能覆盖本人配置的重试期限。</summary>
    [Theory]
    [InlineData(1, -1)]
    [InlineData(1, 0)]
    [InlineData(3, -1)]
    [InlineData(3, 0)]
    [InlineData(45, -1)]
    [InlineData(45, 0)]
    public async Task AReminderDoesNotOverrideTheRetryInterval(int minutes, int offset)
    {
        var profile = Profile with { Engagement = new(RetryMinutes: minutes) };
        profile.Needs[0] = new("a", "完成手头的事", 100, 98);
        profile.Needs[1] = new("b", "顾及另一件事", 100, 10);
        await using var r = await Start(profile: profile, life: 3600 * Second);
        await Schedule(r, 10 * Second, Alternative(12 * Second));
        var w = await PauseAtChoice(r, 10 * Second);
        Assert.Equal(CallStatus.Committed, await r.Say(w.Turn, ActionChoice.Interrupt));
        await r.At(w.At + minutes * TimeSpan.TicksPerMinute + offset);
        var next = await r.Open();
        Assert.Equal("Interrupted", r.Agenda.Update!.Kind);
        Assert.Empty(r.Purpose.Experience);
        Assert.Equal("a", r.Agenda.Focus);
        Assert.Equal(offset == 0, r.Agenda.Steps.Contains(First));
        Assert.Equal(offset != 0, r.Agenda.Route == "RetryLater");
        Assert.Equal(CallStatus.Committed, await r.Say(next.Turn, First));
        await r.At(r.App.Now.Ticks);
        await r.Reconcile();
        Assert.Equal("Running", r.Review.Stage);
        Assert.NotEqual(w.Pulse.OperationKey, r.Review.OperationKey);
    }

    /// <summary>换版、失去意识、时间推进均会使迟到回答失效。只有原键真实完成后才能学习。</summary>
    /// <param name="change">在回答之前发生的边界。</param>
    /// <returns>过时中断无后果，完成归于最初的决定。</returns>
    [Theory]
    [InlineData("replace")]
    [InlineData("width")]
    [InlineData("tick")]
    [InlineData("terminal")]
    public async Task LateInterruptionDoesNotUndoTheWorld(string change)
    {
        await using var r = await Start();
        await Schedule(r, 60 * Second, Alternative());
        var w = await PauseAtChoice(r);
        if (change == "replace") Assert.True(await r.Send(Alternative(version: 2)));
        if (change == "width")
            Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("probe.span"), new { width = 0 })).Status);
        if (change == "tick") await r.At(60 * Second + 1);
        if (change == "terminal") await r.At(300 * Second);
        Assert.Equal(CallStatus.Rejected, await r.Say(w.Turn, ActionChoice.Interrupt));
        Assert.Equal(0, r.Seen.Turn);
        await r.At(300 * Second);
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Equal(w.Pulse.OperationKey, r.Review.OperationKey);
        if (change == "width")
            Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("probe.span"), new { width = 4 })).Status);
        await r.Open();
        Assert.Equal("Succeeded", r.Agenda.Update!.Kind);
        Assert.Equal(w.FromTurn, r.Agenda.Update.FromTurn);
        Assert.Equal(1, Assert.Single(r.Purpose.Experience).Attempts);
        Assert.Equal(0, Revision(r).Turn);
    }

    /// <summary>一项短命的普通机会若等完静默期就来不及选择，可以提前进入真实竞争。</summary>
    /// <returns>最后仍需要一轮明确的正常决定。没有通过提前唤醒预付进度。</returns>
    [Fact]
    public async Task ShortLivedOptionCanCompeteBeforeTheQuietPeriod()
    {
        await using var r = await Start(profile: Profile with { Engagement = new(QuietSeconds: 60) });
        await Schedule(r, 11 * Second, Alternative(12 * Second, salience: 42));
        var w = await PauseAtChoice(r, 11 * Second);
        Assert.Equal("NewImpression", w.Cause);
        Assert.Equal(23 * Second, w.Best!.Until);
        Assert.True(w.Best.AtRisk);
        Assert.Equal(0, r.Count);
    }

    /// <summary>纯耗时预告不能捎带未经授权的条件变化；没有预估与真的瞬间完成不同。</summary>
    /// <param name="seconds">可预知耗时，负数表示没有预估。</param>
    /// <param name="risk">缺少时间依据增加的不确定性。</param>
    /// <param name="cost">按预估时长折算的成本。</param>
    /// <returns>同一做法按供应的时长独立评价，其他线路仍不能夹带数值。</returns>
    [Theory]
    [InlineData(-1, 4, 0)]
    [InlineData(0, 0, 0)]
    [InlineData(1800, 0, 12)]
    public async Task DurationIsNotPermissionToQuoteReturns(long seconds, int risk, int cost)
    {
        await using var r = await Start();
        Impression With(ActionEstimate? estimate) => Alternative() with
            { Options = [new("take", "origin", Other, Estimate: estimate)] };
        Assert.False(await r.Send(With(new(1, Second))));
        Assert.False(await r.Send(With(new(null, -1))));
        Assert.False(await r.Send(With(new(null, TimeSpan.TicksPerDay + 1))));
        Assert.False(await r.Send(With(new(null, null))));
        Assert.False(await r.Send(With(new(null, Second)) with { Topic = "c" }));
        await Schedule(r, 60 * Second, With(seconds < 0 ? null : new(null, seconds * Second)));
        var w = await PauseAtChoice(r);
        var option = w.Best!.Other;
        Assert.Equal(seconds < 0 ? null : seconds * Second, option.Effort);
        Assert.Equal(risk, option.Risk);
        Assert.Equal(cost, option.Cost);
    }

    /// <summary>只要终态没到，已超过的预期时长就失去依据。继续等待仍有代价。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(59)]
    [InlineData(60)]
    [InlineData(90)]
    public async Task AnOverdueForecastIsNotInstantCompletion(int seconds)
    {
        await using var r = await Start(forecast: seconds * Second);
        await Schedule(r, 60 * Second, Alternative(15 * Second));
        await using var session = new MindSession(r.App, new Responses());
        var run = await session.RunUntilAsync(TimeSpan.FromSeconds(60), maxTurns: 0);
        var w = Assert.Single(run.Events, e => e.Watch is not null).Watch!;
        Assert.Equal("Running", r.Review.Stage);
        Assert.Equal(60 * Second, w.Pulse.Effective);
        Assert.Equal(0, w.Turn);
        Assert.Equal(seconds > 60 ? 30 * Second : null, w.Current!.Effort);
        Assert.Equal(seconds > 60 ? 0 : 4, w.Current.Risk);
        Assert.Equal(seconds > 60, w.Best!.AtRisk);
        Assert.True(w.Best.DelayCost > 0);
        Assert.Empty(r.Purpose.Experience);
    }

    /// <summary>个人能力参数有界。即使不配置计量条件也能工作，但不得脱离长期规划。</summary>
    [Fact]
    public void RejectsInvalidClocksAndFriction()
    {
        void Reject(RecordedProfile profile) => Assert.Throws<ArgumentException>(() => new RecordedMindPlugin(
            [new("probe", "a", 100, ["stay"]), new("probe", "b", 100, ["take"])], "probe", "本人", profile: profile));
        foreach (var policy in new EngagementPolicy[] { new(0), new(61), new(1, 61), new(QuietSeconds: 0),
            new(QuietSeconds: 301), new(SwitchCost: -1), new(SwitchCost: 51), new(Margin: -1), new(Margin: 31),
            new(RetryMinutes: 0), new(RetryMinutes: 61) })
            Reject(Profile with { Engagement = policy });
        Reject(Profile with { Planning = null });
    }
}
