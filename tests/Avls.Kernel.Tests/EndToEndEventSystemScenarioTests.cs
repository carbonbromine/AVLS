// ============================================================================
// 模块分层：测试验收层 - Layer 3 跨插件全链路生活仿真端到端集成测试
// 文件职责：基于 EventKernelSubsystem.CreateDefault 完整验证微内核与模拟业务插件
//           （经济考勤、健康医疗、社交消息、记忆独白沉淀）协同运行的四大核心生活闭环：
//             场景 A：软中断 + 专属请病假优雅早退 + 就医交接（无罚扣按实结算）；
//             场景 B：软中断 + 未请假直接启动就医（同槽互斥自动顶替防卡死 + 早退扣奖）；
//             场景 C：上班途中回复高优微信（回合末自动无缝恢复上班 + 广播回合回执沉淀记忆）；
//             场景 D：急性昏迷硬抢占（内核先行强断上班被动结算 + 旁路防抖立即唤醒认知）。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Events;
using Avls.Kernel.Events.Contracts;
using Avls.Kernel.Events.Gatekeeping;

namespace Avls.Kernel.Tests;

/// <summary>
/// 针对事件微内核门面（<see cref="EventKernelSubsystem"/>）与多领域模拟业务插件联动的端到端生活闭环仿真测试集。
/// </summary>
public sealed class EndToEndEventSystemScenarioTests
{
    private static readonly DateTimeOffset MorningWorkAnchor =
        new(2026, 11, 30, 9, 0, 0, TimeSpan.FromHours(8));

    /// <summary>
    /// 闭环场景 A（软中断 + 插件专属请病假工具 + 去医院交接）：
    /// 上班推进至第 95 分钟时健康插件抛出高烧 39.2°C（<c>SoftWakeup, 0.86</c>）自动冻结上班进程并唤醒认知；
    /// 模拟 LLM 先调用经济插件请病假工具（<c>TerminateGracefullyAsync("sick_leave")</c>）按 95 分钟无罚扣结算薪资，
    /// 再启动医院就诊进程并验证新进程正常接管推进。
    /// </summary>
    [Fact]
    public async Task ScenarioA_SoftInterruptWithSickLeaveToolAndHospitalHandover_ShouldSettleWithoutPenalty()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var clock = new ManualSimulationClock(MorningWorkAnchor);
        using var kernel = EventKernelSubsystem.CreateDefault(clock, EventKernelOptions.DeterministicTest);

        var economy = new SimulatedEconomyPlugin(kernel);
        var health = new SimulatedHealthPlugin(kernel);
        var memory = new SimulatedMemoryPlugin(kernel);

        // 1. 早上 09:00 开启 240 分钟上班持续进程，推进世界时钟至第 95 分钟
        var workSpan = await economy.StartOfficeWorkAsync(plannedMinutes: 240.0, cts.Token);
        await kernel.WorldTicker.TickWorldAsync(95.0, cts.Token);

        var activeAt95 = kernel.Spans.GetActiveSpan();
        Assert.NotNull(activeAt95);
        Assert.Equal(SpanStatus.Active, activeAt95.Status);
        Assert.Equal(95.0, activeAt95.ElapsedMinutes, precision: 6);

        // 2. 健康插件发布突发高烧 39.2°C (SoftWakeup, Urgency=0.86 >= WakeupBarrier 0.60)
        var feverEvt = await health.PublishHighFeverAsync(cts.Token);

        // 验证内核自动将上班进程置为 SuspendedSoft 冻结态并推入认知邮箱
        var frozenWork = kernel.Spans.GetActiveSpan();
        Assert.NotNull(frozenWork);
        Assert.Equal(SpanStatus.SuspendedSoft, frozenWork.Status);
        Assert.Equal(95.0, frozenWork.ElapsedMinutes, precision: 6);

