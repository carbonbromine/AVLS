// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：比较相同感受到达时的剩余投入、延迟损失与本人选择，复核真实业务后果和学习归属。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Body;
using Avls.Life.Commerce;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Messenger;
using Avls.MindLab;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>不读取待执行命令，不伪造提供者回执。全部变化经过生产装配。</summary>
public sealed class InActionTests
{
    private const string Work = "做一份资料整理";
    private const string Practice = "练习录入";
    private const long Minute = TimeSpan.TicksPerMinute;
    private static RecordedProfile Full => LifeAssembly.Adaptive with { Breadth = 4 };

    private sealed class Role(string[] script, string? response = null) : IEngagedCharacter
    {
        internal List<string> Main { get; } = [];
        internal List<string> Reviews { get; } = [];
        internal List<string> Preferences { get; } = [];

        /// <inheritdoc/>
        public Task<string> DecideAsync(string experience, CancellationToken cancellation)
        {
            Main.Add(experience);
            return Task.FromResult(Main.Count > script.Length ? "先等等" : script[Main.Count - 1]);
        }

        /// <inheritdoc/>
        public Task<string> WeighAsync(string experience, string preference, CancellationToken cancellation)
        {
            Reviews.Add(experience);
            Preferences.Add(preference);
            return Task.FromResult(response ?? preference);
        }
    }

    private static async Task<Rig> Start(int minutes = 40, int dry = 89, int awake = 0, bool reverse = false,
        RecordedProfile? profile = null, int pay = 1200, int? posted = null, bool semantic = false)
    {
        var app = LifeAssembly.Build(dry, awake, reverse: reverse, profile: profile ?? Full, semantic: semantic,
            jobs: [new("entry", "资料整理", "录入", 0, 3, minutes, pay, posted)]);
        await app.StartAsync();
        await LifeAssembly.OrientAsync(app);
        return new(app);
    }

    private static Accounts Wallet(Rig r) => r.Driver.Query(new("commerce.audit")).Result.ReadAs<Accounts>();
    private static Direction Next(Rig r) => r.Driver.Query(new("lc.dm.next")).Result.ReadAs<Direction>();
    private static Vitals Body(Rig r) => r.Driver.Query(new("body.check")).Result.ReadAs<Vitals>();

    /// <summary>阅读中断后同一封信仍然未读。重新选择时原文必须等第二次读足，另一封仍然不可见。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadingRequiresAFullNewInterval(bool reverse)
    {
        await using var r = await Start(dry: 0, reverse: reverse, profile: Full with { Engagement = new(QuietSeconds: 1) });
        var inbox = r.App.Client("inbox");
        MessageReceipt Letter(long id) => inbox.Query(new("im.receipt"), new { id }).Result.ReadAs<MessageReceipt>();
        var t = r.App.Now;
        Assert.Equal(1L, (await inbox.ExecuteAsync(new("im.deliver"), new { text = "甲信的正文" })).Result.GetInt64());
        Assert.Equal(CallStatus.Accepted, (await inbox.ScheduleAsync("im.deliver", t.Add(TimeSpan.FromSeconds(2)),
            new { text = "乙信的正文" })).Status);
        var role = new Role(["查看手机消息", "查看手机消息"], ActionChoice.Interrupt);
        await using var session = new MindSession(r.App, role);
        var run = await session.RunUntilAsync(t.Add(TimeSpan.FromSeconds(4)));
        var stopped = Assert.Single(run.Events, e => e.Latest.Stage == "Stopped");
        Assert.Equal("read", stopped.Latest.Action);
        Assert.NotEqual(stopped.Latest.OperationKey, r.Review.OperationKey);
        Assert.Equal("Interrupted", r.Agenda.Update!.Kind);
        Assert.Empty(r.Purpose.Experience);
        Assert.All(role.Main.Concat(role.Reviews), s => Assert.DoesNotContain("信的正文", s));
        var almost = t.Add(TimeSpan.FromSeconds(9)).Ticks - 1;
        await session.RunUntilAsync(TimeSpan.FromTicks(almost));
        Assert.False(Letter(1).Read);
        await session.RunUntilAsync(TimeSpan.FromTicks(almost + 1));
        Assert.True(Letter(1).Read);
        Assert.False(Letter(2).Read);
        Assert.Empty(Letter(1).Answer);
        Assert.Contains("甲信的正文", role.Main[^1]);
        Assert.DoesNotContain("乙信的正文", role.Main[^1]);
        Assert.Equal(1, Assert.Single(r.Purpose.Experience).Attempts);
    }

