// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：在真实装配中检查感知时机、阅读版本、行动投入、工资守恒及被动移动，测试不代替驱动推进。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Body;
using Avls.Life.Commerce;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Messenger;
using Avls.Life.Mind;
using Avls.Life.World;
using Avls.MindLab;

namespace Avls.Life.Mind.Tests;

/// <summary>各提供者仅注册自身事实、时刻和受信投影，外部测试不预排角色开窗。</summary>
public sealed class AutonomousLifeTests
{
    private static async Task<Rig> Start(int dry = 0, int awake = 0, bool reverse = false, bool motivated = false,
        bool planning = false)
    {
        var profile = planning ? LifeAssembly.Intentional : motivated ? LifeAssembly.Disposition : Avls.MindLab.Archive.RecordedProfile.Baseline;
        if (reverse && profile is not null)
        {
            Array.Reverse(profile.Needs);
            Array.Reverse(profile.Links);
        }
        var app = LifeAssembly.Build(dryMinutes: dry, awakeMinutes: awake, reverse: reverse, profile: profile);
        await app.StartAsync();
        await LifeAssembly.OrientAsync(app);
        return new(app);
    }

    private static Accounts Ledger(Rig r) => r.Driver.Query(new("commerce.audit")).Result.ReadAs<Accounts>();
    private static MessageReceipt Letter(Rig r) =>
        r.App.Client("inbox").Query(new("im.receipt"), new { id = 1L }).Result.ReadAs<MessageReceipt>();

    /// <summary>跨过完整一天与五次失能，切换驱动的步数预算、会话和装配顺序不改变任何一轮体验。</summary>
    /// <param name="motivated">同时验证基础装配和五项竞争需要的装配。</param>
    /// <param name="planning">同时检验自主目标经过多次失能与复盘后的确定性。</param>
    /// <returns>比较两种分段下的全部决定、每段睡眠、未读信件以及日末体感与账本。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FullDayKeepsTheSameSubjectiveTimeline(bool motivated, bool planning)
    {
        async Task<(LifeEvent[] Events, string Dynamics)> ObserveDay(bool split)
        {
            await using var r = await Start(reverse: split, motivated: motivated, planning: planning);
            var start = r.App.Now;
            var goal = start + TimeSpan.FromDays(1);
            var inbox = r.App.Client("inbox");
            // 来信到达时角色刚入睡。只等待，整日没有申请阅读或回复。
            var arrival = start + TimeSpan.FromMinutes(240) + TimeSpan.FromTicks(1);
            Assert.Equal(CallStatus.Accepted, (await inbox.ScheduleAsync("im.deliver", arrival,
                new { text = "不曾打开的正文" })).Status);
            var role = new Responses();
            var service = new ServiceClock();
            List<LifeEvent> events = [];
            bool reached = false;
            for (int segment = 0; segment < 2048; segment++)
            {
                await using var session = new MindSession(r.App, role, serviceClock: service);
                var run = await session.RunUntilAsync(goal, maxTurns: 16, maxSteps: split ? 1 : 512);
                events.AddRange(run.Events);
                if (run.Stop == LifeStop.Horizon)
                {
                    reached = true;
                    break;
                }
                Assert.Equal(split ? LifeStop.StepLimit : LifeStop.TurnLimit, run.Stop);
                // 离线服务计时独立于生命时钟。每段后留足服务间隔，下一段不会依赖机器负载。
                service.Elapsed += TimeSpan.FromMinutes(1);
            }
            Assert.True(reached);
            Assert.Equal(goal, r.App.Now);
            Assert.True(events.Count > 200);
            Assert.Equal(events.Count, role.Heard.Count);
            Assert.All(events, e =>
            {
                Assert.Equal("Wait", e.Latest.Stage);
                Assert.DoesNotContain("不曾打开的正文", e.Decision!.Experience);
            });
            for (int n = 0; n < 5; n++)
            {
                var sleep = start + TimeSpan.FromMinutes(240 + 270 * n);
                var wake = sleep + TimeSpan.FromMinutes(30);
                Assert.DoesNotContain(events, e => e.At >= sleep && e.At < wake);
                Assert.Single(events, e => e.At == wake);
            }
            Assert.Equal(new MessageReceipt(true, false, ""), Letter(r));
            Assert.Equal(0, Ledger(r).Balance);
            long ninety = TimeSpan.FromMinutes(90).Ticks;
            Assert.Equal(new Vitals(ninety, ninety, 0), r.Driver.Query(new("body.check")).Result.ReadAs<Vitals>());
            if (motivated)
            {
                Assert.Contains(events, e => e.Cause == "Need");
                Assert.Equal(5, r.Dynamics.Needs.Length);
                Assert.All(r.Dynamics.Needs.Where(n => n.Key != "comfort"), n => Assert.Equal(100, n.Internal));
                Assert.Equal(95, r.Dynamics.Needs.Single(n => n.Key == "comfort").Felt);
                Assert.Equal(events[^1].At.Ticks, r.LastFocus.At);
                Assert.Equal(events.Count, r.LastFocus.Turn);
            }
            else Assert.Null(r.Dynamics.Last);
            if (planning)
            {
                Assert.Equal(events.Count, r.Agenda.Turn);
                Assert.Empty(r.Purpose.Experience);
                Assert.Contains(events, e => e.Decision!.Experience.Contains("重新想想", StringComparison.Ordinal));
                Assert.All(r.Agenda.Goals, g => Assert.Equal(0, g.Progress));
            }
            return ([.. events], JsonSerializer.Serialize(new { r.Dynamics, r.Purpose }));
        }

        var reference = await ObserveDay(false);
        var split = await ObserveDay(true);
        Assert.Equal(reference.Events, split.Events);
        Assert.Equal(reference.Dynamics, split.Dynamics);
    }

