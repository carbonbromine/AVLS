// ============================================================================
// 模块分层：测试验收层 - Layer 2 紧迫度校准、施密特防震荡、屏障仲裁与单飞邮箱单元测试
// 文件职责：验证马斯洛五级紧迫度封顶与三级注意力分档 (UrgencyCalibrator)、施密特触发器
//           跨带上升沿/同档冷却抑制/回差防抖复位 (SchmittUrgencyMonitor)、唤醒屏障拦截
//           (WakeupArbiter) 以及单飞认知邮箱 (CognitiveInbox) 的合并封帧、互斥串行化与
//           租约异常释放自动恢复安全性。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;
using Avls.Kernel.Events.Gatekeeping;
using Avls.Kernel.Events.Routing;
using Avls.Kernel.Events.Spans;

namespace Avls.Kernel.Tests;

/// <summary>
/// 针对紧迫度防通胀校准器（<see cref="UrgencyCalibrator"/>）、施密特紧迫度监测器（<see cref="SchmittUrgencyMonitor"/>）、
/// 唤醒屏障仲裁器（<see cref="WakeupArbiter"/>）与单飞防抖合并认知邮箱（<see cref="CognitiveInbox"/>）的单元测试集。
/// </summary>
public sealed class GatekeepingAndInboxTests
{
    private static readonly DateTimeOffset BaseSimTime =
        new(2026, 11, 30, 23, 0, 0, TimeSpan.FromHours(8));

