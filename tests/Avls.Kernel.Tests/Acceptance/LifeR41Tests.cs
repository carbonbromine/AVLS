// ============================================================================
// 模块分层：Test - 连续生活验收（Avls.Kernel.Tests.Acceptance）
// 文件职责：核对整数阈值、分段不变性、历史裁剪、八日连续主线和离线最低生活规则。
// ============================================================================

using System.Text.Json;
using Avls.LifeCorePrototype;
using Avls.Framework;

namespace Avls.Kernel.Tests.Acceptance;

/// <summary>所有时钟驱动都由宿主进行。比较领域结果，不假定不同切分具有相同 Revision。</summary>
public sealed class LifeR41Tests
{
    private const long Minute = TimeSpan.TicksPerMinute;
    private static readonly TimeSpan Start = LifeScenarios.Start;

    private static async Task Slice(AvlsApplication app, TimeSpan end, int mode)
    {
        var random = new Random(41);
        while (app.Now < end)
        {
            long remaining = (end - app.Now).Ticks;
            long delta = mode switch
            {
                1 => Minute,
                2 => TimeSpan.TicksPerSecond,
                3 => random.NextInt64(1, 90 * TimeSpan.TicksPerSecond),
                _ => remaining
            };
            var at = app.Now + TimeSpan.FromTicks(Math.Min(delta, remaining));
            Assert.Equal(CallStatus.Succeeded, (await app.AdvanceToAsync(at)).Status);
            Assert.Equal(at, app.Now);
        }
    }

    private static async Task<AvlsApplication> Activities(bool reverse)
    {
        if (!reverse) return await LifeScenarios.ActivitiesAsync();
        List<ActivityEntry> entries = [new(new("work", 1, 80, 50), 0, 80, ActivityMode.Active, false)];
        var app = AvlsApplication.CreateBuilder().StartAt(Start).UseManualClock()
            .AddPrincipal("audit").AddPrincipal("events").AddPrincipal("llm")
            .AddPlugin<MindPlugin>().AddPlugin(new PlannerPlugin(entries, 100, 100, false))
            .AddPlugin(new BehaviorPlugin(entries, false)).AddPlugin(new InjuryPlugin(80)).Build();
        await app.StartAsync();
        return app;
    }

    /// <summary>D02 直接使用原型 InjuryPlugin。阈值跨越与同刻到期操作都在首个合法 tick 裁决。</summary>
    /// <param name="mode">整段、每分钟、每秒或随机。</param>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ExactThresholdAt0950AndSameInstantUse(int mode)
    {
        var hit = Start + TimeSpan.FromMinutes(50);
        foreach (var reverse in new[] { false, true })
        {
            await using var app = await Activities(reverse);
            var audit = app.Client("audit");
            var events = app.Client("events");
            var command = await events.ScheduleAsync("health.use_capacity", hit);
            Assert.Equal(CallStatus.Accepted, command.Status);
            var work = Assert.IsType<WorkRef>(command.Work);
            await Slice(app, hit - TimeSpan.FromTicks(1), mode);
            var before = audit.Read<InjuryStatus>("health.inspect");
            Assert.True(before.Health > 30);
            Assert.False(before.Severe);
            Assert.Equal(WorkState.Pending, events.Inspect(work));
            Assert.Equal(ActivityMode.Active, Assert.Single(audit.Read<List<ActivityEntry>>("behavior.inspect")).Mode);
            Assert.Empty(audit.Read<MindReport>("mind.inspect").Stimuli);
            var at = await app.Reach(50);
            Assert.Equal(new InjuryStatus(30, true), audit.Read<InjuryStatus>("health.inspect"));
            Assert.Equal(WorkState.Rejected, events.Inspect(work));
            Assert.Equal(["TimeBoundary", "RejectionSettlement"], at.Commits.Select(c => c.Source));
            for (int tick = 0; tick <= 1; tick++)
            {
                await Slice(app, hit + TimeSpan.FromTicks(tick), mode);
                var activity = Assert.Single(audit.Read<List<ActivityEntry>>("behavior.inspect"));
                Assert.Equal(ActivityMode.Paused, activity.Mode);
                Assert.Equal(0, activity.Allocated);
                Assert.Equal(50, activity.Progress);
                Assert.Equal(40, audit.Read<Plan>("attention.inspect").EffectiveCapacity);
                Assert.True(audit.Read<InjuryStatus>("health.inspect").Severe);
                var signals = audit.Read<MindReport>("mind.inspect");
                Assert.Equal(new Stimulus("health.severe_injury", 0.95, "predicted-decay", hit.Ticks),
                    Assert.Single(signals.Stimuli));
                Assert.Equal(hit.Ticks, Assert.Single(signals.Requests).CreatedAt);
            }
        }
    }