    /// <summary>未来来信不能提前唤醒或泄露。改信中断原版本的结算，再读满五秒才能回复新版本。</summary>
    /// <param name="reverse">是否逆序安装插件。</param>
    /// <returns>比较交接的准确时刻和投递者最终看到的回执。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheFullyReadVersionCanBeAnswered(bool reverse)
    {
        await using var r = await Start(reverse: reverse);
        var at = r.App.Now + TimeSpan.FromTicks(137123456);
        var read = TimeSpan.FromSeconds(5);
        var inbox = r.App.Client("inbox");
        Assert.Equal(CallStatus.Rejected, (await r.Actor.ScheduleAsync("im.deliver", at, new { text = "越权" })).Status);
        Assert.Equal(CallStatus.Rejected, (await r.Driver.ScheduleAsync("im.deliver", at, new { text = "越权" })).Status);
        Assert.Equal(CallStatus.Accepted, (await inbox.ScheduleAsync("im.deliver", at, new { text = "旧正文松柏" })).Status);
        Assert.Equal(CallStatus.Accepted, (await inbox.ScheduleAsync("im.edit", at + read - TimeSpan.FromTicks(1),
            new { id = 1L, text = "新正文芦苇" })).Status);
        var role = new Responses("等等", "查看手机消息", "查看手机消息", "回复这条消息「收到。」");
        await using var s = new MindSession(r.App, role);
        var before = await s.RunUntilAsync(at - TimeSpan.FromTicks(1));
        Assert.False(Letter(r).Found);
        Assert.DoesNotContain("未读消息", Assert.Single(role.Heard));
        Assert.Equal(LifeStop.Horizon, before.Stop);
        var first = await s.RunUntilAsync(at + read);
        Assert.Equal("NewImpression", first.Events[0].Cause);
        Assert.Equal(at, first.Events[0].At);
        Assert.Equal(at + read, Assert.Single(first.Events, x => x.Latest.Stage == "Interrupted").At);
        Assert.Equal(DriveMode.Activity, first.Next!.Mode);
        Assert.Equal("Running", first.Next.Latest.Stage);
        Assert.Equal(new MessageReceipt(true, false, ""), Letter(r));
        Assert.Equal(3, role.Heard.Count);
        Assert.All(role.Heard, x => Assert.DoesNotContain("正文", x));
        var final = await s.RunUntilAsync(at + read + read);
        Assert.Equal(LifeStop.Horizon, final.Stop);
        Assert.Equal(2, final.Events.Count(e => e.Latest.Stage == "Completed"));
        Assert.Equal(4, role.Heard.Count);
        Assert.Contains("新正文芦苇", role.Heard[^1]);
        Assert.DoesNotContain("旧正文松柏", role.Heard[^1]);
        Assert.Equal(new MessageReceipt(true, true, "收到。"), Letter(r));
    }