    /// <summary>
    /// 验证 <see cref="UrgencyCalibrator"/> 的五档马斯洛硬上限封顶（防止娱乐插件虚报高分通胀）、
    /// 命名空间自定义权重系数缩放，以及 <c>&lt;0.30</c>、<c>[0.30, 0.70)</c>、<c>&gt;=0.70</c> 三级注意力分档。
    /// </summary>
    [Fact]
    public void UrgencyCalibrator_ShouldEnforceMaslowTierCapsCustomWeightsAndAttentionBands()
    {
        // 1. 验证五档马斯洛硬上限常量
        Assert.Equal(1.00, UrgencyCalibrator.GetTierCap(UrgencyTier.Critical), precision: 6);
        Assert.Equal(0.95, UrgencyCalibrator.GetTierCap(UrgencyTier.Survival), precision: 6);
        Assert.Equal(0.85, UrgencyCalibrator.GetTierCap(UrgencyTier.Obligation), precision: 6);
        Assert.Equal(0.65, UrgencyCalibrator.GetTierCap(UrgencyTier.Affective), precision: 6);
        Assert.Equal(0.45, UrgencyCalibrator.GetTierCap(UrgencyTier.Leisure), precision: 6);

        // 2. 验证三级注意力分档边界 (<0.30, [0.30, 0.70), >=0.70)
        Assert.Equal(PerceptionAttentionBand.SilentSteadyState, UrgencyCalibrator.ClassifyAttentionBand(0.0));
        Assert.Equal(PerceptionAttentionBand.SilentSteadyState, UrgencyCalibrator.ClassifyAttentionBand(0.299));
        Assert.Equal(PerceptionAttentionBand.AmbientBackground, UrgencyCalibrator.ClassifyAttentionBand(0.30));
        Assert.Equal(PerceptionAttentionBand.AmbientBackground, UrgencyCalibrator.ClassifyAttentionBand(0.699));
        Assert.Equal(PerceptionAttentionBand.FocalSomatic, UrgencyCalibrator.ClassifyAttentionBand(0.70));
        Assert.Equal(PerceptionAttentionBand.FocalSomatic, UrgencyCalibrator.ClassifyAttentionBand(0.95));

        var leisureNs = NamespaceId.CreateForPlugin("short_video");
        var socialNs = NamespaceId.CreateForPlugin("social");
        var healthNs = NamespaceId.CreateForPlugin("health");

        var calibrator = new UrgencyCalibrator(new Dictionary<NamespaceId, double>
        {
            [socialNs] = 0.50
        });

        // 3. 娱乐插件虚报 0.99 紧迫度，必须被 Leisure 上限硬压在 0.45（落入背景注意力区而非焦点体感区）
        var inflatedSample = new PerceptionSample(
            Source: leisureNs,
            MetricKey: "short_video.feed_temptation",
            Tier: UrgencyTier.Leisure,
            RawUrgency: 0.99,
            SomaticCue: "非常想刷一会儿短视频",
            AmbientSummary: "有点无聊想看手机");

        var calibratedLeisure = calibrator.Calibrate(inflatedSample);
        Assert.Equal(0.45, calibratedLeisure.EffectiveUrgency, precision: 6);
        Assert.Equal(PerceptionAttentionBand.AmbientBackground, calibratedLeisure.AttentionBand);

        // 4. 命名空间初始权重 (0.50) 与运行时动态调整权重 (SetNamespaceWeight -> 0.80)
        var chatSample = new PerceptionSample(
            Source: socialNs,
            MetricKey: "social.group_unread",
            Tier: UrgencyTier.Affective,
            RawUrgency: 0.50,
            SomaticCue: "群聊里有人在讨论周末聚餐");

        var weightedInitial = calibrator.Calibrate(chatSample);
        Assert.Equal(0.25, weightedInitial.EffectiveUrgency, precision: 6);
        Assert.Equal(PerceptionAttentionBand.SilentSteadyState, weightedInitial.AttentionBand);

        calibrator.SetNamespaceWeight(socialNs, 0.80);
        var weightedUpdated = calibrator.Calibrate(chatSample);
        Assert.Equal(0.40, weightedUpdated.EffectiveUrgency, precision: 6);
        Assert.Equal(PerceptionAttentionBand.AmbientBackground, weightedUpdated.AttentionBand);

        // 5. 生存刚需高优告警可正常进入 FocalSomatic (>=0.70)，但仍受 0.95 上限保护
        var hungerSample = new PerceptionSample(
            Source: healthNs,
            MetricKey: "health.acute_hunger",
            Tier: UrgencyTier.Survival,
            RawUrgency: 0.98,
            SomaticCue: "胃部阵阵痉挛，急需立刻进食");

        var calibratedSurvival = calibrator.Calibrate(hungerSample);
        Assert.Equal(0.95, calibratedSurvival.EffectiveUrgency, precision: 6);
        Assert.Equal(PerceptionAttentionBand.FocalSomatic, calibratedSurvival.AttentionBand);
    }