    /// <summary>主动放弃短休时，身体继续计时，直到后来真正休息完毕才认领这一次的恢复。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoRecoveryUntilRestActuallyFinishes(bool reverse)
    {
        var profile = Full with { Criteria = [.. Full.Criteria!,
            new("comfort", "body", "feeling", "tired", "疲惫程度", "级", 1, 0)] };
        await using var r = await Start(dry: 0, awake: 120, reverse: reverse, profile: profile);
        var start = r.App.Now;
        Assert.Equal(CallStatus.Accepted, (await r.App.Client("inbox").ScheduleAsync("im.deliver",
            start.Add(TimeSpan.FromMinutes(1)), new { text = "不应透露" })).Status);
        var role = new Role(["休息一会儿", "休息一会儿"], ActionChoice.Interrupt);
        await using var session = new MindSession(r.App, role);
        var run = await session.RunUntilAsync(start.Add(TimeSpan.FromSeconds(62)));
        var stopped = Assert.Single(run.Events, e => e.Latest.Stage == "Stopped");
        Assert.Equal("rest", stopped.Latest.Action);
        Assert.Equal("Interrupted", r.Agenda.Update!.Kind);
        Assert.Null(r.Valuation.Received);
        Assert.Empty(r.Purpose.Experience);
        Assert.Equal("Short", r.Valuation.Readings.Single(x => x.Need == "comfort").State);
        Assert.Equal("Running", r.Review.Stage);
        Assert.NotEqual(stopped.Latest.OperationKey, r.Review.OperationKey);
        var due = start.Add(TimeSpan.FromSeconds(662));
        await session.RunUntilAsync(due - TimeSpan.FromTicks(1));
        Assert.Equal(120 * Minute + (due - start).Ticks - 1, Body(r).AwakeTime);
        await session.RunUntilAsync(due);
        Assert.Equal(30 * Minute + (due - start).Ticks, Body(r).AwakeTime);
        Assert.Equal(3, r.Valuation.Received!.FromTurn);
        Assert.Equal(10 * Minute, r.Valuation.Received.EffortTicks);
        Assert.Equal(-1, r.Valuation.Received.Delta);
        Assert.Equal(1, Assert.Single(r.Purpose.Experience).Successes);
        Assert.All(role.Main.Concat(role.Reviews), s => Assert.DoesNotContain("不应透露", s));
    }

