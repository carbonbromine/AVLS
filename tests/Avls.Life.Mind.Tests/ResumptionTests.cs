// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：对照同一份授权、业务有效投入和角色经历，检验临时让位、接续、丢失和重试。
// ============================================================================

using Avls.Framework;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using static Avls.Life.Mind.Tests.WatchRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>用没有具体领域含义的两种做法验证可接续尝试的归属。</summary>
public sealed class ResumptionTests
{
    private static RecordedProfile CanReturn => Profile with
        { Engagement = new(QuietSeconds: 5) { Resumption = new(1) } };

    private static ResumptionView Status(Rig r) =>
        r.Driver.Query(new("lc.mind.resumption")).Result.ReadAs<ResumptionView>();

    private static async Task<WatchMoment> Consider(Rig r, int second = 60, Impression? signal = null)
    {
        await Schedule(r, second * Second, signal ?? Alternative());
        await using var driver = new MindSession(r.App, new Responses());
        var watch = await driver.RunUntilAsync(TimeSpan.FromSeconds(second), 0);
        Assert.Equal(LifeStop.TurnLimit, watch.Stop);
        return Assert.Single(watch.Events, e => e.Watch is { Turn: > 0 }).Watch!;
    }

    private static async Task<WatchMoment> Pause(Rig r, int second = 60, Impression? signal = null)
    {
        var w = await Consider(r, second, signal);
        Assert.NotNull(w.Pause);
        Assert.Equal("resumable", r.Desk.Mode);
        Assert.Equal(CallStatus.Committed, await r.Say(w.Turn, ActionChoice.Pause));
        Assert.Equal("Paused", r.Review.Stage);
        Assert.Equal(w.FromTurn, Status(r).FromTurn);
        Assert.Equal(w.Turn, Status(r).Turn);
        Assert.Equal(0, r.Seen.Turn);
        return w;
    }

    /// <summary>先投入一分钟，临时处理另一件事，离开四十秒后接回旧尝试。</summary>
    /// <param name="reverse">反向装配全部插件。</param>
    /// <returns>第一件事必须到第三百四十秒才完成，学习仍归给第一轮。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterleavingPreservesBothDecisionsAndOneClock(bool reverse)
    {
        await using var r = await Start(profile: CanReturn, life: 1800 * Second, resumable: true,
            personal: true, reverse: reverse);
        var first = r.Review;
        var w = await Pause(r);
        Assert.Equal(960 * Second, w.Pause!.LatestStart);
        Assert.Equal(1200 * Second, w.Pause.FinishBy);
        Assert.Equal(240 * Second, Status(r).Remaining);
        Assert.Empty(r.Purpose.Experience);
        Assert.Equal(CallStatus.Committed, await r.Say(w.Turn, ActionChoice.Pause));
        Assert.Equal(CallStatus.Rejected, await r.Say(w.Turn, ActionChoice.Continue));
        await r.At(62 * Second);
        var next = await r.Open();
        Assert.Contains("搁下", next.Text);
        Assert.Equal(w.FromTurn, Revision(r).FromTurn);
        Assert.Null(r.Agenda.Update);
        await r.Perform(Other);
        Assert.NotEqual(first.OperationKey, r.Review.OperationKey);
        Assert.NotEqual(first.ActivityId, r.Review.ActivityId);
        Assert.Equal("Completed", r.Review.Stage);
        await r.At(100 * Second);
        var back = await r.Open();
        Assert.Equal(next.Turn, r.Agenda.Update!.FromTurn);
        Assert.Equal(Other, r.Agenda.Update.Phrase);
        Assert.Contains("接着做", back.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(back.Turn, First));
        Assert.Equal("Resumed", r.Review.Stage);
        Assert.Equal(first.ActivityId, r.Review.ActivityId);
        Assert.Equal(first.OperationKey, r.Review.OperationKey);
        Assert.Equal(40 * Second, Status(r).Away);
        Assert.Equal(1, Status(r).Pauses);
        await r.Reconcile();
        await r.At(340 * Second - 1);
        await r.Reconcile();
        Assert.Equal("Running", r.Review.Stage);
        await r.At(340 * Second);
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Equal("Completed", Status(r).Stage);
        await r.Open();
        Assert.Equal(1, r.Count);
        Assert.Equal(2, r.Purpose.Experience.Length);
        Assert.All(r.Purpose.Experience, e => Assert.Equal(1, e.Successes));
        Assert.Equal(First, r.Agenda.Update!.Phrase);
        Assert.Equal(w.FromTurn, r.Agenda.Update.FromTurn);
        Assert.Equal(0, r.Agenda.Update.Decided);
        Assert.Empty(r.Agenda.Paths);
        Assert.Contains("已有1步", r.Desk.Plan);
    }

