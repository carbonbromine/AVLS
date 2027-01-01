// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：从多个时间切分、唤醒源和在办状态检验非轮询观察、闭锁、资源丢失与同一提交根内的回滚。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using static Avls.Life.Mind.Tests.WatchRig;

namespace Avls.Life.Mind.Tests;

/// <summary>时间与角色服务预算独立。角色只能从当前窗口发表有限选择。</summary>
public sealed class MonitorBoundaryTests
{
    /// <summary>主动、不可打断和被动过程都能有感受，后两类没有提前放弃的许可。</summary>
    /// <param name="passive">被动受理。</param>
    /// <param name="mode">模式允许打断。</param>
    /// <param name="support">提供者声明了实际停止事务。</param>
    /// <returns>只有第一类能提出选择，所有原键都真实推进到完成。</returns>
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public async Task PerceptionAndInterruptionAreIndependent(bool passive, bool mode, bool support)
    {
        await using var r = await Start(passive, mode, support);
        var hold = r.Review;
        await Schedule(r, 12 * Second, Alternative(80 * Second));
        bool can = !passive && mode && support;
        var character = new Responses(ActionChoice.Continue);
        await using var session = new MindSession(r.App, character);
        var first = await session.RunUntilAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(LifeStop.Horizon, first.Stop);
        var w = Assert.Single(first.Events, e => e.Watch is not null).Watch;
        Assert.Equal(can, w!.Pulse.CanInterrupt);
        Assert.Equal(passive, w.Pulse.Passive);
        Assert.Equal(!passive, w.Pulse.Engaged);
        Assert.Equal(can ? 1 : 0, character.Heard.Count);
        Assert.Equal(hold.OperationKey, r.Review.OperationKey);
        Assert.Equal(CallStatus.Rejected, await r.Say(20, ActionChoice.Interrupt));
        await r.At(300 * Second);
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Equal(hold.OperationKey, r.Review.OperationKey);
        Assert.Equal(0, r.Count);
    }