    /// <summary>只切换在办策略。感到不适的时刻会提前，身体变化、工作量、工资与学习次数不能改变。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MonitoringChangesAwarenessWithoutCreatingWork(bool enabled)
    {
        await using var r = await Start(minutes: 5, profile: Full with { Engagement = enabled ? new() : null });
        var role = new Role([Work], ActionChoice.Continue);
        await using var session = new MindSession(r.App, role);
        long start = r.App.Now.Ticks;
        var before = await session.RunUntilAsync(TimeSpan.FromTicks(start + Minute - 1));
        Assert.Single(role.Main);
        Assert.Empty(role.Reviews);
        Assert.DoesNotContain(before.Events, e => e.Watch is not null);
        Assert.Equal(90 * Minute - 1, Body(r).Dry);
        var edge = await session.RunUntilAsync(TimeSpan.FromTicks(start + Minute));
        Assert.Equal(90 * Minute, Body(r).Dry);
        Assert.Equal(enabled ? 1 : 0, role.Reviews.Count);
        Assert.Equal(enabled ? 1 : 0, edge.Events.Count(e => e.Watch is not null));
        if (enabled) Assert.Contains("嗓子干得很难受", role.Reviews[0]);
        Assert.Empty(Wallet(r).Recent);
        Assert.Null(r.Valuation.Received);
        Assert.Empty(r.Purpose.Experience);
        var end = await session.RunUntilAsync(TimeSpan.FromTicks(start + 5 * Minute));
        Assert.Equal(LifeStop.Horizon, end.Stop);
        Assert.Equal(2, role.Main.Count);
        Assert.Contains("嗓子干得很难受", role.Main[1]);
        Assert.Equal(start + 5 * Minute, Assert.Single(Wallet(r).Recent).At);
        Assert.Equal(1200, Wallet(r).Balance);
        Assert.Equal(1, Assert.Single(r.Purpose.Experience).Attempts);
        Assert.Equal(1, r.Valuation.Received!.FromTurn);
        Assert.Equal(5 * Minute, r.Valuation.Received.EffortTicks);
        Assert.Equal(enabled ? 3 : 2, r.LastFocus.Turn);
    }

    /// <summary>完全一样的需要和预告，只改变剩余工时。对照继续和放弃两个实际结果。</summary>
    /// <param name="minutes">需要的有效劳动分钟。</param>
    /// <param name="interrupt">在此配置下是否应当选择放弃。</param>
    /// <returns>按本人倾向表态，并核对实际投入、技能、账本、记忆和目标进度。</returns>
    [Theory]
    [InlineData(3, false)]
    [InlineData(40, true)]
    public async Task RemainingTimeChangesTheChoice(int minutes, bool interrupt)
    {
        await using var r = await Start(minutes);
        var start = r.App.Now;
        var role = new Role(interrupt ? [Work, "喝一口水"] : [Work]);
        await using var session = new MindSession(r.App, role);
        var first = await session.RunUntilAsync(start + TimeSpan.FromMinutes(1));
        Assert.Equal(LifeStop.Horizon, first.Stop);
        var watch = Assert.Single(first.Events, e => e.Watch is not null).Watch!;
        Assert.Equal(start.Ticks + Minute, watch.At);
        Assert.Equal("Urgent", watch.Cause);
        Assert.Equal(1, watch.FromTurn);
        Assert.Equal(2, watch.Turn);
        Assert.Equal(1, watch.Pulse.OperationKey);
        Assert.Equal(Minute, watch.Pulse.Effective);
        Assert.Equal((minutes - 1) * Minute, watch.Current!.Effort);
        Assert.Equal("喝一口水", watch.Best!.Other.Phrase);
        Assert.Equal(interrupt, watch.PreferSwitch);
        Assert.Equal(interrupt, watch.Best.Advantage > watch.Margin);
        Assert.Equal(watch.Best.DelayCost - watch.Current!.Net - watch.Friction, watch.Best.Advantage);
        Assert.InRange(watch.Best.DelayCost, 0, watch.Best.Other.Net);
        Assert.Contains("嗓子干得很难受", Assert.Single(role.Reviews));
        Assert.DoesNotContain("嗓子干得很难受", role.Main[0]);
        Assert.Equal(interrupt ? "Stopped" : "Continued", first.Events.Single(e => e.Cause == "Reconsider").Latest.Stage);
        Assert.Equal(1, r.LastFocus.Turn);
        Assert.Equal(95, r.Dynamics.Needs.Single(n => n.Key == "comfort").Felt);
        Assert.Empty(Wallet(r).Recent);
        Assert.Empty(r.Purpose.Experience);
        Assert.Null(r.Valuation.Received);

        if (interrupt)
        {
            Assert.Equal("Stopped", r.Review.Stage);
            Assert.Equal("Feedback", Next(r).Cause);
            Assert.Equal(90 * Minute, Body(r).Dry);
            var revised = await session.RunUntilAsync(r.App.Now.Add(TimeSpan.FromSeconds(2)));
            Assert.Equal(LifeStop.Horizon, revised.Stop);
            Assert.Equal("Interrupted", r.Agenda.Update!.Kind);
            Assert.Equal(1, r.Agenda.Update.FromTurn);
            Assert.Equal("comfort", r.Agenda.Focus);
            Assert.Equal("喝一口水", r.Agenda.Steps.First());
            Assert.DoesNotContain(r.Agenda.Goals, g => g.Progress > 0 || g.Setbacks > 0);
            Assert.Empty(r.Purpose.Experience);
            Assert.Null(r.Valuation.Received);
            Assert.Contains("已经停下", role.Main[1]);
            Assert.Equal(0, Body(r).Dry);
            Assert.NotEqual(watch.Pulse.OperationKey, r.Review.OperationKey);
            await r.At(start.Ticks + 4 * minutes * Minute);
            Assert.Empty(Wallet(r).Recent);
            Assert.Equal(10000, Wallet(r).Treasury);
        }
        else
        {
            var finished = await session.RunUntilAsync(start.Add(TimeSpan.FromMinutes(minutes)));
            Assert.Equal(LifeStop.Horizon, finished.Stop);
            Assert.Equal(start.Ticks + minutes * Minute, Assert.Single(Wallet(r).Recent).At);
            Assert.Equal(1200, Wallet(r).Balance);
            Assert.Equal(1, r.Valuation.Received!.FromTurn);
            Assert.Equal(minutes * Minute, r.Valuation.Received!.EffortTicks);
            Assert.Equal(1, r.Agenda.Update!.FromTurn);
            Assert.Equal(1, Assert.Single(r.Purpose.Experience).Attempts);
            Assert.Equal(1, r.Agenda.Goals.Single(g => g.Need == "security").Progress);
        }
    }

