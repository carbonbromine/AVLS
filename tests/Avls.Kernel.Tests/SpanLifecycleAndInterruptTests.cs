// ============================================================================
// 模块分层：测试验收层 - Layer 2 & Layer 3 持续进程槽状态机与双轨中断单元测试
// 文件职责：验证持续进程管理器 (SpanManager) 的小数步长脉冲守恒定律、软中断挂起期间
//           计时严格冻结与恢复续跑、专属优雅早退的跨命名空间鉴权保护、四分类中断成因
//           精确归类，以及生命周期事件回调内部重入启动后续进程的无死锁并发安全性。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;
using Avls.Kernel.Events.Routing;
using Avls.Kernel.Events.Spans;

namespace Avls.Kernel.Tests;

/// <summary>
/// 针对持续进程槽生命周期状态机（<see cref="SpanManager"/>）与四分类中断控制流的单元测试集。
/// </summary>
public sealed class SpanLifecycleAndInterruptTests
{
    private static readonly DateTimeOffset BaseSimTime =
        new(2026, 11, 30, 8, 30, 0, TimeSpan.FromHours(8));

    /// <summary>
    /// 验证非整除小数计划时长（如 <c>PlannedMinutes = 2.5, PulseIntervalMinutes = 1.0</c>）下的脉冲守恒定律：
    /// 派发的脉冲 <c>DeltaMinutes</c> 序列严格为 <c>1.0, 1.0, 0.5</c>，总和精确等于 <c>2.5</c>，
    /// 随后自动转为完成态并派发 <see cref="KernelTopics.SpanCompleted"/> 软唤醒事件。
    /// </summary>
    [Fact]
    public async Task AdvanceTimeAsync_WithFractionalPlannedDuration_ShouldConservePulseSumAndComplete()
    {
        var clock = new ManualSimulationClock(BaseSimTime);
        var factBus = new BlindFactEventBus();
        using var spanManager = new SpanManager(clock, factBus);

        var economyNs = NamespaceId.CreateForPlugin("economy");
        var pulseDeltas = new List<double>();
        var completedEvents = new List<FactEvent>();

        using var sub = factBus.SubscribeTopic(economyNs, "kernel.span.*", (evt, _) =>
        {
            if (evt.Topic == KernelTopics.SpanPulse)
            {
                var detail = Assert.IsType<SpanLifecycleEventData>(evt.Payload[SpanDefaults.LifecycleDetailPayloadKey]);
                pulseDeltas.Add(detail.DeltaMinutes);
            }
            else if (evt.Topic == KernelTopics.SpanCompleted)
            {
                completedEvents.Add(evt);
            }

            return ValueTask.CompletedTask;
        });

        var started = await spanManager.StartSpanAsync(new SpanStartRequest
        {
            Owner = economyNs,
            SpanType = "focus_coding",
            DisplayTitle = "编写核心算法模块",
            PlannedMinutes = 2.5,
            PulseIntervalMinutes = 1.0,
            CompletionWakeupUrgency = 0.76,
            SemanticTags = ["work", "coding"],
            OpaqueContext = new Dictionary<string, object?> { ["shift_id"] = "MORNING_01" }
        });

        Assert.Equal(SpanStatus.Active, started.Status);
        Assert.Equal(0.0, started.ElapsedMinutes, precision: 9);

        // 分三次每步 1.0 分钟推进（第 3 步超出剩余 0.5 分钟，验证自动截断与尾脉冲补齐）
        clock.Advance(TimeSpan.FromMinutes(1));
        await spanManager.AdvanceTimeAsync(1.0);

        clock.Advance(TimeSpan.FromMinutes(1));
        await spanManager.AdvanceTimeAsync(1.0);

        clock.Advance(TimeSpan.FromMinutes(1));
        await spanManager.AdvanceTimeAsync(1.0);

        // 验证脉冲序列严格为 [1.0, 1.0, 0.5]，且累计和严格等于 PlannedMinutes (2.5)
        Assert.Equal(3, pulseDeltas.Count);
        Assert.Equal(1.0, pulseDeltas[0], precision: 9);
        Assert.Equal(1.0, pulseDeltas[1], precision: 9);
        Assert.Equal(0.5, pulseDeltas[2], precision: 9);
        Assert.Equal(2.5, pulseDeltas.Sum(), precision: 9);

        // 验证自然完成软唤醒事件与槽位自动释放
        Assert.Null(spanManager.GetActiveSpan());
        Assert.Empty(spanManager.GetAllActiveSpans());

        var completedEvt = Assert.Single(completedEvents);
        Assert.Equal(WakeupLevel.SoftWakeup, completedEvt.WakeupLevel);
        Assert.Equal(0.76, completedEvt.Urgency, precision: 9);
        Assert.True(completedEvt.IsVisibleToAi);
        Assert.Contains("work", (IReadOnlySet<string>)completedEvt.SemanticTags);
        Assert.Contains("coding", (IReadOnlySet<string>)completedEvt.SemanticTags);

        var completedDetail = Assert.IsType<SpanLifecycleEventData>(
            completedEvt.Payload[SpanDefaults.LifecycleDetailPayloadKey]);
        Assert.Equal(SpanStatus.Completed, completedDetail.Span.Status);
        Assert.Equal(2.5, completedDetail.Span.ElapsedMinutes, precision: 9);
        Assert.Equal(0.0, completedDetail.Span.RemainingMinutes, precision: 9);
        Assert.Equal(1.0, completedDetail.Span.ProgressRatio, precision: 9);
        Assert.Equal("MORNING_01", completedDetail.Span.OpaqueContext["shift_id"]);
    }