    /// <summary>F01 精确保留半刻余数，认识与能力改变发生在不同的时间边界。</summary>
    /// <param name="mode">整段、逐分、逐秒或随机。</param>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task SixMinutesOfActualWriting(int mode)
    {
        foreach (var reverse in new[] { false, true })
        {
            await using var day = await ContinuousLife.CreateAsync(reverse: reverse);
            var app = day.Runtime;
            var audit = app.Client("audit");
            var initial = day.Model.Observe();
            await Choose(day, "write");
            if (mode != 0)
            {
                await Slice(app, Start + TimeSpan.FromMinutes(5), mode);
                Assert.Equal(initial, day.Model.Observe());
                Assert.Equal(new Agenda("write", 1, 1, 10 * Minute, true), audit.Read<Agenda>("agenda.inspect"));
                await Slice(app, Start + TimeSpan.FromMinutes(6), mode);
                Assert.Equal("头晕", day.Model.Observe()?.Evidence);
                Assert.Equal(11 * Minute, audit.Read<Agenda>("agenda.inspect").HalfTicks);
            }
            await Slice(app, Start + TimeSpan.FromMinutes(10), mode);
            Assert.Equal(new Agenda("", 0, 0, 12 * Minute, true), audit.Read<Agenda>("agenda.inspect"));
            Assert.Equal(new SubjectiveView(2, "clinic", "routine", "头晕",
                Start.Ticks + 6 * Minute, Start.Ticks + 7 * Minute, Start.Ticks + 12 * Minute), day.Model.Observe());
            Assert.Equal(1, audit.Read<DecisionLog>("mind.inspect").Charges);
        }
    }

    private static async Task Choose(ContinuousLife day, string action)
    {
        var view = Assert.IsType<SubjectiveView>(day.Model.Observe());
        var message = new LifeIntent(view.Turn, $"r{view.Turn}", action, view.Target);
        Assert.Equal("已接收", await day.Model.SubmitAsync(message));
    }

    /// <summary>F01 双手活动与写作共用资源，换新回合也不能多分配或重复收费。</summary>
    [Fact]
    public async Task TwoHandActivityExcludesConcurrentWriting()
    {
        await using var day = await ContinuousLife.CreateAsync();
        var app = day.Runtime;
        var audit = app.Client("audit");
        await Choose(day, "pack");
        Assert.Equal(new Agenda("pack", 2, 2, 0, true), audit.Read<Agenda>("agenda.inspect"));
        await app.Client("events").Run("place.look");
        await app.Reach(1);
        await Choose(day, "write");
        Assert.Equal(1, audit.Read<DecisionLog>("mind.inspect").Charges);
        Assert.Equal(2, audit.Read<Agenda>("agenda.inspect").Hands);
        await app.Reach(3);
        Assert.Equal(new Agenda("", 0, 2, 0, true), audit.Read<Agenda>("agenda.inspect"));
    }