    /// <summary>只有个人策略、原授权、业务方承诺及当前分配同时有效，才允许第三种表态。</summary>
    /// <param name="policy">是否愿意保留进度。</param>
    /// <param name="support">提供者是否承诺保留。</param>
    /// <param name="life">来源寿命秒数。</param>
    /// <returns>伪造选项时整次拒绝，继续仍能在同一窗口提交。</returns>
    [Theory]
    [InlineData(false, true, 1800)]
    [InlineData(true, false, 1800)]
    [InlineData(true, true, 1199)]
    public async Task NoImplicitRightToPause(bool policy, bool support, int life)
    {
        await using var r = await Start(profile: policy ? CanReturn : Profile, life: life * Second, resumable: support);
        var w = await Consider(r);
        Assert.Null(w.Pause);
        Assert.Equal("engaged", r.Desk.Mode);
        var before = r.Seen;
        Assert.DoesNotContain(ActionChoice.Pause, before.Text);
        Assert.Equal(CallStatus.Rejected, await r.Say(before.Turn, ActionChoice.Pause));
        Assert.Equal(before, r.Seen);
        Assert.Equal("None", Status(r).Stage);
        Assert.Equal(CallStatus.Committed, await r.Say(before.Turn, ActionChoice.Continue));
    }

    /// <summary>按原五分钟业务和四倍截止计算。最晚时刻仍允许接回，跨过一个刻度必须释放。</summary>
    /// <param name="offset">相对最晚可恢复时刻的偏移，最后两组直接跨过业务期限。</param>
    /// <returns>验证原键、失效交接、没有孤儿会话、没有把接续自动变成另一笔工作。</returns>
    [Theory]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(240 * Second)]
    [InlineData(240 * Second + 1)]
    [InlineData(1000 * Second)]
    public async Task ExactLastStartAndProviderTimeout(long offset)
    {
        await using var r = await Start(profile: CanReturn, life: 3600 * Second, resumable: true);
        long first = r.Review.OperationKey;
        await Pause(r);
        await r.At(960 * Second + offset);
        if (offset <= 0)
        {
            var view = await r.Open();
            Assert.Contains("接着做", view.Text);
            Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, First));
            Assert.Equal("Resumed", r.Review.Stage);
            Assert.Equal(first, r.Review.OperationKey);
            await r.At(1200 * Second + offset);
            await r.Reconcile();
            Assert.Equal("Completed", r.Review.Stage);
            Assert.Equal(first, r.Review.OperationKey);
        }
        else
        {
            Assert.Equal(DriveMode.Reconcile, Next(r).Mode);
            await r.Reconcile();
            Assert.Equal("Expired", Status(r).Stage);
            Assert.Equal(first, Status(r).OperationKey);
            var view = await r.Open();
            Assert.Contains("错过", view.Text);
            Assert.DoesNotContain(ActionChoice.Discard, view.Text);
            Assert.Empty(r.Purpose.Experience);
            Assert.Equal(CallStatus.Rejected, await r.Say(view.Turn, ActionChoice.Discard));
            Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, First));
            Assert.Equal("Admitted", r.Review.Stage);
            await r.At(r.App.Now.Ticks);
            await r.Reconcile();
            Assert.Equal("Running", r.Review.Stage);
            Assert.NotEqual(first, r.Review.OperationKey);
        }
    }

    /// <summary>遇到过期、撤回和同名新版本时不允许靠旧记忆重建机会。</summary>
    /// <param name="withdrawn">是否直接撤回。</param>
    /// <returns>需要重新决定，新版从零投入，旧表态和旧授权均不能复用。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SupersededOfferInvalidatesTheResumeWindow(bool withdrawn)
    {
        await using var r = await Start(profile: CanReturn, life: 1800 * Second, resumable: true);
        var original = r.Review;
        await Pause(r);
        var view = await r.Open();
        Assert.Contains(ActionChoice.Discard, view.Text);
        Assert.True(await r.Send(withdrawn ? new("a", 2, "", 0, 0, []) :
            new("a", 2, "外观相同的新版本。", 70, 1800 * Second, [new("stay", "one", First)])));
        Assert.Equal(0, r.Seen.Turn);
        Assert.Equal(CallStatus.Rejected, await r.Say(view.Turn, First));
        Assert.Equal(CallStatus.Rejected, await r.Say(view.Turn, ActionChoice.Discard));
        Assert.Equal("Changed", Next(r).Cause);
        await r.Reconcile();
        Assert.Equal("Changed", Status(r).Stage);
        var fresh = await r.Open();
        Assert.Contains("条件已经变化", fresh.Text);
        Assert.DoesNotContain(ActionChoice.Discard, fresh.Text);
        Assert.Empty(r.Purpose.Experience);
        if (withdrawn) Assert.DoesNotContain(First, r.Desk.Choices);
        else
        {
            Assert.Equal(CallStatus.Committed, await r.Say(fresh.Turn, First));
            await r.At(r.App.Now.Ticks);
            await r.Reconcile();
            Assert.Equal("Running", r.Review.Stage);
            Assert.NotEqual(original.OperationKey, r.Review.OperationKey);
            await r.At(359 * Second);
            await r.Reconcile();
            Assert.Equal("Running", r.Review.Stage);
            await r.At(360 * Second);
            await r.Reconcile();
            Assert.Equal("Completed", r.Review.Stage);
        }
    }

    /// <summary>有恢复意愿但没有认知容量，不能靠表态取得分配或重置期限。</summary>
    /// <returns>恢复资源后须再次主动决定。同一键只累计有正式分配的区间。</returns>
    [Fact]
    public async Task FailedReentryIsNotParticipation()
    {
        await using var r = await Start(profile: CanReturn, life: 1800 * Second, resumable: true);
        await Pause(r);
        var first = Status(r);
        async Task Power(int amount) => Assert.Equal(CallStatus.Committed,
            (await r.Driver.ExecuteAsync(new("probe.points"), new { amount })).Status);
        await Power(0);
        await r.At(75 * Second);
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, First));
        Assert.Equal("ResumeBlocked", r.Review.Stage);
        Assert.Equal(first, Status(r));
        await r.At(155 * Second);
        await Power(100);
        await r.At(160 * Second);
        var again = await r.Open();
        Assert.Contains("腾不出", again.Text);
        Assert.Empty(r.Purpose.Experience);
        Assert.Equal(CallStatus.Committed, await r.Say(again.Turn, First));
        Assert.Equal("Resumed", r.Review.Stage);
        Assert.Equal(first.OperationKey, r.Review.OperationKey);
        Assert.Equal(100 * Second, Status(r).Away);
        await r.At(400 * Second - 1);
        await r.Reconcile();
        Assert.Equal("Running", r.Review.Stage);
        await r.At(400 * Second);
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
    }

    /// <summary>主动放弃搁置的工作同样要求提供者确认终态。任何伪证都不能让出旧位置。</summary>
    /// <param name="fail">提供者是否只声称成功却不发布终态。</param>
    /// <returns>真实释放或同根回滚，重复表态不会签发另一次控制。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscardIsExplicitAndAtomic(bool fail)
    {
        await using var r = await Start(profile: CanReturn, life: 1800 * Second, resumable: true, fail: fail);
        await Pause(r);
        var prior = Status(r);
        var view = await r.Open();
        var status = await r.Say(view.Turn, ActionChoice.Discard);
        if (fail)
        {
            Assert.Equal(CallStatus.Rejected, status);
            Assert.Equal(prior, Status(r));
            Assert.Equal(view, r.Seen);
            Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, First));
            Assert.Equal("Resumed", r.Review.Stage);
        }
        else
        {
            Assert.Equal(CallStatus.Committed, status);
            Assert.Equal("Discarded", Status(r).Stage);
            Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, ActionChoice.Discard));
            Assert.Equal(CallStatus.Rejected, await r.Say(view.Turn, First));
            var next = await r.Open();
            Assert.DoesNotContain(ActionChoice.Discard, next.Text);
            Assert.Empty(r.Purpose.Experience);
            Assert.Equal(CallStatus.Committed, await r.Say(next.Turn, First));
            await r.At(r.App.Now.Ticks);
            await r.Reconcile();
            Assert.Equal("Running", r.Review.Stage);
            Assert.NotEqual(prior.OperationKey, r.Review.OperationKey);
        }
    }

    /// <summary>第二次暂停仍沿用最早的原键、期限与个人决策，已离开时间只扣一次。</summary>
    /// <returns>用刻度级边界证明投入没有归零，也不会把间隔算入。</returns>
    [Fact]
    public async Task RepeatedPauseNeverRenewsTheContract()
    {
        await using var r = await Start(profile: CanReturn, life: 1800 * Second, resumable: true);
        var task = r.Review;
        await Pause(r);
        await r.At(90 * Second);
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, First));
        var again = await Pause(r, 140, Alternative(version: 2));
        Assert.Equal(110 * Second, again.Pulse.Effective);
        var hold = Status(r);
        Assert.Equal(2, hold.Pauses);
        Assert.Equal(190 * Second, hold.Remaining);
        Assert.Equal(1200 * Second, hold.FinishBy);
        Assert.Equal(1010 * Second, hold.LatestStart);
        Assert.Equal(30 * Second, hold.Away);
        Assert.Equal(task.OperationKey, hold.OperationKey);
        await r.At(200 * Second);
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, First));
        Assert.Equal(90 * Second, Status(r).Away);
        await r.At(390 * Second - 1);
        await r.Reconcile();
        Assert.Equal("Running", r.Review.Stage);
        await r.At(390 * Second);
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Equal(task.OperationKey, r.Review.OperationKey);
        await r.Open();
        Assert.Equal(1, r.Agenda.Update!.FromTurn);
        Assert.Equal(1, Assert.Single(r.Purpose.Experience).Attempts);
    }

    /// <summary>近期工作流水只能保留有限项。提前淘汰最初的原话不影响之后的回接与学习。</summary>
    /// <returns>中间十二次尝试归自身，原任务仍只强化一次。</returns>
    [Fact]
    public async Task OriginalContextSurvivesShortTermEviction()
    {
        await using var r = await Start(profile: CanReturn, life: 1800 * Second, resumable: true);
        var task = r.Review;
        await Pause(r);
        for (int i = 0; i < 12; i++)
        {
            await r.At((62 + 2 * i) * Second);
            await r.Open();
            await r.Perform(Other);
            Assert.NotEqual(task.OperationKey, r.Review.OperationKey);
        }
        await r.At(90 * Second);
        var chosen = await r.Open();
        Assert.DoesNotContain(First, r.Desk.Earlier);
        Assert.DoesNotContain(First, r.Desk.Recent);
        Assert.Contains(First, r.Desk.Choices);
        Assert.Equal(12, Assert.Single(r.Purpose.Experience).Successes);
        Assert.Equal(CallStatus.Committed, await r.Say(chosen.Turn, First));
        Assert.Equal(task.OperationKey, r.Review.OperationKey);
        await r.At(330 * Second);
        await r.Reconcile();
        await r.Open();
        Assert.Equal(1, r.Agenda.Update!.FromTurn);
        Assert.Equal(2, r.Purpose.Experience.Length);
        Assert.Equal(13, r.Purpose.Experience.Sum(x => x.Successes));
        Assert.Empty(r.Agenda.Paths);
    }

    /// <summary>失去意识时不能主动决策。只要原版本没变化，仍允许醒后重新辨认。</summary>
    /// <param name="late">醒来时是否已经错过最后恢复点。</param>
    /// <returns>无意识不会消耗提醒、自动接回或取消资格。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SleepingDoesNotMeanTheOfferWasWithdrawn(bool late)
    {
        await using var r = await Start(profile: CanReturn, life: 1800 * Second, resumable: true);
        await Pause(r);
        async Task Width(int width) => Assert.Equal(CallStatus.Committed,
            (await r.Driver.ExecuteAsync(new("probe.span"), new { width })).Status);
        await Width(0);
        var actor = new Responses();
        await using var session = new MindSession(r.App, actor);
        var run = await session.RunUntilAsync(TimeSpan.FromSeconds(late ? 1080 : 305));
        Assert.Equal(LifeStop.Horizon, run.Stop);
        Assert.Empty(actor.Heard);
        Assert.Equal(0, Status(r).Reminders);
        Assert.Equal(late ? "Expired" : "Paused", Status(r).Stage);
        await Width(2);
        var opened = await r.Open();
        Assert.Equal(3, opened.Turn);
        Assert.Equal(!late, opened.Text.Contains(ActionChoice.Discard));
        if (late) Assert.Contains("错过", opened.Text);
        else
        {
            Assert.Equal(CallStatus.Committed, await r.Say(opened.Turn, First));
            Assert.Equal(1, Status(r).Reminders);
            Assert.Equal(245 * Second, Status(r).Away);
        }
    }

    /// <summary>到期提醒唤醒一次，预测与开窗均不核销。等待以后提醒间距逐渐拉开。</summary>
    /// <returns>明确回答前保持原提醒，下一次沿真实决定时刻计时。</returns>
    [Fact]
    public async Task RemindersOnlyAdvanceOnCommittedAttention()
    {
        await using var r = await Start(profile: CanReturn, life: 1800 * Second, resumable: true);
        await Pause(r);
        await r.At(62 * Second);
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, "先等等"));
        var expected = Next(r);
        Assert.Equal("Return", expected.Cause);
        Assert.Equal(120 * Second, expected.At);
        for (int i = 0; i < 9; i++) Assert.Equal(expected, Next(r));
        await r.At(120 * Second);
        var opened = await r.Open();
        Assert.Equal(opened, await r.Open());
        Assert.Equal(0, Status(r).Reminders);
        Assert.Equal(CallStatus.Rejected, await r.Say(opened.Turn - 1, First));
        Assert.Equal(120 * Second, Status(r).Due);
        await r.At(122 * Second);
        Assert.Equal(CallStatus.Committed, await r.Say(opened.Turn, "先等等"));
        Assert.Equal(1, Status(r).Reminders);
        Assert.Equal(242 * Second, Next(r).At);
        Assert.Equal(CallStatus.Committed, await r.Say(opened.Turn, "先等等"));
        Assert.Equal(1, Status(r).Reminders);
    }

    /// <summary>同一短语同时指向两个眼前对象，旧记忆不能替本人消歧或赋予丢弃权。</summary>
    /// <returns>两项保持原样，不新建副本，失去的普通回答窗口可重新选择。</returns>
    [Fact]
    public async Task SameWordsDoNotRecoverOrDiscardAnAmbiguousItem()
    {
        await using var r = await Start(profile: CanReturn, life: 1800 * Second, resumable: true);
        await Pause(r);
        Assert.True(await r.Send(Alternative(200 * Second, phrase: First, topic: "c")));
        var view = await r.Open();
        Assert.Equal(2, r.Desk.Choices.Count(s => s == First));
        Assert.DoesNotContain(ActionChoice.Discard, view.Text);
        Assert.Equal(CallStatus.Rejected, await r.Say(view.Turn, ActionChoice.Discard));
        Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, First));
        Assert.Equal("Ambiguous", r.Review.Stage);
        Assert.Equal("Paused", Status(r).Stage);
        Assert.Equal(0, r.Count);
    }

    /// <summary>保持内容、授权、显著度与需要不变。只改变另一件事的耗时、个人余量或重新投入的负担。</summary>
    /// <returns>越晚回来越难保留原价值，未知耗时也有不确定性。个人偏好不会改写业务权限。</returns>
    [Fact]
    public async Task TimePressureAndReentryShapeTheTrade()
    {
        static async Task<WatchMoment> Observe(int? duration, int cost = 2, int buffer = 30)
        {
            var profile = CanReturn with { Engagement = new(QuietSeconds: 5) { Resumption = new(1, cost, buffer) } };
            await using var r = await Start(profile: profile, life: 1800 * Second, resumable: true);
            var item = Alternative();
            if (duration.HasValue) item = item with
                { Options = [new("take", "origin", Other, Estimate: new(null, duration * Second))] };
            var w = await Consider(r, signal: item);
            Assert.Equal(960 * Second, w.Pause!.LatestStart);
            Assert.Equal(1200 * Second, w.Pause.FinishBy);
            Assert.Equal(duration * Second, w.Best!.Other.Effort);
            Assert.Equal(w.Current!.Net * w.Pause.Confidence / 100, w.Pause.Retained);
            Assert.Equal(w.Best.Advantage + w.Pause.Retained - w.Pause.Reentry, w.Pause.Advantage);
            Assert.Equal("Running", r.Review.Stage);
            Assert.Equal("None", Status(r).Stage);
            return w;
        }
        var brief = await Observe(5);
        var longer = await Observe(829);
        var tooLong = await Observe(896);
        var unknown = await Observe(null);
        var careful = await Observe(5, buffer: 600);
        var expensive = await Observe(5, cost: 40);
        Assert.Equal(96, brief.Pause!.Confidence);
        Assert.True(brief.Pause.Preferred);
        Assert.True(brief.Pause.Confidence > longer.Pause!.Confidence);
        Assert.True(brief.Pause.Reentry < longer.Pause.Reentry);
        Assert.True(brief.Pause.Confidence > careful.Pause!.Confidence);
        Assert.InRange(unknown.Pause!.Confidence, 1, 49);
        Assert.Equal(0, tooLong.Pause!.Confidence);
        Assert.Equal(0, tooLong.Pause.Retained);
        Assert.False(tooLong.Pause.Preferred);
        Assert.Equal(brief.Best, expensive.Best);
        Assert.Equal(brief.Current, expensive.Current);
        Assert.Equal(brief.Pause.Confidence, expensive.Pause!.Confidence);
        Assert.False(expensive.Pause.Preferred);
    }

    /// <summary>有界的个人策略参与装配校验，防止零间隔反复提醒或者不合理的负成本。</summary>
    /// <param name="interval">提醒间隔。</param>
    /// <param name="cost">重新投入的主观成本。</param>
    /// <param name="buffer">希望预留的时间。</param>
    [Theory]
    [InlineData(0, 4, 30)]
    [InlineData(61, 4, 30)]
    [InlineData(1, -1, 30)]
    [InlineData(1, 41, 30)]
    [InlineData(1, 4, 0)]
    [InlineData(1, 4, 601)]
    public void InvalidResumptionSettingsCannotEnterTheMind(int interval, int cost, int buffer)
    {
        var profile = CanReturn with { Engagement = new() { Resumption = new(interval, cost, buffer) } };
        Assert.Throws<ArgumentException>(() => new RecordedMindPlugin(
            [new("probe", "a", 100, ["stay"]), new("probe", "b", 100, ["take"])], "probe", "我有自己的打算。",
            profile: profile));
    }

    /// <summary>后台过期或外界撤回时，业务方拒绝时绝不能静默丢弃，也不能让整个宿主失效。</summary>
    /// <param name="withdraw">是否先由来源撤回。</param>
    /// <returns>单次核对停在受信复核处，保留真实进度。业务方自行给出终态后再收尾。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnconfirmedReleaseStopsOnlyThisDrive(bool withdraw)
    {
        await using var r = await Start(profile: CanReturn, life: 1800 * Second, resumable: true, fail: true);
        await Pause(r);
        var before = Status(r);
        if (withdraw) Assert.True(await r.Send(new("a", 2, "", 0, 0, [])));
        else await r.At(960 * Second + 1);
        await using var session = new MindSession(r.App, new Responses());
        var run = await session.RunUntilAsync(TimeSpan.FromSeconds(1100));
        Assert.Equal(LifeStop.ReviewRequired, run.Stop);
        Assert.Equal(0, run.Turns);
        Assert.Equal(1, run.Steps);
        Assert.Equal(before, Status(r));
        Assert.Equal("Paused", r.Review.Stage);
        Assert.Equal(CallStatus.Rejected, (await r.Driver.ExecuteAsync(new("lc.dm.prepare"))).Status);
        Assert.Equal(before, Status(r));
        await r.At(1200 * Second);
        await r.Reconcile();
        Assert.Equal("Expired", Status(r).Stage);
        Assert.Equal(before.OperationKey, Status(r).OperationKey);
        Assert.Empty(r.Purpose.Experience);
    }
}