    /// <summary>
    /// 验证 <see cref="SchmittUrgencyMonitor"/> 的跨水位带上升沿连续触发（<c>0.65 -&gt; 0.80 -&gt; 0.92</c>）、
    /// 同档位冷却期内静默抑制、模拟时钟推进冷却期满后再次告警，以及 <c>0.05</c> 迟滞回差防震荡复位机制。
    /// </summary>
    [Fact]
    public async Task SchmittUrgencyMonitor_ShouldTriggerOnRisingCrossingsEnforceCooldownAndApplyHysteresis()
    {
        var clock = new ManualSimulationClock(BaseSimTime);
        var calibrator = new UrgencyCalibrator();
        var factBus = new BlindFactEventBus();

        var customBands = new[]
        {
            new UrgencyBandRule("notice", 0.65, 20.0),
            new UrgencyBandRule("urgent", 0.80, 15.0),
            new UrgencyBandRule("critical", 0.92, 10.0)
        };

        var monitor = new SchmittUrgencyMonitor(clock, calibrator, factBus, customBands, 0.05);
        var healthNs = NamespaceId.CreateForPlugin("health");

        var publishedUrgencyEvents = new List<FactEvent>();
        using var sub = factBus.SubscribeTopic(healthNs, KernelTopics.UrgencyCrossed, (evt, _) =>
        {
            publishedUrgencyEvents.Add(evt);
            return ValueTask.CompletedTask;
        });

        PerceptionSample MakeSample(string metric, double raw) => new(
            Source: healthNs,
            MetricKey: metric,
            Tier: UrgencyTier.Survival,
            RawUrgency: raw,
            SomaticCue: $"生理紧迫度达到 {raw:F2}");

        // 1. 跨带上升沿连续触发：0.50 (静默) -> 0.65 (Band 0) -> 0.80 (Band 1) -> 0.92 (Band 2)
        const string hungerMetric = "health.hunger";
        Assert.Equal(-1, monitor.GetActiveBandIndex(hungerMetric));
        Assert.Null(monitor.Evaluate(MakeSample(hungerMetric, 0.50)));
        Assert.Equal(-1, monitor.GetActiveBandIndex(hungerMetric));

        var evtBand0 = monitor.Evaluate(MakeSample(hungerMetric, 0.65));
        Assert.NotNull(evtBand0);
        Assert.Equal(KernelTopics.UrgencyCrossed, evtBand0.Topic);
        Assert.Equal(WakeupLevel.SoftWakeup, evtBand0.WakeupLevel);
        Assert.Equal(0, monitor.GetActiveBandIndex(hungerMetric));

        // 向上跨越更高水位带时无视低档冷却，立即触发
        var evtBand1 = monitor.Evaluate(MakeSample(hungerMetric, 0.80));
        Assert.NotNull(evtBand1);
        Assert.Equal(1, monitor.GetActiveBandIndex(hungerMetric));

        var evtBand2 = monitor.Evaluate(MakeSample(hungerMetric, 0.92));
        Assert.NotNull(evtBand2);
        Assert.Equal(2, monitor.GetActiveBandIndex(hungerMetric));

        // 2. 同档冷却期内静默抑制：仅推进 2 分钟再次上报 0.93，返回 null
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(monitor.Evaluate(MakeSample(hungerMetric, 0.93)));

        // 3. 推进模拟时钟 25 分钟使冷却期满，调用 EvaluateAndPublishAsync 验证重新触发并发布至总线
        clock.Advance(TimeSpan.FromMinutes(25));
        var retriggered = await monitor.EvaluateAndPublishAsync(MakeSample(hungerMetric, 0.92), CancellationToken.None);
        Assert.NotNull(retriggered);
        Assert.Equal(KernelTopics.UrgencyCrossed, retriggered.Topic);
        Assert.Single(publishedUrgencyEvents);

        // 验证手动重置指标状态
        monitor.ResetMetric(hungerMetric);
        Assert.Equal(-1, monitor.GetActiveBandIndex(hungerMetric));

        // 4. 验证 0.05 施密特迟滞回差防震荡（第 0 档阈值 0.65，回差下界为 0.65 - 0.05 = 0.60）
        const string fatigueMetric = "health.fatigue";
        var fatigueCross = monitor.Evaluate(MakeSample(fatigueMetric, 0.66));
        Assert.NotNull(fatigueCross);
        Assert.Equal(0, monitor.GetActiveBandIndex(fatigueMetric));

        // 从 0.66 轻微回落到 0.62（仍在 >= 0.60 死区内）：保持档位 0 不退档，回升至 0.66 也不会重复刷屏告警
        Assert.Null(monitor.Evaluate(MakeSample(fatigueMetric, 0.62)));
        Assert.Equal(0, monitor.GetActiveBandIndex(fatigueMetric));
        Assert.Null(monitor.Evaluate(MakeSample(fatigueMetric, 0.66)));

        // 真正缓解降到 0.59（< 0.60 跌破迟滞下界）：成功退档复位为 -1，此后重回 0.66 将作为新上升沿再次告警
        Assert.Null(monitor.Evaluate(MakeSample(fatigueMetric, 0.59)));
        Assert.Equal(-1, monitor.GetActiveBandIndex(fatigueMetric));

        var fatigueCrossAgain = monitor.Evaluate(MakeSample(fatigueMetric, 0.66));
        Assert.NotNull(fatigueCrossAgain);
        Assert.Equal(0, monitor.GetActiveBandIndex(fatigueMetric));
    }