    /// <summary>F01 第 129 条刺激及其后仍能提交，旧响应即使已不在去重窗口也不会指向新请求。</summary>
    [Fact]
    public async Task Over128StimuliAndNoReusedIdentifiersAfterEviction()
    {
        await using var app = await LifeScenarios.ActivitiesAsync();
        var audit = app.Client("audit");
        var llm = app.Client("llm");
        async Task Add(int i, double severity) =>
            await app.Client("events").Run("mind.stimulus", new { source = "sensor", severity, summary = $"s{i}", minutes = 3 });
        Task<CallResult<JsonElement>> Reply(int id) =>
            llm.ExecuteAsync(new("mind.respond"), new { id, generation = 1, key = $"k{id}", action = "ack" });
        for (int i = 1; i <= 150; i++) await Add(i, 0.1);
        var list = audit.Read<MindReport>("mind.inspect").Stimuli;
        Assert.Equal(24, list.Count);
        Assert.Equal("s127", list[0].Summary);
        Assert.Equal("s150", list[^1].Summary);
        await app.Reach(1);
        for (int i = 1; i <= 32; i++)
        {
            await Add(i, 0.9);
            Assert.Equal(CallStatus.Committed, (await Reply(i)).Status);
        }
        await Add(33, 0.9);
        Assert.Equal(CallStatus.Rejected, (await Reply(1)).Status);
        var log = audit.Read<MindReport>("mind.inspect");
        Assert.Equal(24, log.Keys.Count);
        Assert.Equal(17, log.Requests.Count);
        Assert.Equal(33, Assert.Single(log.Requests, r => r.Status == CognitiveRequestStatus.Pending).RequestId);
        await app.Reach(4);
        log = audit.Read<MindReport>("mind.inspect");
        Assert.Equal(1, log.FallbackCount);
        Assert.Equal(16, log.Requests.Count);
        Assert.Equal(0, app.PendingWorkCount);
    }

    /// <summary>F01 外部建议积压时，必达健康边界仍能记录刺激与实施失能处置。</summary>
    [Fact]
    public async Task SaturatedRequestsCannotFaultMandatoryThreshold()
    {
        await using var app = await LifeScenarios.ActivitiesAsync();
        var events = app.Client("events");
        var args = new { source = "sensor", severity = 0.9, summary = "需要复核", minutes = 51 };
        for (int i = 0; i < 16; i++) await events.Run("mind.stimulus", args);
        Assert.Equal(CallStatus.Rejected, (await events.ExecuteAsync(new("mind.stimulus"), args)).Status);
        await app.Reach(50);
        var audit = app.Client("audit");
        Assert.True(audit.Read<InjuryStatus>("health.inspect").Severe);
        var log = audit.Read<MindReport>("mind.inspect");
        Assert.Equal(16, log.Requests.Count);
        Assert.Equal("health.severe_injury", log.Stimuli[^1].Source);
        await app.Reach(51);
        Assert.Equal(16, audit.Read<MindReport>("mind.inspect").FallbackCount);
    }

    /// <summary>F01 旧通勤夹具的感知列表和独立建议账同样有界，已淘汰的超时排期安全退出。</summary>
    [Fact]
    public async Task JourneyUsesMonotonicIdAfterPruning()
    {
        await using var app = await LifeScenarios.JourneyAsync();
        var model = new ScriptedLlmAdapter(app.Client("llm"));
        var audit = app.Client("audit");
        for (int i = 1; i <= 40; i++)
        {
            await app.Client("events").Run("perception.record_symptom", new { summary = $"s{i}" });
            Assert.Equal(CallStatus.Committed, (await model.DecideAsync(i, 1, $"k{i}", "ack")).Status);
        }
        Assert.Equal(CallStatus.Rejected, (await model.DecideAsync(1, 1, "k1", "ack")).Status);
        Assert.Equal(32, audit.Read<List<string>>("perception.signals").Count);
        var report = audit.Read<AdviceReport>("cognition.inspect");
        Assert.Equal(16, report.Requests.Count);
        Assert.Equal(16, report.AppliedKeys.Count);
        Assert.Equal(40, report.Requests[^1].RequestId);
        await app.Reach(5);
        Assert.Equal(41, Assert.Single(model.ObserveWorldContext().Requests).RequestId);
    }