    /// <summary>本人可以推翻倾向。中断行动后同一提供者能立刻接受另一项行动。</summary>
    /// <param name="reverse">插件顺序。</param>
    /// <returns>经过原尝试的完成与超时边界，只有新尝试留下技能。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VoluntaryStopFreesTheOriginalProvider(bool reverse)
    {
        await using var r = await Start(3, reverse: reverse);
        var start = r.App.Now;
        var role = new Role([Work, Practice], ActionChoice.Interrupt);
        await using var session = new MindSession(r.App, role);
        var run = await session.RunUntilAsync(start + TimeSpan.FromSeconds(242));
        Assert.Equal(LifeStop.Horizon, run.Stop);
        Assert.Equal(ActionChoice.Continue, Assert.Single(role.Preferences));
        var stopped = Assert.Single(run.Events, e => e.Latest.Stage == "Stopped");
        var completed = Assert.Single(run.Events, e => e.Latest.Stage == "Completed");
        Assert.NotEqual(stopped.Latest.OperationKey, completed.Latest.OperationKey);
        Assert.Equal(start.Add(TimeSpan.FromSeconds(242)), completed.At);
        Assert.Equal(1, Wallet(r).Skills.Single().Level);
        Assert.Empty(Wallet(r).Recent);
        Assert.Equal(Practice, Assert.Single(r.Purpose.Experience).Phrase);
        Assert.Null(r.Valuation.Received);
        await r.At(start.Ticks + 15 * Minute);
        Assert.Equal(1, Wallet(r).Skills.Single().Level);
        Assert.Empty(Wallet(r).Recent);
    }