    /// <summary>
    /// 验证持续进程处于 <see cref="SpanStatus.SuspendedSoft"/> 软中断冻结态期间，调用
    /// <see cref="ISpanManager.AdvanceTimeAsync"/> 绝不累加 <c>ElapsedMinutes</c> 也不产生脉冲；
    /// 调用 <see cref="ISpanManager.ResumeSpanAsync"/> 恢复后可精确接续残余进度直至自然完成。
    /// </summary>
    [Fact]
    public async Task SuspendAndResume_ShouldFreezeElapsedTimeWhileSuspendedAndContinueAccuratelyAfterResume()
    {
        var clock = new ManualSimulationClock(BaseSimTime);
        var factBus = new BlindFactEventBus();
        using var spanManager = new SpanManager(clock, factBus);

        var economyNs = NamespaceId.CreateForPlugin("economy");
        var socialNs = NamespaceId.CreateForPlugin("social");
        var lifecycleTopics = new List<string>();
        var pulseDeltas = new List<double>();

        using var sub = factBus.SubscribeTopic(economyNs, "kernel.span.*", (evt, _) =>
        {
            lifecycleTopics.Add(evt.Topic);
            if (evt.Topic == KernelTopics.SpanPulse)
            {
                var detail = Assert.IsType<SpanLifecycleEventData>(evt.Payload[SpanDefaults.LifecycleDetailPayloadKey]);
                pulseDeltas.Add(detail.DeltaMinutes);
            }

            return ValueTask.CompletedTask;
        });

        await spanManager.StartSpanAsync(new SpanStartRequest
        {
            Owner = economyNs,
            SpanType = "office_work",
            DisplayTitle = "在工位处理报表",
            PlannedMinutes = 60.0,
            PulseIntervalMinutes = 15.0
        });

        // 1. 正常推进 20 分钟：触发 1 次 15 分钟脉冲，剩余 5 分钟未脉冲累积量
        await spanManager.AdvanceTimeAsync(20.0);
        var beforeSuspend = spanManager.GetActiveSpan();
        Assert.NotNull(beforeSuspend);
        Assert.Equal(20.0, beforeSuspend.ElapsedMinutes, precision: 9);
        Assert.Single(pulseDeltas);

        // 2. 因外部软中断事件冻结挂起（并验证重复挂起的幂等性）
        var triggerEvt = new FactEvent(
            source: socialNs,
            topic: "social.urgent_call",
            simTime: clock.Now,
            wakeupLevel: WakeupLevel.SoftWakeup,
            urgency: 0.78,
            isVisibleToAi: true,
            aiSummary: "快递员来电确认门牌号");

        var suspended = await spanManager.SuspendForDecisionAsync(SpanDefaults.PrimaryMutexGroup, triggerEvt);
        var suspendedAgain = await spanManager.SuspendForDecisionAsync(SpanDefaults.PrimaryMutexGroup, triggerEvt);
        Assert.NotNull(suspended);
        Assert.NotNull(suspendedAgain);
        Assert.Equal(SpanStatus.SuspendedSoft, suspended.Status);
        Assert.Single(lifecycleTopics, static t => t == KernelTopics.SpanSuspended);

        // 3. 冻结期间连续推进时钟：ElapsedMinutes 严格冻结为 20.0，绝不产生任何新脉冲
        await spanManager.AdvanceTimeAsync(30.0);
        await spanManager.AdvanceTimeAsync(90.0);

        var stillFrozen = spanManager.GetActiveSpan();
        Assert.NotNull(stillFrozen);
        Assert.Equal(SpanStatus.SuspendedSoft, stillFrozen.Status);
        Assert.Equal(20.0, stillFrozen.ElapsedMinutes, precision: 9);
        Assert.Single(pulseDeltas);

        // 4. 恢复运行后再推进剩余 40 分钟，验证精确接续之前残余的 5 分钟未脉冲量并自然完成
        var resumed = await spanManager.ResumeSpanAsync(SpanDefaults.PrimaryMutexGroup, "接完电话回到工位");
        Assert.NotNull(resumed);
        Assert.Equal(SpanStatus.Active, resumed.Status);

        await spanManager.AdvanceTimeAsync(40.0);

        Assert.Null(spanManager.GetActiveSpan());
        Assert.Equal(4, pulseDeltas.Count);
        Assert.Equal(60.0, pulseDeltas.Sum(), precision: 9);
        Assert.Equal(KernelTopics.SpanCompleted, lifecycleTopics[^1]);
    }