    /// <summary>与回顾不同步的身体阈值也能唤醒。没有要求提前调用初始入口之外的业务查询。</summary>
    /// <returns>比较渴感出现前后两个环境边界。</returns>
    [Fact]
    public async Task BodyCanWakeBetweenRevisits()
    {
        await using var r = await Start(dry: 44);
        var start = r.App.Now;
        var role = new Responses("先等等", "喝一口水");
        await using var s = new MindSession(r.App, role);
        var run = await s.RunUntilAsync(start + TimeSpan.FromMinutes(1));
        Assert.Equal(2, run.Turns);
        Assert.Equal(start + TimeSpan.FromMinutes(1), run.Events[1].At);
        Assert.Contains("现在不渴", role.Heard[0]);
        Assert.Contains("有些口渴", role.Heard[1]);
        Assert.Equal("Completed", run.Events[^1].Latest.Stage);
        Assert.Equal(0, r.Driver.Query(new("body.check")).Result.ReadAs<Vitals>().Dry);
        Assert.Equal(1, r.Driver.Query(new("world.inspect")).Result.ReadAs<WorldView>().Sites[0].Water);
    }

    /// <summary>工作中的失能由身体阈值触发。睡眠中行动超时仍会核对，来信和失败经历等醒来才可见。</summary>
    /// <param name="motivated">可选个人倾向，开启时进一步检验反馈对掌控感的影响。</param>
    /// <param name="planning">可选自主计划，开启时保证只有醒来后才学习休眠期间的真实中断。</param>
    /// <returns>覆盖独立阈值、在办中止、意识恢复和未读隐私。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SettleDuringSleepAndPerceiveOnWaking(bool motivated, bool planning)
    {
        await using var r = await Start(awake: 239, motivated: motivated, planning: planning);
        var start = r.App.Now;
        Assert.Equal(CallStatus.Accepted, (await r.App.Client("inbox").ScheduleAsync(
            "im.deliver", start + TimeSpan.FromMinutes(5), new { text = "隐藏正文" })).Status);
        var role = new Responses("练习校对");
        await using var s = new MindSession(r.App, role);
        var sleep = await s.RunUntilAsync(start + TimeSpan.FromMinutes(30));
        Assert.Equal(LifeStop.Horizon, sleep.Stop);
        Assert.Equal("Unconscious", sleep.Next!.Cause);
        Assert.Equal(start + TimeSpan.FromMinutes(12), Assert.Single(sleep.Events, e => e.Latest.Stage == "Interrupted").At);
        Assert.Single(role.Heard);
        Assert.Equal(0, Ledger(r).Skills.Single().Level);
        if (motivated)
        {
            Assert.Equal(0, r.Dynamics.Feeling.Control);
            Assert.Equal(start.Ticks, r.LastFocus.At);
        }
        if (planning)
        {
            Assert.Empty(r.Purpose.Experience);
            Assert.Null(r.Agenda.Update);
        }
        var wake = await s.RunUntilAsync(start + TimeSpan.FromMinutes(31));
        Assert.Equal(wake.Target, Assert.Single(wake.Events).At);
        Assert.Contains("没能完成", role.Heard.Last());
        Assert.Contains("未读消息", role.Heard.Last());
        Assert.DoesNotContain("隐藏正文", role.Heard.Last());
        if (planning)
        {
            var lesson = Assert.Single(r.Purpose.Experience);
            Assert.Equal((1, 0, 25, 0), (lesson.Attempts, lesson.Successes, lesson.Confidence, lesson.Habit));
            Assert.Equal("Failed", r.Agenda.Update!.Kind);
            Assert.Equal((start + TimeSpan.FromMinutes(12)).Ticks, r.Agenda.Update.Settled);
            Assert.Equal(wake.Target.Ticks, lesson.LastAt);
            Assert.Equal(1, r.Agenda.Goals.Single(g => g.Need == "security").Setbacks);
        }
        if (motivated)
        {
            Assert.True(r.Dynamics.Feeling.Control < 0);
            Assert.Equal(wake.Target.Ticks, r.LastFocus.At);
            Assert.True(r.Dynamics.Needs.Single(n => n.Key == "growth").Internal >= 60);
            Assert.Equal(0, Ledger(r).Balance);
        }
        Assert.Equal(new MessageReceipt(true, false, ""), Letter(r));
    }