    /// <summary>F02 同一人物的完整八日主线。等待、交付、阅读、恢复和再次选择逐一验证。</summary>
    /// <param name="wait">报告实际等待分钟数。</param>
    /// <param name="extended">是否延长恢复。</param>
    [Theory]
    [InlineData(10, false)]
    [InlineData(40, true)]
    public async Task OnePersonEightDaysReportAndExplicitRestart(int wait, bool extended)
    {
        await using var day = await ContinuousLife.CreateAsync(wait, extended);
        var app = day.Runtime;
        var audit = app.Client("audit");
        PlaceState Place() => audit.Read<PlaceState>("place.inspect");
        Agenda Plan() => audit.Read<Agenda>("agenda.inspect");
        await Choose(day, "write");
        await app.Reach(5);
        Assert.Equal(1, Plan().Rate);
        Assert.Equal("桌上的稿件", day.Model.Observe()?.Evidence);
        await app.Reach(6);
        Assert.Equal("头晕", day.Model.Observe()?.Evidence);
        await app.Reach(10);
        Assert.Equal(12 * Minute, Plan().HalfTicks);
        await Choose(day, "move");
        Assert.Equal("walking", Place().Location);
        await app.Reach(14);
        Assert.Equal("walking", Place().Location);
        await app.Reach(15);
        var position = Place();
        Assert.Equal("clinic", position.Location);
        Assert.Equal(0, position.Fish);
        var cast = await app.Client("events").ExecuteAsync(new("place.fish"));
        Assert.Equal("LOCATION", cast.Code);
        Assert.Equal(position, Place());
        await app.Reach(14 + wait);
        Assert.False(Place().Ready);
        await app.Reach(15 + wait);
        Assert.True(Place().Ready);
        Assert.Equal("waiting", day.Model.Observe()?.Target);
        await app.Reach(16 + wait);
        Assert.Equal("可领取报告", day.Model.Observe()?.Evidence);
        await app.Reach(17 + wait);
        await Choose(day, "read");
        Assert.Equal("read", Plan().Focus);
        await app.Reach(18 + wait);
        Assert.False(Place().Read);
        Assert.Equal("可领取报告", day.Model.Observe()?.Evidence);
        await app.Reach(19 + wait);
        Assert.Equal(extended ? "延长观察" : "短时观察", day.Model.Observe()?.Evidence);
        Assert.True(Place().Read);
        int recovery = 19 + wait + (extended ? 120 : 30);
        await app.Reach(recovery - 1);
        Assert.Equal(0, Plan().Rate);
        await app.Reach(recovery);
        Assert.Equal(new Agenda("", 0, 2, 12 * Minute, true), Plan());
        Assert.Equal(3, audit.Read<DecisionLog>("mind.inspect").Charges);
        await app.Reach(recovery + 1);
        await Choose(day, "write");
        Assert.Equal("write", Plan().Focus);
        await app.Reach(8 * 24 * 60);
        Assert.Equal(4, audit.Read<DecisionLog>("mind.inspect").Charges);
        // 13 点的首次短休释放写作占用，之后不自动复工。
        Assert.Equal(new Agenda("", 0, 2, (6 + 240 - recovery - 1) * 2 * Minute, true), Plan());
        Assert.Equal("clinic", Place().Location);
        Assert.Equal(0, app.PendingWorkCount);
        CheckOffline(audit);
    }