    /// <summary>
    /// 验证 <see cref="ISpanManager.TerminateGracefullyAsync"/> 的命名空间归属权保护：
    /// 非所属插件越权调用必须抛出 <see cref="UnauthorizedAccessException"/>；
    /// 所属插件自身调用成功终结并广播携带 <see cref="InterruptMode.PluginGraceful"/> 与自定义 <c>ExitTag</c> 的中断事件。
    /// </summary>
    [Fact]
    public async Task TerminateGracefullyAsync_ShouldEnforceNamespaceOwnershipAndEmitPluginGracefulWithExitTag()
    {
        var clock = new ManualSimulationClock(BaseSimTime);
        var factBus = new BlindFactEventBus();
        using var spanManager = new SpanManager(clock, factBus);

        var economyNs = NamespaceId.CreateForPlugin("economy");
        var healthNs = NamespaceId.CreateForPlugin("health");

        var interruptedDetails = new List<SpanLifecycleEventData>();
        using var sub = factBus.SubscribeTopic(economyNs, KernelTopics.SpanInterrupted, (evt, _) =>
        {
            var detail = Assert.IsType<SpanLifecycleEventData>(evt.Payload[SpanDefaults.LifecycleDetailPayloadKey]);
            interruptedDetails.Add(detail);
            return ValueTask.CompletedTask;
        });

        var workSpan = await spanManager.StartSpanAsync(new SpanStartRequest
        {
            Owner = economyNs,
            SpanType = "office_work",
            DisplayTitle = "公司日常坐班",
            PlannedMinutes = 240.0
        });

        await spanManager.AdvanceTimeAsync(95.0);

        // 1. 非所属插件 health 企图越权优雅结束 economy 的进程，必须当场抛出 UnauthorizedAccessException
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            spanManager.TerminateGracefullyAsync(
                callerNamespace: healthNs,
                spanId: workSpan.SpanId,
                exitTag: "spoofed_leave",
                reason: "越权伪造请假"));

        // 原进程毫发无损，依然处于 Active 且保持 95 分钟进度
        var activeAfterSpoof = spanManager.GetActiveSpan();
        Assert.NotNull(activeAfterSpoof);
        Assert.Equal(SpanStatus.Active, activeAfterSpoof.Status);
        Assert.Equal(95.0, activeAfterSpoof.ElapsedMinutes, precision: 9);
        Assert.Empty(interruptedDetails);

        // 2. 所属插件 economy 自身调用优雅早退，携带自定义 ExitTag "sick_leave"
        var terminated = await spanManager.TerminateGracefullyAsync(
            callerNamespace: economyNs,
            spanId: workSpan.SpanId,
            exitTag: "sick_leave",
            reason: "突发高烧向部门主管请病假获批");

        Assert.NotNull(terminated);
        Assert.Equal(SpanStatus.Interrupted, terminated.Status);
        Assert.Equal(95.0, terminated.ElapsedMinutes, precision: 9);
        Assert.Null(spanManager.GetActiveSpan());

