// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：让原劳动或练习与独立阅读、休息、乘车交错，用生产插件核实进度、期限和归属。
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

/// <summary>只预置角色表态与外界条件。世界怎样变化完全由真实提供者决定。</summary>
public sealed class ReturnIntegrationTests
{
    private const string Work = "做一份誊写";
    private const string Study = "练习速记";
    private const string Letter = "稍后还要核对一件事。";
    private const long Second = TimeSpan.TicksPerSecond;
    private const long Minute = TimeSpan.TicksPerMinute;
    private const long Begin = 9 * TimeSpan.TicksPerHour;

    private static async Task<Rig> Start(int minutes, bool reverse = false, int awake = 0, int dry = 0,
        bool message = true, int reminder = 3, int delay = 60, bool semantic = false, bool fatigue = false)
    {
        var profile = LifeAssembly.Resumable with
        {
            Breadth = 4,
            Engagement = new(QuietSeconds: 5) { Resumption = new(reminder) }
        };
        if (fatigue) profile = profile with { Criteria = [.. profile.Criteria!,
            new("comfort", "body", "feeling", "tired", "疲惫程度", "级", 1, 0)] };
        var app = LifeAssembly.Build(dry, awake, reverse: reverse, profile: profile, semantic: semantic,
            jobs: [new("n", "誊写", "速记", 0, minutes, minutes, 973, 1541)]);
        await app.StartAsync();
        await LifeAssembly.OrientAsync(app);
        if (message)
            Assert.Equal(CallStatus.Accepted, (await app.Client("inbox").ScheduleAsync("im.deliver",
                app.Now.Add(TimeSpan.FromSeconds(delay)), new { text = Letter })).Status);
        return new(app);
    }

    private static ResumptionView Hold(Rig r) =>
        r.Driver.Query(new("lc.mind.resumption")).Result.ReadAs<ResumptionView>();

    private static Accounts Wallet(Rig r) => r.Driver.Query(new("commerce.audit")).Result.ReadAs<Accounts>();
    private static MessageReceipt Mail(Rig r) =>
        r.App.Client("inbox").Query(new("im.receipt"), new { id = 1L }).Result.ReadAs<MessageReceipt>();

    private static TimeSpan At(long seconds) => TimeSpan.FromTicks(Begin + seconds * Second);