        // 3. 单飞认知回合唤醒：LLM 先调经济插件专属请病假工具，再调健康插件去医院就诊工具
        await using (var lease = await kernel.Inbox.AcquireNextTurnAsync(cts.Token))
        {
            Assert.NotNull(lease.Batch.ActiveOrSuspendedSpan);
            Assert.Equal(workSpan.SpanId, lease.Batch.ActiveOrSuspendedSpan.SpanId);
            Assert.Equal(SpanStatus.SuspendedSoft, lease.Batch.ActiveOrSuspendedSpan.Status);
            Assert.Contains(lease.Batch.TriggerEvents, e => e.EventId == feverEvt.EventId);

            await economy.ExecuteSickLeaveToolAsync(workSpan.SpanId, "高烧 39.2°C 头晕发冷，向主管请病假去医院", cts.Token);
            await health.StartHospitalClinicSpanAsync(plannedMinutes: 120.0, cts.Token);

            await lease.CompleteTurnAsync(new CognitiveTurnReport(
                TurnId: lease.Batch.BatchId,
                InnerMonologue: "烧到 39.2 度实在撑不住了，已经跟主管请好病假，赶紧打车去医院发热门诊。",
                MoodTag: "虚弱但庆幸及时处理",
                ExecutedActions: ["economy__apply_sick_leave", "health__visit_hospital"],
                TriggerEventIds: [feverEvt.EventId]), cts.Token);
        }

        // 4. 验证经济结算：PluginGraceful + "sick_leave" 按 95 分钟实发 95.0 元，200 元全勤奖分文未扣！
        var settlement = Assert.Single(economy.Settlements);
        Assert.Equal(InterruptMode.PluginGraceful, settlement.Mode);
        Assert.Equal("sick_leave", settlement.ExitTag);
        Assert.Equal(95.0, settlement.SettledMinutes, precision: 6);
        Assert.Equal(95.0m, economy.WalletBalance);
        Assert.Equal(200.0m, economy.AttendanceBonusPool);

        // 5. 验证新就医进程已无缝激活且可继续随世界时钟推进
        var hospitalSpan = kernel.Spans.GetActiveSpan();
        Assert.NotNull(hospitalSpan);
        Assert.Equal("hospital_clinic", hospitalSpan.SpanType);
        Assert.Equal(SpanStatus.Active, hospitalSpan.Status);