        var interrupted = Assert.Single(interruptedDetails);
        Assert.Equal(InterruptMode.PluginGraceful, interrupted.InterruptMode);
        Assert.Equal("sick_leave", interrupted.ExitTag);
        Assert.Equal("突发高烧向部门主管请病假获批", interrupted.Reason);
        Assert.Null(interrupted.SupersededBy);
    }

    /// <summary>
    /// 验证互斥槽自动顶替（<see cref="InterruptMode.MutexSuperseded"/>）、通用强退原语（<see cref="InterruptMode.LlmAbrupt"/>）
    /// 与不可抗力全槽硬抢占（<see cref="InterruptMode.HardPreempt"/>）三种中断模式的精确因果顺序与元数据填充。
    /// </summary>
    [Fact]
    public async Task InterruptModes_MutexSupersededAbruptAndHardPreempt_ShouldClassifyAllCausesAccurately()
    {
        var clock = new ManualSimulationClock(BaseSimTime);
        var factBus = new BlindFactEventBus();
        using var spanManager = new SpanManager(clock, factBus);

        var economyNs = NamespaceId.CreateForPlugin("economy");
        var healthNs = NamespaceId.CreateForPlugin("health");
        var leisureNs = NamespaceId.CreateForPlugin("leisure");

        var recordedEvents = new List<(string Topic, SpanLifecycleEventData Detail)>();
        using var sub = factBus.SubscribeTopic(economyNs, "kernel.span.*", (evt, _) =>
        {
            if (evt.Topic is KernelTopics.SpanStarted or KernelTopics.SpanInterrupted)
            {
                var detail = Assert.IsType<SpanLifecycleEventData>(evt.Payload[SpanDefaults.LifecycleDetailPayloadKey]);
                recordedEvents.Add((evt.Topic, detail));
            }

            return ValueTask.CompletedTask;
        });

        // 1. 互斥槽自动顶替：上班 40 分钟后直接在同一 primary 槽启动急诊就医
        await spanManager.StartSpanAsync(new SpanStartRequest
        {
            Owner = economyNs,
            SpanType = "office_work",
            DisplayTitle = "上午坐班",
            PlannedMinutes = 240.0,
            MutexGroup = SpanDefaults.PrimaryMutexGroup
        });
        await spanManager.AdvanceTimeAsync(40.0);

        var clinicSpan = await spanManager.StartSpanAsync(new SpanStartRequest
        {
            Owner = healthNs,
            SpanType = "emergency_visit",
            DisplayTitle = "前往急诊室就诊",
            PlannedMinutes = 120.0,
            MutexGroup = SpanDefaults.PrimaryMutexGroup
        });

        Assert.Equal(clinicSpan.SpanId, spanManager.GetActiveSpan()?.SpanId);
        // 严格因果顺序：Started(office_work) -> Interrupted(office_work, MutexSuperseded) -> Started(emergency_visit)
        Assert.Equal(3, recordedEvents.Count);
        Assert.Equal(KernelTopics.SpanInterrupted, recordedEvents[1].Topic);
        Assert.Equal(InterruptMode.MutexSuperseded, recordedEvents[1].Detail.InterruptMode);
        Assert.Equal("health.emergency_visit", recordedEvents[1].Detail.SupersededBy);
        Assert.Equal(40.0, recordedEvents[1].Detail.Span.ElapsedMinutes, precision: 9);
        Assert.Equal(KernelTopics.SpanStarted, recordedEvents[2].Topic);

        // 2. 通用强退原语：推进 15 分钟后调用 InterruptAbruptlyAsync
        await spanManager.AdvanceTimeAsync(15.0);
        var abruptSnap = await spanManager.InterruptAbruptlyAsync(
            mutexGroup: SpanDefaults.PrimaryMutexGroup,
            reason: "临时决定先回家拿医保卡");

        Assert.NotNull(abruptSnap);
        Assert.Null(spanManager.GetActiveSpan());
        Assert.Equal(InterruptMode.LlmAbrupt, recordedEvents[^1].Detail.InterruptMode);
        Assert.Equal("临时决定先回家拿医保卡", recordedEvents[^1].Detail.Reason);
        Assert.Equal(15.0, recordedEvents[^1].Detail.Span.ElapsedMinutes, precision: 9);

        // 3. 不可抗力全槽硬抢占：同时激活主互斥槽与副互斥槽（后台听播客），一并被昏迷事件强制终结
        await spanManager.StartSpanAsync(new SpanStartRequest
        {
            Owner = economyNs,
            SpanType = "afternoon_work",
            DisplayTitle = "下午坐班",
            PlannedMinutes = 180.0,
            MutexGroup = SpanDefaults.PrimaryMutexGroup
        });
        await spanManager.StartSpanAsync(new SpanStartRequest
        {
            Owner = leisureNs,
            SpanType = "background_podcast",
            DisplayTitle = "后台收听科技播客",
            PlannedMinutes = 60.0,
            MutexGroup = "secondary_audio"
        });
        Assert.Equal(2, spanManager.GetAllActiveSpans().Count);

        var syncopeEvent = new FactEvent(
            source: healthNs,
            topic: "health.acute_syncope",
            simTime: clock.Now,
            wakeupLevel: WakeupLevel.HardPreempt,
            urgency: 1.0,
            isVisibleToAi: true,
            aiSummary: "突发急性低血糖昏厥");

        var preempted = await spanManager.PreemptHardAsync(syncopeEvent, targetMutexGroup: null);

        Assert.Equal(2, preempted.Count);
        Assert.Empty(spanManager.GetAllActiveSpans());
        Assert.Equal(InterruptMode.HardPreempt, recordedEvents[^2].Detail.InterruptMode);
        Assert.Equal(InterruptMode.HardPreempt, recordedEvents[^1].Detail.InterruptMode);
    }

    /// <summary>
    /// 验证锁外异步广播防死锁保障：订阅者在 <see cref="KernelTopics.SpanCompleted"/> 与
    /// <see cref="KernelTopics.SpanInterrupted"/> 回调内部直接同步读取槽位并重入调用
    /// <see cref="ISpanManager.StartSpanAsync"/> 开启后续进程时，绝不发生异步自死锁。
    /// </summary>
    [Fact]
    public async Task LifecycleCallbacks_ReenteringStartSpanAndQueryingState_ShouldNotDeadlock()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var clock = new ManualSimulationClock(BaseSimTime);
        var factBus = new BlindFactEventBus();
        using var spanManager = new SpanManager(clock, factBus);

        var travelNs = NamespaceId.CreateForPlugin("travel");
        var economyNs = NamespaceId.CreateForPlugin("economy");
        var healthNs = NamespaceId.CreateForPlugin("health");

        var eventTrace = new List<string>();

        using var sub = factBus.SubscribeTopic(economyNs, "kernel.span.*", async (evt, ct) =>
        {
            var detail = Assert.IsType<SpanLifecycleEventData>(evt.Payload[SpanDefaults.LifecycleDetailPayloadKey]);
            eventTrace.Add($"{evt.Topic}:{detail.Span.SpanType}");

            if (evt.Topic == KernelTopics.SpanCompleted && detail.Span.SpanType == "morning_commute")
            {
                // 回调时刻锁已完全释放，查询当前槽位应为空闲，并安全重入启动第二段进程
                Assert.Null(spanManager.GetActiveSpan());
                await spanManager.StartSpanAsync(new SpanStartRequest
                {
                    Owner = economyNs,
                    SpanType = "morning_work",
                    DisplayTitle = "到岗开始上午工作",
                    PlannedMinutes = 120.0
                }, causationEventId: evt.EventId, cancellationToken: ct);
            }
            else if (evt.Topic == KernelTopics.SpanInterrupted && detail.Span.SpanType == "morning_work")
            {
                // 在中断回调内再次安全重入启动第三段午休进程
                Assert.Null(spanManager.GetActiveSpan());
                await spanManager.StartSpanAsync(new SpanStartRequest
                {
                    Owner = healthNs,
                    SpanType = "lunch_nap",
                    DisplayTitle = "午饭与午休",
                    PlannedMinutes = 60.0
                }, causationEventId: evt.EventId, cancellationToken: ct);
            }
        });

        await spanManager.StartSpanAsync(new SpanStartRequest
        {
            Owner = travelNs,
            SpanType = "morning_commute",
            DisplayTitle = "早高峰地铁通勤",
            PlannedMinutes = 30.0,
            PulseIntervalMinutes = 30.0
        }, cancellationToken: cts.Token);

        // 推进 30 分钟触发 morning_commute 完成 -> 回调内自动重入启动 morning_work
        await spanManager.AdvanceTimeAsync(30.0, cts.Token).WaitAsync(cts.Token);

        var secondSpan = spanManager.GetActiveSpan();
        Assert.NotNull(secondSpan);
        Assert.Equal("morning_work", secondSpan.SpanType);

        // 中断 morning_work -> 回调内自动重入启动 lunch_nap
        await spanManager.InterruptAbruptlyAsync(
            SpanDefaults.PrimaryMutexGroup,
            "到点去吃午饭",
            cancellationToken: cts.Token).WaitAsync(cts.Token);

        var thirdSpan = spanManager.GetActiveSpan();
        Assert.NotNull(thirdSpan);
        Assert.Equal("lunch_nap", thirdSpan.SpanType);

        Assert.Equal(
            [
                $"{KernelTopics.SpanStarted}:morning_commute",
                $"{KernelTopics.SpanPulse}:morning_commute",
                $"{KernelTopics.SpanCompleted}:morning_commute",
                $"{KernelTopics.SpanStarted}:morning_work",
                $"{KernelTopics.SpanInterrupted}:morning_work",
                $"{KernelTopics.SpanStarted}:lunch_nap"
            ],
            eventTrace);
    }
}