    /// <summary>F01 真实移动完成后，原先被空间拒绝的行动才能增加库存。</summary>
    [Fact]
    public async Task SameFishingActionRequiresArrival()
    {
        await using var day = await ContinuousLife.CreateAsync();
        var app = day.Runtime;
        var events = app.Client("events");
        PlaceState Place() => app.Client("audit").Read<PlaceState>("place.inspect");
        await app.Reach(10);
        await Choose(day, "move");
        await app.Reach(27);
        await Choose(day, "read");
        await app.Reach(60);
        Assert.Equal("clinic", Place().Location);
        Assert.Equal("LOCATION", (await events.ExecuteAsync(new("place.fish"))).Code);
        await events.Run("place.depart");
        Assert.Equal("walking", Place().Location);
        Assert.Equal("LOCATION", (await events.ExecuteAsync(new("place.fish"))).Code);
        Assert.Equal(0, Place().Fish);
        await app.Reach(66);
        Assert.Equal("river", Place().Location);
        await Choose(day, "fish");
        await Choose(day, "fish");
        Assert.Equal(1, Place().Fish);
        Assert.Equal("river", Place().Location);
    }

    private static void CheckOffline(CapabilityClient audit)
    {
        var routine = audit.Read<RoutineState>("routine.inspect");
        Assert.Equal(24, routine.Meals);
        Assert.Equal(6, routine.Food);
        Assert.Equal(0, routine.Misses);
        Assert.Equal(8, routine.Sleeps);
        Assert.Equal(24, routine.Rests);
        Assert.Equal(long.MaxValue, routine.WakeAt);
        Assert.False(audit.Read<DecisionLog>("mind.inspect").Active);
    }

    /// <summary>F02 完全离线或开工后断线，等待中的回合释放，首次响应均发生在阈值处。</summary>
    /// <param name="started">是否开工后断线。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EightDaysWithoutReplies(bool started)
    {
        await using var day = await ContinuousLife.CreateAsync();
        var app = day.Runtime;
        var audit = app.Client("audit");
        if (started) await Choose(day, "write");
        await app.Reach(5);
        Assert.False(audit.Read<DecisionLog>("mind.inspect").Active);
        await app.Reach(6);
        Assert.True(audit.Read<DecisionLog>("mind.inspect").Active);
        await app.Reach(12);
        Assert.False(audit.Read<DecisionLog>("mind.inspect").Active);
        await app.Reach(179);
        Assert.Equal(0, audit.Read<RoutineState>("routine.inspect").Meals);
        await app.Reach(180);
        Assert.Equal(1, audit.Read<RoutineState>("routine.inspect").Meals);
        await app.Reach(240);
        Assert.False(audit.Read<Agenda>("agenda.inspect").Awake);
        await app.Reach(250);
        Assert.True(audit.Read<Agenda>("agenda.inspect").Awake);
        await app.Reach(780);
        Assert.False(audit.Read<Agenda>("agenda.inspect").Awake);
        await app.Reach(1260);
        Assert.True(audit.Read<Agenda>("agenda.inspect").Awake);
        await app.Reach(8 * 24 * 60);
        CheckOffline(audit);
        Assert.Equal(started ? 1 : 0, audit.Read<DecisionLog>("mind.inspect").Charges);
        Assert.Equal(new Agenda("", 0, 0, started ? 12 * Minute : 0, true), audit.Read<Agenda>("agenda.inspect"));
        Assert.Equal(0, app.PendingWorkCount);
    }

    /// <summary>F02 无食物不扣库存，补货不会使重试提前，首次重试准点执行。</summary>
    [Fact]
    public async Task HungerRetriesAfterThirtyMinutes()
    {
        await using var day = await ContinuousLife.CreateAsync(food: 0);
        var app = day.Runtime;
        RoutineState Read() => app.Client("audit").Read<RoutineState>("routine.inspect");
        await app.Reach(180);
        Assert.Equal(1, Read().Misses);
        Assert.Equal(0, Read().Food);
        Assert.Equal((Start + TimeSpan.FromMinutes(210)).Ticks, Read().MealAt);
        await app.Client("events").Run("routine.restock");
        await app.Reach(209);
        Assert.Equal(0, Read().Meals);
        await app.Reach(210);
        Assert.Equal(1, Read().Meals);
        Assert.Equal(0, Read().Food);
        Assert.Equal(1, Read().Misses);
    }
}