    /// <summary>工作或学习中收到一封信。让出一分钟后取得的进度，读完才看见正文，交接后接回。</summary>
    /// <param name="study">选择培训或劳动。</param>
    /// <param name="reverse">是否颠倒装配顺序。</param>
    /// <returns>核对有效投入、原键、收入预测误差、技能、机会变化与个人经历。</returns>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ReadAndReturnExactlyOnce(bool study, bool reverse)
    {
        await using var r = await Start(5, reverse);
        string choice = study ? Study : Work;
        var role = new Responses(choice, ActionChoice.Pause, "查看手机消息", choice, "先等等");
        await using var session = new MindSession(r.App, role);
        var first = await session.RunUntilAsync(At(60));
        Assert.Equal(LifeStop.Horizon, first.Stop);
        var before = Assert.Single(first.Events, e => e.Latest.Stage == "Paused").Latest;
        Assert.Equal(2, before.Turn);
        Assert.Equal(Minute, Hold(r).Saved);
        Assert.Equal(4 * Minute, Hold(r).Remaining);
        Assert.False(Mail(r).Read);
        Assert.DoesNotContain(Letter, role.Heard[1]);
        Assert.Null(r.Valuation.Received);
        Assert.Empty(r.Purpose.Experience);

        await session.RunUntilAsync(At(67) - TimeSpan.FromTicks(1));
        Assert.False(Mail(r).Read);
        Assert.Equal("read", r.Review.Action);
        Assert.NotEqual(before.OperationKey, r.Review.OperationKey);
        Assert.DoesNotContain(Letter, role.Heard[2]);
        // 相同业务位置不能同时开第二份，仍能获知原报价和余额。
        Assert.DoesNotContain(study ? Work : Study, role.Heard[2]);
        Assert.Contains("余额", role.Heard[2]);
        Assert.NotEqual(0, Hold(r).OperationKey);
        var back = await session.RunUntilAsync(At(67));
        Assert.True(Mail(r).Read);
        Assert.Contains(Letter, role.Heard[3]);
        var resumed = Assert.Single(back.Events, e => e.Latest.Stage == "Resumed").Latest;
        Assert.Equal(before.ActivityId, resumed.ActivityId);
        Assert.Equal(before.OperationKey, resumed.OperationKey);
        Assert.Equal(7 * Second, Hold(r).Away);
        Assert.Equal(3, r.Agenda.Update!.FromTurn);
        Assert.Equal("查看手机消息", r.Agenda.Update.Phrase);
        Assert.Null(r.Valuation.Received);
        if (!study) Assert.Equal(4 * Minute, Assert.Single(r.Valuation.Choices).EffortTicks);

        await session.RunUntilAsync(At(307) - TimeSpan.FromTicks(1));
        Assert.Equal(0, Wallet(r).Balance);
        Assert.Equal(0, Wallet(r).Skills.Single().Level);
        Assert.Single(r.Purpose.Experience);
        var end = await session.RunUntilAsync(At(307));
        Assert.Equal(LifeStop.Horizon, end.Stop);
        var completed = Assert.Single(end.Events, e => e.Latest.Stage == "Completed");
        Assert.Equal(before.OperationKey, completed.Latest.OperationKey);
        Assert.Equal(At(307), completed.At);
        Assert.Equal(2, r.Purpose.Experience.Length);
        Assert.All(r.Purpose.Experience, x => Assert.Equal(1, x.Successes));
        Assert.Equal(1, r.Agenda.Update!.FromTurn);
        Assert.Equal(Begin, r.Agenda.Update.Decided);
        Assert.Equal(At(307).Ticks, r.Agenda.Update.Settled);
        Assert.Equal(study ? 1 : 0, Wallet(r).Skills.Single().Level);
        Assert.Equal(study ? 0 : 973, Wallet(r).Balance);
        Assert.Equal(10000, Wallet(r).Balance + Wallet(r).Treasury);
        if (study) Assert.Null(r.Valuation.Received);
        else
        {
            var deposit = Assert.Single(Wallet(r).Recent);
            Assert.Equal(At(307).Ticks, deposit.At);
            var lesson = r.Valuation.Received!;
            Assert.Equal(1, lesson.FromTurn);
            Assert.Equal(1541, lesson.Expected);
            Assert.Equal(973, lesson.Delta);
            Assert.True(lesson.Surprise < 0);
            Assert.Equal(5 * Minute, lesson.EffortTicks);
            Assert.Equal(lesson.EffortTicks, lesson.LearnedEffort);
            Assert.Equal(5 * Minute, Assert.Single(r.Valuation.Choices).EffortTicks);
        }
    }

    /// <summary>原任务最晚返回时刻在车程内经过，正在受理的旅程不能被当作原任务结算。</summary>
    /// <param name="split">是否频繁切分驱动并重建会话。</param>
    /// <returns>搁置过期时先收尾，保留正在进行的被动旅程，不提前到达。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LapseCannotStealAnotherHandoff(bool split)
    {
        await using var r = await Start(2, split);
        var role = new Responses(Work, ActionChoice.Pause, "坐班车去共享工作室", "先等等");
        List<LifeEvent> events = [];
        async Task Reach(TimeSpan goal)
        {
            for (int i = 0; i < 80; i++)
            {
                await using var session = new MindSession(r.App, role);
                var run = await session.RunUntilAsync(goal, maxSteps: split ? 1 : 256);
                events.AddRange(run.Events);
                if (run.Stop == LifeStop.StepLimit) continue;
                Assert.Equal(LifeStop.Horizon, run.Stop);
                return;
            }
            Assert.Fail("推进没有收敛。");
        }
        await Reach(At(420));
        Assert.Equal("Accepted", r.Review.Stage);
        long ride = r.Review.OperationKey;
        Assert.Equal("Paused", Hold(r).Stage);
        Assert.NotEqual(ride, Hold(r).OperationKey);
        Assert.Equal(3, role.Heard.Count);
        await Reach(At(420) + TimeSpan.FromTicks(1));
        Assert.Equal("Expired", Hold(r).Stage);
        Assert.Equal(At(420).Ticks + 1, Hold(r).At);
        Assert.Equal(ride, r.Review.OperationKey);
        Assert.Equal("Accepted", r.Review.Stage);
        Assert.Empty(Wallet(r).Recent);
        await Reach(At(542));
        Assert.Equal(ride, Assert.Single(events, e => e.Latest.Stage == "Completed").Latest.OperationKey);
        Assert.Empty(Wallet(r).Recent);
        Assert.Equal(4, role.Heard.Count);
        Assert.Contains("错过", role.Heard[3]);
        Assert.Contains("我做完了", role.Heard[3]);
        Assert.Equal(3, r.Agenda.Update!.FromTurn);
        Assert.Equal(1, Assert.Single(r.Purpose.Experience).Successes);
        Assert.DoesNotContain("OperationKey", string.Join("", role.Heard));
    }