    /// <summary>先结清同刻的完成与消息，再交付真实收益。端点不再允许撤销。</summary>
    /// <param name="reverse">正向和反向装配。</param>
    /// <returns>没有在办表态，原键已经确实到账一次。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionBeatsAConcurrentSignal(bool reverse)
    {
        await using var r = await Start(1, reverse: reverse);
        var end = r.App.Now + TimeSpan.FromMinutes(1);
        Assert.Equal(CallStatus.Accepted, (await r.App.Client("inbox").ScheduleAsync("im.deliver", end,
            new { text = "没读到的正文" })).Status);
        var role = new Role([Work], ActionChoice.Interrupt);
        await using var session = new MindSession(r.App, role);
        var run = await session.RunUntilAsync(end);
        Assert.Equal(LifeStop.Horizon, run.Stop);
        Assert.Empty(role.Reviews);
        Assert.DoesNotContain(run.Events, e => e.Watch is not null);
        Assert.Contains("我做完了", role.Main[1]);
        Assert.DoesNotContain("没读到的正文", role.Main[1]);
        Assert.Single(Wallet(r).Recent);
        Assert.Equal(1200, r.Valuation.Received!.Delta);
    }

    /// <summary>观察可以跨步数和会话边界保留。普通表态、套用旧选择和改便签均不能越过在办门。</summary>
    /// <param name="semantic">是否启用独立解释。</param>
    /// <returns>同一选择的回放幂等，另一句不能更改已经确认的结果。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecisionWindowIsBoundAndIdempotent(bool semantic)
    {
        await using var r = await Start(semantic: semantic);
        if (semantic)
        {
            var seen = await r.Open();
            int i = Array.IndexOf(r.Desk.Choices, Work);
            Assert.True(i >= 0);
            Assert.Equal(CallStatus.Committed, await r.Say(seen.Turn, Work));
            Assert.Equal(CallStatus.Committed, await r.Resolve(r.Request, "now", i + 1));
        }
        else Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, Work));
        var role = new Role([]);
        await using var session = new MindSession(r.App, role);
        var target = r.App.Now + TimeSpan.FromMinutes(1);
        var run = await session.RunUntilAsync(target, maxTurns: 0);
        Assert.Equal(LifeStop.TurnLimit, run.Stop);
        Assert.Equal(DriveMode.Reconsider, run.Next!.Mode);
        Assert.Empty(role.Reviews);
        var active = r.Seen;
        Assert.Equal(2, active.Turn);
        Assert.Equal("engaged", r.Desk.Mode);
        Assert.Empty(r.Desk.Choices);
        Assert.Contains("我正在", active.Text);
        Assert.DoesNotContain("OperationKey", active.Text);
        Assert.Equal(active, await r.Open());
        Assert.Equal(0, r.Request.Turn);
        var forged = await r.Driver.ExecuteAsync(new("lc.mind.stage_note"),
            new { turn = active.Turn, text = ActionChoice.Continue, note = new ThoughtNote("", "drop", "", []) });
        Assert.Equal(CallStatus.Rejected, forged.Status);
        foreach (string wrong in new[] { "先等等", "喝一口水", "确认这样做", "我决定中断当前行动，马上喝水" })
            Assert.Equal(CallStatus.Rejected, await r.Say(active.Turn, wrong));
        Assert.Equal(CallStatus.Rejected, await r.Say(999, ActionChoice.Interrupt));
        Assert.Equal(active, r.Seen);
        Assert.Equal(CallStatus.Committed, await r.Say(active.Turn, ActionChoice.Interrupt));
        var review = r.Review;
        Assert.Equal("Stopped", review.Stage);
        Assert.Equal(CallStatus.Committed, await r.Say(active.Turn, ActionChoice.Interrupt));
        Assert.Equal(CallStatus.Rejected, await r.Say(active.Turn, ActionChoice.Continue));
        Assert.Equal(review, r.Review);
        Assert.Empty(Wallet(r).Recent);
        Assert.Equal(0, r.Seen.Turn);
        Assert.Equal(["lc.dm.intend", "lc.mind.observe"], r.Actor.Discover().Select(x => x.Name).Order().ToArray());
    }
}