    /// <summary>在投入途中失去容量。经过的时间并没有变成业务贡献，恢复后仍是原键。</summary>
    /// <returns>三十秒无分配把完成点推迟三十秒，选择继续没有重启或补回投入。</returns>
    [Fact]
    public async Task TimeWithoutAGrantIsExcluded()
    {
        await using var r = await Start();
        var role = new Responses(ActionChoice.Continue, ActionChoice.Continue);
        await using var session = new MindSession(r.App, role);
        long key = r.Review.OperationKey;
        async Task<WatchMoment> Change(long seconds, int amount)
        {
            await r.At(seconds * Second);
            Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("probe.points"), new { amount })).Status);
            var run = await session.RunUntilAsync(r.App.Now);
            Assert.Equal(LifeStop.Horizon, run.Stop);
            var w = Assert.Single(run.Events, e => e.Watch is not null).Watch!;
            Assert.Equal("Participation", w.Cause);
            Assert.Equal(key, w.Pulse.OperationKey);
            Assert.Equal(60 * Second, w.Pulse.Effective);
            Assert.Equal(240 * Second, w.Current!.Effort);
            Assert.Equal(amount > 0, w.Pulse.Engaged);
            return w;
        }
        Assert.Contains("没法继续投入", (await Change(60, 0)).Voice);
        Assert.DoesNotContain("没法继续投入", (await Change(90, 100)).Voice);
        await r.At(330 * Second - 1);
        await r.Reconcile();
        Assert.Equal("Running", r.Review.Stage);
        await r.At(330 * Second);
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Equal(key, r.Review.OperationKey);
        Assert.Equal(2, role.Heard.Count);
    }

    /// <summary>同刻多条投递只形成一个观察。落选线索不得进入权衡，换版后只读最后一版。</summary>
    /// <param name="reverse">倒序装配插件。</param>
    /// <returns>一轮只有一个焦点，原承诺和落选项都不能扩宽它。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettlesAllMessagesBeforeAttention(bool reverse)
    {
        await using var r = await Start(reverse: reverse, profile: Profile with { Breadth = 1 });
        await Schedule(r, 10 * Second, Alternative(100 * Second) with { Text = "已消失的文字" });
        await Schedule(r, 10 * Second, Alternative(20 * Second, 2) with { Text = "最后一版" });
        await Schedule(r, 10 * Second, Alternative(100 * Second, salience: 1, phrase: "旁事", topic: "c")
            with { Text = "落选的文字" });
        await using var session = new MindSession(r.App, new Responses());
        var run = await session.RunUntilAsync(TimeSpan.FromSeconds(10), 0);
        Assert.Equal(LifeStop.TurnLimit, run.Stop);
        var w = Assert.Single(run.Events).Watch!;
        Assert.Equal("b", Assert.Single(w.Selected).Topic);
        Assert.Equal(1, w.Width);
        Assert.Equal(30 * Second, w.Best!.Until);
        Assert.Contains("最后一版", r.Seen.Text);
        Assert.DoesNotContain("已消失", r.Seen.Text);
        Assert.DoesNotContain("旁事", r.Seen.Text);
        Assert.DoesNotContain("落选", r.Seen.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(w.Turn, ActionChoice.Continue));
        Assert.Equal(0, r.Count);
    }

    /// <summary>一旦失去意识，不能开窗或回答。唤醒时不补看已经到期的机会。</summary>
    /// <returns>已过期的刺激既不进入本人记忆，也不留下可执行的候选项。</returns>
    [Fact]
    public async Task UnconsciousPeriodIsNotAQueueOfCommands()
    {
        await using var r = await Start();
        async Task Span(int width) => Assert.Equal(CallStatus.Committed,
            (await r.Driver.ExecuteAsync(new("probe.span"), new { width })).Status);
        await Span(0);
        await Schedule(r, 10 * Second, Alternative(4 * Second));
        var role = new Responses("先等等");
        await using var session = new MindSession(r.App, role);
        var unconscious = await session.RunUntilAsync(TimeSpan.FromSeconds(16));
        Assert.Empty(unconscious.Events);
        Assert.Equal(DriveMode.Activity, Next(r).Mode);
        Assert.Equal(0, r.Seen.Turn);
        await Span(2);
        var finished = await session.RunUntilAsync(TimeSpan.FromSeconds(300));
        Assert.DoesNotContain(finished.Events, e => e.Watch is { Best: not null });
        Assert.DoesNotContain(Other, Assert.Single(role.Heard));
        Assert.Equal(1, Assert.Single(r.Purpose.Experience).Successes);
    }

    /// <summary>安静的周期检查只做本地感知，不消耗角色轮数，也不会连续触发已核销的需要。</summary>
    /// <returns>核对观察次数、查询无副作用、单调边界和最后的实际完成。</returns>
    [Fact]
    public async Task QuietChecksNeverConsumeARoleBudget()
    {
        var policy = Profile with { Engagement = new(1, 5) };
        await using var r = await Start(profile: policy);
        var first = Next(r);
        for (int i = 0; i < 20; i++) Assert.Equal(first, Next(r));
        Assert.Equal(DriveMode.Observe, first.Mode);
        Assert.Equal(60 * Second, first.At);
        await using var session = new MindSession(r.App, new Responses());
        var run = await session.RunUntilAsync(TimeSpan.FromMinutes(5), 0);
        Assert.Equal(LifeStop.TurnLimit, run.Stop);
        Assert.Equal(0, run.Turns);
        var observations = run.Events.Where(e => e.Watch is not null).Select(e => e.Watch!).ToArray();
        Assert.Equal([60L, 120L, 180L, 240L], observations.Select(w => w.At / Second));
        Assert.All(observations, w => Assert.Equal(0, w.Turn));
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Equal(DriveMode.Mind, Next(r).Mode);
    }

    /// <summary>在没有预计终点和新刺激时跨越完整授权日，反复用尽推进预算，不应要求角色轮次。</summary>
    /// <returns>连续核对同一笔有效投入，到期边界先撤销分配，不再多看一次或冒领完成。</returns>
    [Fact]
    public async Task DayLongActionKeepsLocalTimeUntilAuthorityExpires()
    {
        var policy = Profile with { Engagement = new(10, 5) };
        await using var r = await Start(profile: policy, life: 2 * TimeSpan.TicksPerDay, forecast: 0);
        var key = r.Review.OperationKey;
        var role = new Responses();
        await using var session = new MindSession(r.App, role);
        int seen = 0;
        var end = TimeSpan.FromDays(1);
        for (int segment = 0; ; segment++)
        {
            Assert.True(segment < 32);
            var run = await session.RunUntilAsync(end, maxTurns: 0, maxSteps: 32);
            Assert.Equal(0, run.Turns);
            foreach (var item in run.Events)
            {
                if (item.Watch is not { } w) continue;
                Assert.Equal(++seen * 10 * TimeSpan.TicksPerMinute, w.At);
                Assert.Equal(w.At, w.Pulse.Effective);
                Assert.Equal(key, w.Pulse.OperationKey);
                Assert.Equal(0, w.Turn);
            }
            if (run.Stop == LifeStop.StepLimit) continue;
            Assert.Equal(LifeStop.TurnLimit, run.Stop);
            break;
        }
        Assert.Equal(end, r.App.Now);
        Assert.Equal(143, seen);
        Assert.Empty(role.Heard);
        Assert.Equal("Interrupted", r.Review.Stage);
        Assert.Equal(key, r.Review.OperationKey);
        Assert.Equal(0, r.Count);
        Assert.Equal(DriveMode.Mind, Next(r).Mode);
        long Effective() => r.Driver.Query(new("uncertain.effective")).Result.GetInt64();
        Assert.Equal(end.Ticks, Effective());
        await r.At(end.Ticks + TimeSpan.TicksPerHour);
        Assert.Equal(end.Ticks, Effective());
    }

    /// <summary>投递之外的内生需要能让忙碌角色在增长越过阈值时重新考虑。</summary>
    /// <returns>准确核对增长触发时刻，持续高压不会重复要求表态。</returns>
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public async Task APressureBoundaryAloneCanInterruptConcentration(int reviewMinutes)
    {
        var profile = Profile with { Engagement = new(reviewMinutes, 5) };
        profile.Needs[1] = new("b", "顾及另一件事", 100, 49, TimeSpan.FromMinutes(100));
        await using var r = await Start(profile: profile);
        var role = new Responses(ActionChoice.Continue);
        await using var session = new MindSession(r.App, role);
        var run = await session.RunUntilAsync(TimeSpan.FromSeconds(299));
        var w = Assert.Single(run.Events, e => e.Watch is { Turn: > 0 }).Watch!;
        Assert.Equal("Need", w.Cause);
        Assert.Equal(60 * Second, w.At);
        Assert.Single(role.Heard);
        Assert.Null(w.Best);
        Assert.Equal(1, r.LastFocus.Turn);
        Assert.Equal(0, r.Count);
    }

    /// <summary>切小外部目标、交换插件顺序、重建会话和每次只给一步，均不能改变观察、选择和原键。</summary>
    /// <returns>比对完整的提交事件、对话与最终主观状态。</returns>
    [Fact]
    public async Task SegmentationDoesNotMoveTheDecision()
    {
        async Task<string> Run(bool split, bool granular)
        {
            await using var r = await Start(reverse: split, profile: Profile with { Engagement = new(1, 15) });
            await Schedule(r, 31 * Second + 9, Alternative(100 * Second, salience: 45));
            await Schedule(r, 32 * Second, Alternative(70 * Second, 2, 41));
            await Schedule(r, 109 * Second + 1, Alternative(50 * Second, 3));
            var role = new Responses(Enumerable.Repeat(ActionChoice.Continue, 12).ToArray());
            var events = new List<LifeEvent>();
            var meter = new ServiceClock();
            var finish = TimeSpan.FromTicks(300 * Second - 1);
            for (int iteration = 0; iteration < 256 && r.App.Now < finish; iteration++)
            {
                await using var session = new MindSession(r.App, role, serviceClock: meter);
                var goal = granular && finish - r.App.Now > TimeSpan.FromSeconds(13)
                    ? r.App.Now.Add(TimeSpan.FromSeconds(13)) : finish;
                var run = await session.RunUntilAsync(goal, maxSteps: split ? 1 : 256);
                Assert.True(run.Stop is LifeStop.Horizon or LifeStop.StepLimit);
                events.AddRange(run.Events);
                meter.Elapsed += TimeSpan.FromMinutes(1);
            }
            Assert.Equal(finish, r.App.Now);
            Assert.Contains(events, e => e.Watch?.At == 109 * Second + 1);
            await r.At(300 * Second);
            await r.Reconcile();
            await r.Open();
            return JsonSerializer.Serialize(new { events, role.Heard, r.Agenda, r.Dynamics });
        }
        var whole = await Run(false, false);
        Assert.Equal(whole, await Run(false, true));
        Assert.Equal(whole, await Run(true, true));
    }

    /// <summary>只有明确提供终态证据才允许释放原安排，单独返回真仍会导致整根失败。</summary>
    /// <returns>连同表态消费与注意窗口一起回滚，原业务和授权均保留。</returns>
    [Fact]
    public async Task StopWithoutNewEvidenceRollsBack()
    {
        await using var r = await Start(fail: true);
        await Schedule(r, 10 * Second, Alternative());
        await using var session = new MindSession(r.App, new Responses());
        var run = await session.RunUntilAsync(TimeSpan.FromSeconds(10), 0);
        Assert.Equal(LifeStop.TurnLimit, run.Stop);
        var original = r.Seen;
        var old = r.Review;
        Assert.Equal(CallStatus.Rejected, await r.Say(original.Turn, ActionChoice.Interrupt));
        Assert.Equal(original, r.Seen);
        Assert.Equal(old, r.Review);
        Assert.Equal(DriveMode.Reconsider, Next(r).Mode);
        Assert.Equal(0, Revision(r).Turn);
        Assert.Empty(r.Purpose.Experience);
        Assert.Equal(CallStatus.Committed, await r.Say(original.Turn, ActionChoice.Continue));
        await r.At(300 * Second);
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Equal(old.OperationKey, r.Review.OperationKey);
    }

    /// <summary>中断能力只能是同一提供者声明的本地名称，不能挂在被动动作上。</summary>
    [Fact]
    public void RejectsInvalidStopBindings()
    {
        static ActionSpec Spec(Effect effect, string command) => new ActionSpec("tag", "effort.start",
            [new("mode", 1, 1)], [new("Started", effect)], IdPath: "sessionId") { InterruptCommand = command };
        Assert.Throws<ArgumentException>(() => ActionBinding.For<Attempt, Outcome>(Spec(Effect.Running, "foreign.stop")));
        Assert.Throws<ArgumentException>(() => ActionBinding.For<Attempt, Outcome>(Spec(Effect.Accepted, "stop")));
        Assert.Throws<ArgumentException>(() => ActionBinding.For<Attempt, Outcome>(Spec(Effect.Done, "stop")));
    }
}