    /// <summary>
    /// 验证 <see cref="WakeupArbiter"/> 在高屏障睡眠期间（<c>WakeupBarrier = 0.80</c>）将低紧迫度消息（<c>0.45</c>）
    /// 静默拦截至 <c>DeferredNotices</c>，并在随后高优事件越过屏障时冻结进程、由 <see cref="CognitiveInbox"/> 一次性合并封帧排空。
    /// </summary>
    [Fact]
    public async Task WakeupArbiterAndCognitiveInbox_ShouldDeferBelowBarrierAndCoalesceBatchWhenWoken()
    {
        var clock = new ManualSimulationClock(BaseSimTime);
        var factBus = new BlindFactEventBus();
        using var spanManager = new SpanManager(clock, factBus);
        var inbox = new CognitiveInbox(clock, spanManager, factBus, TimeSpan.Zero, TimeSpan.Zero);
        var arbiter = new WakeupArbiter(spanManager, inbox);

        var healthNs = NamespaceId.CreateForPlugin("health");
        var socialNs = NamespaceId.CreateForPlugin("social");

        // 启动夜间深度睡眠（唤醒屏障高达 0.80）
        var sleepSpan = await spanManager.StartSpanAsync(new SpanStartRequest
        {
            Owner = healthNs,
            SpanType = "night_sleep",
            DisplayTitle = "夜间深度睡眠",
            PlannedMinutes = 480.0,
            WakeupBarrier = 0.80
        });

        // 1. 后台静默事件直接忽略
        var tickEvent = new FactEvent(NamespaceId.Kernel, KernelTopics.WorldTick, clock.Now, WakeupLevel.None);
        var ignoredDecision = await arbiter.EvaluateAndRouteAsync(tickEvent, CancellationToken.None);
        Assert.Equal(WakeupRoutingAction.Ignored, ignoredDecision.Action);
        Assert.Equal(0, inbox.DeferredNoticeCount);
        Assert.Equal(0, inbox.PendingWakeupCount);

        // 2. 睡眠期间收到 0.45 普通好友消息与 0.35 推送通知：低于 0.80 屏障，进入 DeferredNotices 且不打断睡眠
        var friendMsg = new FactEvent(
            source: socialNs,
            topic: "social.wechat_chat",
            simTime: clock.Now,
            wakeupLevel: WakeupLevel.SoftWakeup,
            urgency: 0.45,
            isVisibleToAi: true,
            aiSummary: "好友发来一张宵夜照片");

        var promoMsg = new FactEvent(
            source: socialNs,
            topic: "social.app_promo",
            simTime: clock.Now.AddMinutes(5),
            wakeupLevel: WakeupLevel.SoftWakeup,
            urgency: 0.35,
            isVisibleToAi: true,
            aiSummary: "购物平台双十二满减提醒");

        var defer1 = await arbiter.EvaluateAndRouteAsync(friendMsg, CancellationToken.None);
        var defer2 = await arbiter.EvaluateAndRouteAsync(promoMsg, CancellationToken.None);

        Assert.Equal(WakeupRoutingAction.DeferredByBarrier, defer1.Action);
        Assert.Equal(sleepSpan.SpanId, defer1.AffectedSpanId);
        Assert.Equal(WakeupRoutingAction.DeferredByBarrier, defer2.Action);
        Assert.Equal(2, inbox.DeferredNoticeCount);
        Assert.Equal(0, inbox.PendingWakeupCount);
        Assert.Equal(SpanStatus.Active, spanManager.GetActiveSpan()?.Status);

        // 3. 清晨连续到达两条越过 0.80 屏障的高优事件：闹钟响 (0.85) 与暴雨窗户漏水告警 (0.90)
        clock.Advance(TimeSpan.FromHours(7));
        var alarmEvt = new FactEvent(
            source: healthNs,
            topic: "health.morning_alarm",
            simTime: clock.Now,
            wakeupLevel: WakeupLevel.SoftWakeup,
            urgency: 0.85,
            isVisibleToAi: true,
            aiSummary: "床头清晨闹钟响起");

        var rainEvt = new FactEvent(
            source: healthNs,
            topic: "health.window_rain",
            simTime: clock.Now,
            wakeupLevel: WakeupLevel.SoftWakeup,
            urgency: 0.90,
            isVisibleToAi: true,
            aiSummary: "窗外狂风暴雨飘进卧室");

        var wake1 = await arbiter.EvaluateAndRouteAsync(alarmEvt, CancellationToken.None);
        var wake2 = await arbiter.EvaluateAndRouteAsync(rainEvt, CancellationToken.None);

        Assert.Equal(WakeupRoutingAction.EnqueuedSoftWakeup, wake1.Action);
        Assert.Equal(WakeupRoutingAction.EnqueuedSoftWakeup, wake2.Action);
        Assert.Equal(SpanStatus.SuspendedSoft, spanManager.GetActiveSpan()?.Status);
        Assert.Equal(2, inbox.PendingWakeupCount);

        // 4. 获取单飞认知租约：验证合并封帧同时包含 2 条直接唤醒事件与排空的 2 条睡眠积压通知
        await using var lease = await inbox.AcquireNextTurnAsync(CancellationToken.None);
        Assert.True(inbox.IsTurnInFlight);
        Assert.Equal(0, inbox.PendingWakeupCount);
        Assert.Equal(0, inbox.DeferredNoticeCount);

        var batch = lease.Batch;
        Assert.False(batch.ContainsHardPreempt);
        Assert.Equal(0.90, batch.MaxUrgency, precision: 6);
        Assert.Equal(2, batch.TriggerEvents.Count);
        Assert.Equal(alarmEvt.EventId, batch.TriggerEvents[0].EventId);
        Assert.Equal(rainEvt.EventId, batch.TriggerEvents[1].EventId);
        Assert.Equal(2, batch.DrainedDeferredNotices.Count);
        Assert.Equal(friendMsg.EventId, batch.DrainedDeferredNotices[0].OriginalEvent.EventId);
        Assert.Equal(promoMsg.EventId, batch.DrainedDeferredNotices[1].OriginalEvent.EventId);
        Assert.NotNull(batch.ActiveOrSuspendedSpan);
        Assert.Equal(SpanStatus.SuspendedSoft, batch.ActiveOrSuspendedSpan.Status);
    }