        await kernel.WorldTicker.TickWorldAsync(30.0, cts.Token);
        Assert.Equal(30.0, kernel.Spans.GetActiveSpan()?.ElapsedMinutes ?? 0.0, precision: 6);
        Assert.Single(memory.RecordedReports);
        Assert.Empty(kernel.GetRecordedFaults());
    }

    /// <summary>
    /// 闭环场景 B（软中断 + LLM 未请假直接启动就医 -&gt; 互斥自动顶替防卡死）：
    /// 高烧软唤醒冻结上班进程后，模拟 LLM 未调用请病假工具而直接启动同互斥组的医院就诊进程；
    /// 验证内核自动向旧上班进程派发 <see cref="InterruptMode.MutexSuperseded"/>（按早退扣考勤奖安全结算），
    /// 就医新进程正常激活且系统绝不发生互斥冲突死锁。
    /// </summary>
    [Fact]
    public async Task ScenarioB_SoftInterruptDirectlyStartingHospitalWithoutLeave_ShouldAutoSupersedeMutexSafely()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var clock = new ManualSimulationClock(MorningWorkAnchor);
        using var kernel = EventKernelSubsystem.CreateDefault(clock, EventKernelOptions.DeterministicTest);

        var economy = new SimulatedEconomyPlugin(kernel);
        var health = new SimulatedHealthPlugin(kernel);

        await economy.StartOfficeWorkAsync(plannedMinutes: 240.0, cts.Token);
        await kernel.WorldTicker.TickWorldAsync(95.0, cts.Token);

        var feverEvt = await health.PublishHighFeverAsync(cts.Token);
        Assert.Equal(SpanStatus.SuspendedSoft, kernel.Spans.GetActiveSpan()?.Status);

        // LLM 漏调请假工具，直接启动主互斥槽上的医院就诊进程
        await using (var lease = await kernel.Inbox.AcquireNextTurnAsync(cts.Token))
        {
            await health.StartHospitalClinicSpanAsync(plannedMinutes: 120.0, cts.Token);

            await lease.CompleteTurnAsync(new CognitiveTurnReport(
                TurnId: lease.Batch.BatchId,
                InnerMonologue: "烧得迷迷糊糊忘了打请假报告，直接冲去医院挂号了。",
                MoodTag: "慌乱焦急",
                ExecutedActions: ["health__visit_hospital"],
                TriggerEventIds: [feverEvt.EventId]), cts.Token);
        }

        // 验证旧上班进程收到 MutexSuperseded：结算 95 元基础工时，但因未请假早退扣除全部 200 元考勤奖
        var settlement = Assert.Single(economy.Settlements);
        Assert.Equal(InterruptMode.MutexSuperseded, settlement.Mode);
        Assert.Equal("health.hospital_clinic", settlement.SupersededBy);
        Assert.Equal(95.0, settlement.SettledMinutes, precision: 6);
        Assert.Equal(95.0m, economy.WalletBalance);
        Assert.Equal(0.0m, economy.AttendanceBonusPool);

        // 验证新就医进程正常在轨运行
        var currentSpan = kernel.Spans.GetActiveSpan();
        Assert.NotNull(currentSpan);
        Assert.Equal("hospital_clinic", currentSpan.SpanType);
        Assert.Equal(SpanStatus.Active, currentSpan.Status);
        Assert.Empty(kernel.GetRecordedFaults());
    }

    /// <summary>
    /// 闭环场景 C（上班途中收到高优微信 -&gt; 仅调瞬时回复 -&gt; <c>CompleteTurnAsync</c> 自动无缝恢复上班）：
    /// 验证低优通知被屏障暂存、高优微信触发软挂起后，LLM 仅做瞬时回复而不中断原进程时，
    /// <c>CompleteTurnAsync</c> 自动将上班进程恢复为 <see cref="SpanStatus.Active"/> 继续跑满全程，
    /// 同时广播 <see cref="KernelTopics.TurnCompleted"/> 供记忆插件沉淀内心独白。
    /// </summary>
    [Fact]
    public async Task ScenarioC_UrgentWeChatInstantReply_ShouldAutoResumeWorkAndBroadcastTurnCompletedToMemory()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var clock = new ManualSimulationClock(MorningWorkAnchor);
        using var kernel = EventKernelSubsystem.CreateDefault(clock, EventKernelOptions.DeterministicTest);

        var economy = new SimulatedEconomyPlugin(kernel);
        var memory = new SimulatedMemoryPlugin(kernel);
        var socialNs = NamespaceId.CreateForPlugin("social");

        await economy.StartOfficeWorkAsync(plannedMinutes: 240.0, cts.Token);
        await kernel.WorldTicker.TickWorldAsync(60.0, cts.Token);

        // 1. 先到达一条低紧迫度外卖红包推送 (0.35 < 0.60)：被上班屏障静默挡入待阅队列
        var lowPriorityAd = new FactEvent(
            source: socialNs,
            topic: "social.coupon_push",
            simTime: clock.Now,
            wakeupLevel: WakeupLevel.SoftWakeup,
            urgency: 0.35,
            isVisibleToAi: true,
            aiSummary: "午餐外卖满 30 减 8 优惠券到账");
        await kernel.FactBus.PublishAsync(lowPriorityAd, cts.Token);

        Assert.Equal(SpanStatus.Active, kernel.Spans.GetActiveSpan()?.Status);
        Assert.Equal(1, kernel.Inbox.DeferredNoticeCount);

        // 2. 继续上班 35 分钟至第 95 分钟，收到房东紧急微信 (0.78 >= 0.60) 触发软唤醒挂起上班
        await kernel.WorldTicker.TickWorldAsync(35.0, cts.Token);
        var urgentWeChat = new FactEvent(
            source: socialNs,
            topic: "social.wechat_urgent",
            simTime: clock.Now,
            wakeupLevel: WakeupLevel.SoftWakeup,
            urgency: 0.78,
            isVisibleToAi: true,
            aiSummary: "房东发来紧急微信：物业今天核对水表读数，请尽快回复确认");
        await kernel.FactBus.PublishAsync(urgentWeChat, cts.Token);

        Assert.Equal(SpanStatus.SuspendedSoft, kernel.Spans.GetActiveSpan()?.Status);

        // 3. LLM 仅执行瞬时微信回复（不调中断也不调恢复），直接完成回合
        await using (var lease = await kernel.Inbox.AcquireNextTurnAsync(cts.Token))
        {
            Assert.Single(lease.Batch.TriggerEvents);
            Assert.Single(lease.Batch.DrainedDeferredNotices);

            // 模拟瞬时回复微信事件（内部广播，不改变主互斥槽持续进程）
            await kernel.FactBus.PublishAsync(new FactEvent(
                source: socialNs,
                topic: "social.wechat_sent",
                simTime: clock.Now,
                wakeupLevel: WakeupLevel.None,
                isVisibleToAi: true,
                aiSummary: "已向房东回复上月拍照的水表读数"), cts.Token);

            await lease.CompleteTurnAsync(new CognitiveTurnReport(
                TurnId: lease.Batch.BatchId,
                InnerMonologue: "顺手把水表读数发给房东了，手头的需求文档还得继续抓紧写完。",
                MoodTag: "从容",
                ExecutedActions: ["social__send_wechat_message"],
                TriggerEventIds: [urgentWeChat.EventId]), cts.Token);
        }

        // 4. 验证 CompleteTurnAsync 已自动将上班进程无缝恢复为 Active，且记忆插件成功沉淀独白
        var resumedWork = kernel.Spans.GetActiveSpan();
        Assert.NotNull(resumedWork);
        Assert.Equal(SpanStatus.Active, resumedWork.Status);
        Assert.Equal(95.0, resumedWork.ElapsedMinutes, precision: 6);

        var savedMemory = Assert.Single(memory.RecordedReports);
        Assert.Contains("水表读数", savedMemory.InnerMonologue);
        Assert.Equal("从容", savedMemory.MoodTag);

        // 5. 继续推进剩余 145 分钟（95 + 145 = 240），验证圆满完成上班并获得全额薪资与全勤奖
        await kernel.WorldTicker.TickWorldAsync(145.0, cts.Token);

        Assert.Null(kernel.Spans.GetActiveSpan());
        var finalSettlement = Assert.Single(economy.Settlements);
        Assert.Null(finalSettlement.Mode); // 自然完成无中断模式
        Assert.Equal(240.0, finalSettlement.SettledMinutes, precision: 6);
        Assert.Equal(440.0m, economy.WalletBalance); // 240 工时费 + 200 全勤奖到账
        Assert.Empty(kernel.GetRecordedFaults());
    }

    /// <summary>
    /// 闭环场景 D（急性昏迷 <see cref="WakeupLevel.HardPreempt"/> 硬抢占）：
    /// 验证即使配置了较长防抖窗口且上班进程唤醒屏障极高，突发昏迷事件仍由内核在唤醒前先行强制切断上班进程
    /// （完成 <see cref="InterruptMode.HardPreempt"/> 被动结算），随后旁路防抖延迟立即唤醒认知面对既成事实。
    /// </summary>
    [Fact]
    public async Task ScenarioD_AcuteComaHardPreempt_ShouldForceInterruptWorkBeforeBypassingDebounceToWakeCognition()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var clock = new ManualSimulationClock(MorningWorkAnchor);

        // 特意启用 20 秒长防抖窗口，检验 HardPreempt 旁路防抖立即封帧的硬实时特性（若未旁路将触发 3s 超时失败）
        using var kernel = EventKernelSubsystem.CreateDefault(clock, EventKernelOptions.WithDebounce(TimeSpan.FromSeconds(20)));

        var economy = new SimulatedEconomyPlugin(kernel);
        var health = new SimulatedHealthPlugin(kernel);
        var memory = new SimulatedMemoryPlugin(kernel);

        await economy.StartOfficeWorkAsync(plannedMinutes: 240.0, cts.Token, wakeupBarrier: 0.95);
        await kernel.WorldTicker.TickWorldAsync(110.0, cts.Token);

        // 1. 突发急性休克昏迷 (HardPreempt, Urgency=1.0)
        var comaEvt = await health.PublishAcuteComaHardPreemptAsync(cts.Token);

        // 2. 在认知引擎 AcquireNextTurnAsync 之前，内核已先行强制切断上班进程并同步完成经济被动结算！
        Assert.Null(kernel.Spans.GetActiveSpan());
        var emergencySettlement = Assert.Single(economy.Settlements);
        Assert.Equal(InterruptMode.HardPreempt, emergencySettlement.Mode);
        Assert.Equal(110.0, emergencySettlement.SettledMinutes, precision: 6);
        Assert.Equal(110.0m, economy.WalletBalance);
        Assert.Equal(200.0m, economy.AttendanceBonusPool); // 不可抗力突发疾病免扣恶意早退全勤奖

        // 3. 旁路 20 秒防抖窗口，零等待立即获得唤醒批次，面对“上班已被迫中断”的既成事实
        await using (var lease = await kernel.Inbox.AcquireNextTurnAsync(cts.Token).WaitAsync(cts.Token))
        {
            Assert.True(lease.Batch.ContainsHardPreempt);
            Assert.Null(lease.Batch.ActiveOrSuspendedSpan);
            Assert.Single(lease.Batch.TriggerEvents);
            Assert.Equal(comaEvt.EventId, lease.Batch.TriggerEvents[0].EventId);

            await health.StartHospitalClinicSpanAsync(plannedMinutes: 180.0, cts.Token);

            await lease.CompleteTurnAsync(new CognitiveTurnReport(
                TurnId: lease.Batch.BatchId,
                InnerMonologue: "醒来发现已经在救护车送医流程中，工作被迫中断了，先安心接受急诊观察。",
                MoodTag: "惊魂未定",
                ExecutedActions: ["health__emergency_observation"],
                TriggerEventIds: [comaEvt.EventId]), cts.Token);
        }

        Assert.Equal("hospital_clinic", kernel.Spans.GetActiveSpan()?.SpanType);
        Assert.Single(memory.RecordedReports);
        Assert.Empty(kernel.GetRecordedFaults());
    }

    /// <summary>
    /// 模拟经济与职场考勤插件：监听微内核 <c>kernel.span.*</c> 事件执行差异化薪资与考勤奖惩结算。
    /// </summary>
    private sealed class SimulatedEconomyPlugin
    {
        public static readonly NamespaceId Namespace = NamespaceId.CreateForPlugin("economy");

        private readonly EventKernelSubsystem _kernel;

        public SimulatedEconomyPlugin(EventKernelSubsystem kernel)
        {
            _kernel = kernel;
            _kernel.FactBus.SubscribeTopic(Namespace, "kernel.span.*", OnSpanLifecycleEventAsync);
        }

        public decimal WalletBalance { get; private set; }

        public decimal AttendanceBonusPool { get; private set; } = 200.0m;

        public List<WorkSettlementRecord> Settlements { get; } = [];

        public Task<SpanSnapshot> StartOfficeWorkAsync(
            double plannedMinutes,
            CancellationToken ct,
            double wakeupBarrier = 0.60)
        {
            return _kernel.Spans.StartSpanAsync(new SpanStartRequest
            {
                Owner = Namespace,
                SpanType = "office_work",
                DisplayTitle = "在科技公司工位写代码上班",
                PlannedMinutes = plannedMinutes,
                WakeupBarrier = wakeupBarrier,
                MutexGroup = SpanDefaults.PrimaryMutexGroup,
                SemanticTags = ["work", "indoor"]
            }, cancellationToken: ct);
        }

        public Task<SpanSnapshot?> ExecuteSickLeaveToolAsync(string spanId, string reason, CancellationToken ct)
        {
            return _kernel.Spans.TerminateGracefullyAsync(
                callerNamespace: Namespace,
                spanId: spanId,
                exitTag: "sick_leave",
                reason: reason,
                cancellationToken: ct);
        }

        private ValueTask OnSpanLifecycleEventAsync(FactEvent evt, CancellationToken ct)
        {
            if (evt.Topic is not (KernelTopics.SpanCompleted or KernelTopics.SpanInterrupted))
            {
                return ValueTask.CompletedTask;
            }

            if (!evt.Payload.TryGetValue(SpanDefaults.LifecycleDetailPayloadKey, out var raw)
                || raw is not SpanLifecycleEventData detail
                || detail.Span.Owner != Namespace
                || detail.Span.SpanType != "office_work")
            {
                return ValueTask.CompletedTask;
            }

            var earnedBase = (decimal)Math.Round(detail.Span.ElapsedMinutes, 2);

            if (evt.Topic == KernelTopics.SpanCompleted)
            {
                WalletBalance += earnedBase + AttendanceBonusPool;
                Settlements.Add(new WorkSettlementRecord(detail.Span.ElapsedMinutes, null, string.Empty, null));
                return ValueTask.CompletedTask;
            }

            switch (detail.InterruptMode)
            {
                case InterruptMode.PluginGraceful when detail.ExitTag == "sick_leave":
                    // 合规病假早退：按实际已出勤分钟结算工时薪资，保留全勤奖池不予扣罚
                    WalletBalance += earnedBase;
                    break;

                case InterruptMode.HardPreempt:
                    // 突发昏迷等物理不可抗力：按实际分钟结算，免除恶意早退罚金
                    WalletBalance += earnedBase;
                    break;

                default:
                    // 未请假直接顶替离岗 (MutexSuperseded) 或强退 (LlmAbrupt)：扣除全部考勤全勤奖
                    WalletBalance += earnedBase;
                    AttendanceBonusPool = 0.0m;
                    break;
            }

            Settlements.Add(new WorkSettlementRecord(
                detail.Span.ElapsedMinutes,
                detail.InterruptMode,
                detail.ExitTag,
                detail.SupersededBy));

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// 记录单次上班持续进程完结或中途中断时的业务结算凭据。
    /// </summary>
    private sealed record WorkSettlementRecord(
        double SettledMinutes,
        InterruptMode? Mode,
        string ExitTag,
        string? SupersededBy);

    /// <summary>
    /// 模拟生理健康与急诊医疗插件：负责发布高烧软唤醒、急性昏迷硬抢占及开启就医持续进程。
    /// </summary>
    private sealed class SimulatedHealthPlugin(EventKernelSubsystem kernel)
    {
        public static readonly NamespaceId Namespace = NamespaceId.CreateForPlugin("health");

        public async Task<FactEvent> PublishHighFeverAsync(CancellationToken ct)
        {
            var evt = new FactEvent(
                source: Namespace,
                topic: "health.high_fever",
                simTime: kernel.Clock.Now,
                wakeupLevel: WakeupLevel.SoftWakeup,
                urgency: 0.86,
                isVisibleToAi: true,
                aiSummary: "突发高烧 39.2°C，浑身发冷且太阳穴剧烈跳痛",
                payload: new Dictionary<string, object?> { ["body_temp_c"] = 39.2 },
                semanticTags: ["illness", "fever"]);

            await kernel.FactBus.PublishAsync(evt, ct);
            return evt;
        }

        public async Task<FactEvent> PublishAcuteComaHardPreemptAsync(CancellationToken ct)
        {
            var evt = new FactEvent(
                source: Namespace,
                topic: "health.acute_syncope",
                simTime: kernel.Clock.Now,
                wakeupLevel: WakeupLevel.HardPreempt,
                urgency: 1.0,
                isVisibleToAi: true,
                aiSummary: "眼前一黑突发急性休克昏迷倒在工位旁",
                semanticTags: ["medical_emergency", "syncope"]);

            await kernel.FactBus.PublishAsync(evt, ct);
            return evt;
        }

        public Task<SpanSnapshot> StartHospitalClinicSpanAsync(double plannedMinutes, CancellationToken ct)
        {
            return kernel.Spans.StartSpanAsync(new SpanStartRequest
            {
                Owner = Namespace,
                SpanType = "hospital_clinic",
                DisplayTitle = "在医院门诊接受检查与输液治疗",
                PlannedMinutes = plannedMinutes,
                WakeupBarrier = 0.75,
                MutexGroup = SpanDefaults.PrimaryMutexGroup,
                SemanticTags = ["medical", "treatment"]
            }, cancellationToken: ct);
        }
    }

    /// <summary>
    /// 模拟叙事记忆插件：订阅 <see cref="KernelTopics.TurnCompleted"/> 无感收集 AI 每轮内心独白与动作历史。
    /// </summary>
    private sealed class SimulatedMemoryPlugin
    {
        public static readonly NamespaceId Namespace = NamespaceId.CreateForPlugin("memory");

        public SimulatedMemoryPlugin(EventKernelSubsystem kernel)
        {
            kernel.FactBus.SubscribeTopic(Namespace, KernelTopics.TurnCompleted, (evt, _) =>
            {
                if (evt.Payload.TryGetValue(CognitiveInbox.TurnReportPayloadKey, out var raw)
                    && raw is CognitiveTurnReport report)
                {
                    RecordedReports.Add(report);
                }

                return ValueTask.CompletedTask;
            });
        }

        public List<CognitiveTurnReport> RecordedReports { get; } = [];
    }
}