    /// <summary>第二项正在休息。分开的提醒要指向旧工作，并保留两份互相独立的结果归属。</summary>
    /// <returns>时钟继续走，原工作进度冻结。真正完成休息和劳动后才各学一次。</returns>
    [Fact]
    public async Task AReminderDuringAnotherActivityIsNotATransfer()
    {
        await using var r = await Start(15, awake: 119, message: false, reminder: 1, fatigue: true);
        var role = new Responses(Work, ActionChoice.Pause, "休息一会儿");
        await using var session = new MindSession(r.App, role);
        Assert.Equal(LifeStop.Horizon, (await session.RunUntilAsync(At(62))).Stop);
        var paused = Hold(r);
        Assert.Equal("Paused", paused.Stage);
        Assert.Equal(At(120).Ticks, paused.Due);
        long rest = r.Review.OperationKey;
        Assert.NotEqual(paused.OperationKey, rest);
        foreach ((int when, int count, int next) in new[] { (120, 1, 240), (240, 2, 480), (480, 3, 960) })
        {
            var run = await session.RunUntilAsync(At(when), 0);
            Assert.Equal(LifeStop.TurnLimit, run.Stop);
            var moment = Assert.Single(run.Events, e => e.Watch is { Turn: > 0 }).Watch!;
            Assert.Equal("Return", moment.Cause);
            Assert.Equal(rest, moment.Pulse.OperationKey);
            Assert.Null(moment.Pause);
            Assert.Contains(Work, r.Seen.Text);
            Assert.Contains("搁置", r.Seen.Text);
            Assert.Equal(count - 1, Hold(r).Reminders);
            Assert.Equal(CallStatus.Rejected, await r.Say(moment.Turn, ActionChoice.Pause));
            Assert.Equal(CallStatus.Rejected, await r.Say(moment.Turn, Work));
            Assert.Equal(CallStatus.Rejected, await r.Say(moment.Turn, ActionChoice.Discard));
            Assert.Equal(CallStatus.Committed, await r.Say(moment.Turn, ActionChoice.Continue));
            Assert.Equal(count, Hold(r).Reminders);
            Assert.Equal(At(next).Ticks, Hold(r).Due);
            Assert.Equal(paused.Saved, Hold(r).Saved);
        }
        var resting = await session.RunUntilAsync(At(662), 0);
        Assert.Equal(LifeStop.TurnLimit, resting.Stop);
        Assert.Equal(rest, Assert.Single(resting.Events, e => e.Latest.Stage == "Completed").Latest.OperationKey);
        var view = await r.Open();
        Assert.Equal(3, r.Valuation.Received!.FromTurn);
        Assert.Equal(10 * Minute, r.Valuation.Received!.EffortTicks);
        Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, Work));
        Assert.Equal(602 * Second, Hold(r).Away);
        await r.At(At(1502).Ticks);
        await r.Reconcile();
        Assert.Equal(paused.OperationKey, r.Review.OperationKey);
        Assert.Equal("Completed", Hold(r).Stage);
        await r.Open();
        Assert.Equal(1, r.Valuation.Received!.FromTurn);
        Assert.Equal(15 * Minute, r.Valuation.Received!.EffortTicks);
        Assert.Equal(973, Wallet(r).Balance);
        Assert.Equal(2, r.Purpose.Experience.Sum(x => x.Successes));
    }

    /// <summary>同一原话与解释在有效期内只能建议、确认一次。超时的解释或确认不能把旧机会变成新任务。</summary>
    /// <param name="late">等待超时的步骤。</param>
    /// <returns>对比过期前、解释等待中、确认前与确认等待中四条路径，核验交接、余额与经验。</returns>
    [Theory]
    [InlineData("none")]
    [InlineData("interpret")]
    [InlineData("confirm")]
    [InlineData("between")]
    public async Task MeaningCannotReactivateAnOldPermission(string late)
    {
        await using var r = await Start(2, semantic: true);
        var initial = await r.Open();
        int work = Array.IndexOf(r.Desk.Choices, Work) + 1;
        Assert.True(work > 0);
        Assert.Equal(CallStatus.Committed, await r.Say(initial.Turn, Work));
        Assert.Equal(CallStatus.Committed, await r.Resolve(r.Request, "now", work));
        await using var session = new MindSession(r.App, new Responses());
        var run = await session.RunUntilAsync(At(60), 0);
        Assert.Equal(LifeStop.TurnLimit, run.Stop);
        Assert.Equal(CallStatus.Committed, await r.Say(r.Seen.Turn, ActionChoice.Pause));
        var hold = Hold(r);
        Assert.Equal(At(420).Ticks, hold.LatestStart);
        await r.At(At(412).Ticks);
        var back = await r.Open();
        int pick = Array.IndexOf(r.Desk.Choices, Work) + 1;
        Assert.True(pick > 0);
        Assert.Equal(CallStatus.Committed, await r.Say(back.Turn, "我打算接着把手里剩下的那部分完成。"));
        var request = r.Request;
        Assert.Equal("Interpreting", r.Review.Stage);
        Assert.Equal(CallStatus.Rejected, await r.Say(back.Turn, ActionChoice.Discard));
        if (late == "interpret")
        {
            await r.At(hold.LatestStart + 1);
            Assert.Equal(CallStatus.Rejected, await r.Resolve(request, "now", pick));
            Assert.Equal(0, r.Request.Turn);
        }
        else if (late == "between")
        {
            Assert.Equal(CallStatus.Committed, await r.Resolve(request, "now", pick));
            Assert.Equal("Proposed", r.Review.Stage);
            await r.At(hold.LatestStart + 1);
        }
        else
        {
            Assert.Equal(CallStatus.Committed, await r.Resolve(request, "now", pick));
            Assert.Equal(CallStatus.Committed, await r.Resolve(request, "now", pick));
            Assert.Equal(CallStatus.Rejected, await r.Resolve(request, "negative", 0));
            Assert.Equal("Proposed", r.Review.Stage);
            Assert.Equal("Paused", Hold(r).Stage);
            await r.At(At(414).Ticks);
            var next = await r.Open();
            Assert.Contains("确认这样做", next.Text);
            Assert.DoesNotContain(ActionChoice.Discard, next.Text);
            Assert.Equal(CallStatus.Rejected, await r.Say(next.Turn, ActionChoice.Discard));
            if (late == "confirm")
            {
                await r.At(hold.LatestStart + 1);
                Assert.Equal(CallStatus.Rejected, await r.Say(next.Turn, "确认这样做。"));
            }
            else
            {
                Assert.Equal(CallStatus.Committed, await r.Say(next.Turn, "确认这样做。"));
                Assert.Equal(CallStatus.Committed, await r.Say(next.Turn, "确认这样做。"));
                Assert.Equal("Resumed", r.Review.Stage);
                Assert.Equal(hold.OperationKey, r.Review.OperationKey);
                await r.At(At(474).Ticks);
                await r.Reconcile();
                Assert.Equal("Completed", Hold(r).Stage);
                await r.Open();
                Assert.Equal(1, r.Valuation.Received!.FromTurn);
                Assert.Single(Wallet(r).Recent);
                return;
            }
        }
        await r.Reconcile();
        Assert.Equal("Expired", Hold(r).Stage);
        Assert.Equal(0, r.Request.Turn);
        var fresh = await r.Open();
        Assert.DoesNotContain("确认这样做", fresh.Text);
        Assert.Contains("错过", fresh.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(fresh.Turn, "我先想一下。"));
        Assert.Null(r.Request.Previous);
        Assert.Empty(Wallet(r).Recent);
        Assert.Empty(r.Purpose.Experience);
    }
}