    /// <summary>
    /// 验证 <see cref="CognitiveInbox"/> 的单飞互斥锁（第 1 个租约未释放前第 2 次 <c>AcquireNextTurnAsync</c> 严格挂起等待），
    /// 以及当租约因异常直接 <c>DisposeAsync</c> 而未调用 <c>CompleteTurnAsync</c> 时，能够自动恢复挂起进程并安全释放单飞锁。
    /// </summary>
    [Fact]
    public async Task CognitiveInbox_SingleFlightMutexAndFaultyLeaseDispose_ShouldSerializeTurnsAndAutoRecoverSuspendedSpan()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var clock = new ManualSimulationClock(BaseSimTime);
        var factBus = new BlindFactEventBus();
        using var spanManager = new SpanManager(clock, factBus);
        var inbox = new CognitiveInbox(clock, spanManager, factBus, TimeSpan.Zero, TimeSpan.Zero);
        var arbiter = new WakeupArbiter(spanManager, inbox);

        var economyNs = NamespaceId.CreateForPlugin("economy");
        var socialNs = NamespaceId.CreateForPlugin("social");
        var memoryNs = NamespaceId.CreateForPlugin("memory");

        var turnCompletedEvents = new List<FactEvent>();
        using var turnSub = factBus.SubscribeTopic(memoryNs, KernelTopics.TurnCompleted, (evt, _) =>
        {
            turnCompletedEvents.Add(evt);
            return ValueTask.CompletedTask;
        });