    /// <summary>培训、工资与真实投入时长一一对应。轮数预算耗尽后也能核对已接纳的劳动。</summary>
    /// <returns>在入账前一刻和整点核查两方账目。</returns>
    [Fact]
    public async Task NoIncomeBeforeRealWork()
    {
        await using var r = await Start();
        var start = r.App.Now;
        var pay = start + TimeSpan.FromMinutes(8);
        var role = new Responses("练习校对", "做一份文字校对");
        await using var s = new MindSession(r.App, role);
        var first = await s.RunUntilAsync(pay - TimeSpan.FromTicks(1));
        Assert.Equal(LifeStop.Horizon, first.Stop);
        Assert.Equal("Running", first.Next!.Latest.Stage);
        Assert.Equal(start + TimeSpan.FromMinutes(3), Assert.Single(first.Events,
            e => e.Latest.Stage == "Completed").At);
        Assert.Equal(1, Ledger(r).Skills.Single().Level);
        Assert.Equal(0, Ledger(r).Balance);
        Assert.Equal(2, role.Heard.Count);
        var last = await s.RunUntilAsync(pay, maxTurns: 0);
        Assert.Equal(LifeStop.TurnLimit, last.Stop);
        Assert.Equal("Completed", Assert.Single(last.Events).Latest.Stage);
        Assert.Equal(1200, Ledger(r).Balance);
        Assert.Equal(8800, Ledger(r).Treasury);
        Assert.Equal(pay.Ticks, Assert.Single(Ledger(r).Recent).At);
        Assert.Equal(0, r.Seen.Turn);
    }

    /// <summary>被动旅程中收到的信不能强制角色并行开窗或提前到站。终结后统一呈现真正到达的环境。</summary>
    /// <returns>核对在途与抵达两次状态，收信没有自动变成阅读。</returns>
    [Fact]
    public async Task PassiveJourneyAndIncomingNotice()
    {
        await using var r = await Start();
        var start = r.App.Now;
        Assert.Equal(CallStatus.Accepted, (await r.App.Client("inbox").ScheduleAsync("im.deliver",
            start + TimeSpan.FromMinutes(3), new { text = "到哪里了" })).Status);
        var role = new Responses("坐班车去共享工作室");
        await using var s = new MindSession(r.App, role);
        var halfway = await s.RunUntilAsync(start + TimeSpan.FromMinutes(6));
        Assert.Single(role.Heard);
        Assert.Equal("Accepted", halfway.Next!.Latest.Stage);
        Assert.Equal("enroute", r.Driver.Query(new("world.inspect")).Result.ReadAs<WorldView>().Here);
        var arrived = await s.RunUntilAsync(start + TimeSpan.FromMinutes(8));
        Assert.Equal("Completed", arrived.Events[0].Latest.Stage);
        Assert.Equal("studio", r.Driver.Query(new("world.inspect")).Result.ReadAs<WorldView>().Here);
        Assert.Contains("我在共享工作室", role.Heard[^1]);
        Assert.Contains("未读消息", role.Heard[^1]);
        Assert.DoesNotContain("到哪里了", role.Heard[^1]);
        Assert.False(Letter(r).Read);
    }
}