        await spanManager.StartSpanAsync(new SpanStartRequest
        {
            Owner = economyNs,
            SpanType = "deep_work",
            DisplayTitle = "撰写季度技术方案",
            PlannedMinutes = 120.0,
            WakeupBarrier = 0.55
        }, cancellationToken: cts.Token);

        // 第 1 条高优事件触发软唤醒并冻结进程为 SuspendedSoft
        var urgentEvt1 = new FactEvent(
            source: socialNs,
            topic: "social.boss_ping",
            simTime: clock.Now,
            wakeupLevel: WakeupLevel.SoftWakeup,
            urgency: 0.82,
            isVisibleToAi: true,
            aiSummary: "技术总监询问方案进度");

        await arbiter.EvaluateAndRouteAsync(urgentEvt1, cts.Token);
        Assert.Equal(SpanStatus.SuspendedSoft, spanManager.GetActiveSpan()?.Status);

        // 获取第 1 轮单飞租约（故意不释放）
        var lease1 = await inbox.AcquireNextTurnAsync(cts.Token);
        Assert.True(inbox.IsTurnInFlight);

        // 在第 1 轮租约持有期间投入第 2 条唤醒事件，并发起第 2 次 AcquireNextTurnAsync
        var urgentEvt2 = new FactEvent(
            source: socialNs,
            topic: "social.client_call",
            simTime: clock.Now.AddMinutes(1),
            wakeupLevel: WakeupLevel.SoftWakeup,
            urgency: 0.88,
            isVisibleToAi: true,
            aiSummary: "客户打来紧急确认电话");

        inbox.EnqueueApprovedWakeup(urgentEvt2, bypassDebounce: true);
        var acquireSecondTurnTask = inbox.AcquireNextTurnAsync(cts.Token);

        // 让出异步调度时间片，验证第 2 次获取严格阻塞在单飞锁门外
        await Task.Delay(40, cts.Token);
        Assert.False(acquireSecondTurnTask.IsCompleted);

        // 模拟第 1 轮 LLM 网络超时崩溃：未调用 CompleteTurnAsync 直接执行 DisposeAsync
        await lease1.DisposeAsync();

        // 验证异常兜底：原挂起进程自动恢复为 Active（绝不永久冻结），且第 2 轮租约立即顺利接棒！
        await using var lease2 = await acquireSecondTurnTask.WaitAsync(cts.Token);

        var recoveredSpan = spanManager.GetActiveSpan();
        Assert.NotNull(recoveredSpan);
        Assert.Equal(SpanStatus.Active, recoveredSpan.Status);
        Assert.Empty(turnCompletedEvents);
        Assert.Single(lease2.Batch.TriggerEvents);
        Assert.Equal(urgentEvt2.EventId, lease2.Batch.TriggerEvents[0].EventId);

        // 在第 2 轮正常完成提交，验证广播 kernel.turn.completed 且单飞锁彻底归还空闲
        var report = new CognitiveTurnReport(
            TurnId: lease2.Batch.BatchId,
            InnerMonologue: "接完客户电话了，继续把技术方案写完。",
            MoodTag: "专注",
            ExecutedActions: ["social__reply_call"],
            TriggerEventIds: [urgentEvt2.EventId]);

        await lease2.CompleteTurnAsync(report, cts.Token);
        Assert.False(inbox.IsTurnInFlight);

        var completedTurnEvt = Assert.Single(turnCompletedEvents);
        var payloadReport = Assert.IsType<CognitiveTurnReport>(
            completedTurnEvt.Payload[CognitiveInbox.TurnReportPayloadKey]);
        Assert.Equal(report.TurnId, payloadReport.TurnId);
        Assert.Equal("专注", payloadReport.MoodTag);
    }
}
