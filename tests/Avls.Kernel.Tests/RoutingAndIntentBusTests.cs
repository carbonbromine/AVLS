// ============================================================================
// 模块分层：测试验收层 - Layer 2 盲盒事件路由与两阶段匿名意图总线单元测试
// 文件职责：验证主题模式匹配器 (TopicMatcher) 边界校验、盲盒事实事件总线 (BlindFactEventBus)
//           的主题/标签双重命中自动去重、幂等退订与单插件异常沙箱隔离，以及两阶段意图总线
//           (TwoPhaseIntentBus) 的免检直通、确定性排序、一票否决零脏写与有序提交广播。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;
using Avls.Kernel.Events.Routing;

namespace Avls.Kernel.Tests;

/// <summary>
/// 针对路由模式匹配器（<see cref="TopicMatcher"/>）、盲盒事实事件总线（<see cref="BlindFactEventBus"/>）
/// 与两阶段匿名意图校验总线（<see cref="TwoPhaseIntentBus"/>）的确定性单元测试集。
/// </summary>
public sealed class RoutingAndIntentBusTests
{
    private static readonly DateTimeOffset BaseSimTime =
        new(2026, 11, 30, 9, 0, 0, TimeSpan.FromHours(8));

    /// <summary>
    /// 验证 <see cref="TopicMatcher"/> 的精确匹配、带层级点号边界的前缀通配（<c>"kernel.span.*"</c>）
    /// 以及全局通配（<c>"*"</c>）规则，确保绝不误匹配父级根词或同前缀异名主题。
    /// </summary>
    [Fact]
    public void TopicMatcher_ExactPrefixAndGlobalWildcard_ShouldMatchAccurately()
    {
        TopicMatcher.ValidatePattern("*");
        TopicMatcher.ValidatePattern("kernel.span.*");
        TopicMatcher.ValidatePattern("economy.salary_paid");

        // 1. 精确层级匹配
        Assert.True(TopicMatcher.IsMatch("economy.salary_paid", "economy.salary_paid"));
        Assert.False(TopicMatcher.IsMatch("economy.salary_paid", "economy.bonus_paid"));
        Assert.False(TopicMatcher.IsMatch("economy.salary_paid", "Economy.salary_paid"));

        // 2. 前缀通配 "kernel.span.*"：必须严格对齐点号边界，拒绝 "kernel.span" 与 "kernel.spanner.x"
        Assert.True(TopicMatcher.IsMatch("kernel.span.*", "kernel.span.started"));
        Assert.True(TopicMatcher.IsMatch("kernel.span.*", "kernel.span.pulse"));
        Assert.True(TopicMatcher.IsMatch("kernel.span.*", "kernel.span.detail.extra"));
        Assert.False(TopicMatcher.IsMatch("kernel.span.*", "kernel.span"));
        Assert.False(TopicMatcher.IsMatch("kernel.span.*", "kernel.spanner.x"));
        Assert.False(TopicMatcher.IsMatch("kernel.span.*", "economy.span.started"));

        // 3. 全局通配 "*"：匹配任意非空白主题
        Assert.True(TopicMatcher.IsMatch("*", "kernel.world.tick"));
        Assert.True(TopicMatcher.IsMatch("*", "health.acute_fever"));
        Assert.False(TopicMatcher.IsMatch("*", ""));
        Assert.False(TopicMatcher.IsMatch("*", "   "));
    }

    /// <summary>
    /// 验证 <see cref="TopicMatcher.ValidatePattern"/> 对空串、中间通配或粘连星号等非法模式抛出 <see cref="ArgumentException"/>。
    /// </summary>
    /// <param name="invalidPattern">待校验的非法主题匹配模式样本。</param>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a.*.b")]
    [InlineData("health*")]
    [InlineData("*.health")]
    [InlineData("single_segment")]
    [InlineData(".leading.dot")]
    [InlineData("trailing.dot.")]
    [InlineData("double..dot")]
    public void TopicMatcher_InvalidPatterns_ShouldThrowArgumentException(string invalidPattern)
    {
        Assert.Throws<ArgumentException>(() => TopicMatcher.ValidatePattern(invalidPattern));
    }

    /// <summary>
    /// 验证 <see cref="BlindFactEventBus"/> 支持主题订阅与语义标签订阅，当同一 <c>(Namespace, Handler)</c>
    /// 同时命中主题与标签时自动去重仅执行 1 次，且 <see cref="IDisposable"/> 退订句柄完全幂等。
    /// </summary>
    [Fact]
    public async Task BlindFactEventBus_TopicAndTagDeduplicationAndIdempotentUnsubscribe_ShouldDeliverCleanly()
    {
        var bus = new BlindFactEventBus();
        var socialNs = NamespaceId.CreateForPlugin("social");
        var memoryNs = NamespaceId.CreateForPlugin("memory");
        var healthNs = NamespaceId.CreateForPlugin("health");

        var memoryHitCount = 0;
        var healthHitCount = 0;

        Func<FactEvent, CancellationToken, ValueTask> sharedMemoryHandler = (_, _) =>
        {
            memoryHitCount++;
            return ValueTask.CompletedTask;
        };

        // memory 插件使用同一委托同时订阅 "social.*" 主题与 "late_night" 标签
        var topicSub = bus.SubscribeTopic(memoryNs, "social.*", sharedMemoryHandler);
        var tagSub = bus.SubscribeTag(memoryNs, "late_night", sharedMemoryHandler);

        // health 插件仅通过抽象语义标签零耦合监听熬夜屏幕行为
        using var healthTagSub = bus.SubscribeTag(healthNs, "late_night", (_, _) =>
        {
            healthHitCount++;
            return ValueTask.CompletedTask;
        });

        var feedEvent = new FactEvent(
            source: socialNs,
            topic: "social.midnight_feed",
            simTime: BaseSimTime,
            wakeupLevel: WakeupLevel.None,
            semanticTags: ["late_night", "screen_time"]);

        await bus.PublishAsync(feedEvent);

        // 双重命中去重：sharedMemoryHandler 严格仅执行 1 次
        Assert.Equal(1, memoryHitCount);
        Assert.Equal(1, healthHitCount);
        Assert.Equal(1L, bus.PublishedCount);
        Assert.Equal(0L, bus.IsolatedFaultCount);

        // 幂等退订验证：重复调用 Dispose 不抛异常且不产生副作用
        topicSub.Dispose();
        topicSub.Dispose();

        // 退订主题后，标签订阅仍在生效，再次发布仍命中 1 次
        await bus.PublishAsync(feedEvent);
        Assert.Equal(2, memoryHitCount);
        Assert.Equal(2, healthHitCount);

        // 再幂等退订标签订阅后，memory 插件不再收到后续事件
        tagSub.Dispose();
        tagSub.Dispose();

        await bus.PublishAsync(feedEvent);
        Assert.Equal(2, memoryHitCount);
        Assert.Equal(3, healthHitCount);
        Assert.Equal(3L, bus.PublishedCount);
    }

    /// <summary>
    /// 验证单个订阅插件回调抛出未捕获异常时被故障沙箱严格隔离：准确记录 <see cref="SubscriberFaultRecord"/>
    /// 与 <c>IsolatedFaultCount == 1</c>，且丝毫不影响其他正常订阅插件与下游唤醒回调（<c>wakeupSink</c>）。
    /// </summary>
    [Fact]
    public async Task BlindFactEventBus_WhenSingleSubscriberThrows_ShouldIsolateFaultAndStillNotifyOthersAndWakeupSink()
    {
        var recordedFaults = new List<SubscriberFaultRecord>();
        var wokenEvents = new List<FactEvent>();

        var bus = new BlindFactEventBus(faultObserver: record => recordedFaults.Add(record));
        bus.SetWakeupSink((evt, _) =>
        {
            wokenEvents.Add(evt);
            return Task.CompletedTask;
        });

        var healthNs = NamespaceId.CreateForPlugin("health");
        var economyNs = NamespaceId.CreateForPlugin("economy");
        var buggyNs = NamespaceId.CreateForPlugin("buggy_mod");
        var memoryNs = NamespaceId.CreateForPlugin("memory");

        var executionOrder = new List<string>();

        using var subBefore = bus.SubscribeTopic(economyNs, "*", (_, _) =>
        {
            executionOrder.Add("economy");
            return ValueTask.CompletedTask;
        });

        using var subFaulty = bus.SubscribeTopic(buggyNs, "health.*", (_, _) =>
            throw new InvalidOperationException("模拟第三方插件内部状态损坏异常"));

        using var subAfter = bus.SubscribeTopic(memoryNs, "health.acute_fever", (_, _) =>
        {
            executionOrder.Add("memory");
            return ValueTask.CompletedTask;
        });

        var feverEvent = new FactEvent(
            source: healthNs,
            topic: "health.acute_fever",
            simTime: BaseSimTime,
            wakeupLevel: WakeupLevel.SoftWakeup,
            urgency: 0.86,
            isVisibleToAi: true,
            aiSummary: "突发高烧 39.2 度");

        await bus.PublishAsync(feverEvent);

        // 验证故障计数与诊断记录
        Assert.Equal(1L, bus.IsolatedFaultCount);
        var fault = Assert.Single(recordedFaults);
        Assert.Equal(buggyNs, fault.SubscriberNamespace);
        Assert.Equal(feverEvent.EventId, fault.Event.EventId);
        var capturedEx = Assert.IsType<InvalidOperationException>(fault.Exception);
        Assert.Contains("第三方插件", capturedEx.Message);

        // 验证前后正常订阅者与下游唤醒回调全部按序正常执行
        Assert.Equal(["economy", "memory"], executionOrder);
        var woken = Assert.Single(wokenEvents);
        Assert.Equal(feverEvent.EventId, woken.EventId);

        // 验证 WakeupLevel.None 的内部事件不会触发 wakeupSink
        var silentEvent = new FactEvent(
            source: healthNs,
            topic: "health.silent_metabolism",
            simTime: BaseSimTime,
            wakeupLevel: WakeupLevel.None);

        await bus.PublishAsync(silentEvent);
        Assert.Single(wokenEvents);
    }

    /// <summary>
    /// 验证 <see cref="TwoPhaseIntentBus"/> 在无任何匹配拦截器挂载时按免检直通放行
    /// （<c>IsApproved == true &amp;&amp; IsUnmanagedPassThrough == true</c>），且不产生多余的提交广播。
    /// </summary>
    [Fact]
    public async Task TwoPhaseIntentBus_WhenNoInterceptorMatches_ShouldPassThroughUnmanaged()
    {
        var clock = new ManualSimulationClock(BaseSimTime);
        var factBus = new BlindFactEventBus();
        using var intentBus = new TwoPhaseIntentBus(clock, factBus);

        var committedEvents = new List<FactEvent>();
        using var sub = factBus.SubscribeTopic(
            NamespaceId.CreateForPlugin("memory"),
            KernelTopics.IntentCommitted,
            (evt, _) =>
            {
                committedEvents.Add(evt);
                return ValueTask.CompletedTask;
            });

        Assert.Equal(0, intentBus.InterceptorCount);

        var travelNs = NamespaceId.CreateForPlugin("travel");
        var proposal = new IntentProposal(
            source: travelNs,
            intentTopic: "resource.money.spend",
            simTime: clock.Now,
            parameters: new Dictionary<string, object?> { ["amount"] = 180.0m, ["item"] = "城际高铁票" });

        var outcome = await intentBus.ProposeIntentAsync(proposal);

        Assert.Equal(proposal.ProposalId, outcome.ProposalId);
        Assert.True(outcome.IsApproved);
        Assert.True(outcome.IsUnmanagedPassThrough);
        Assert.Empty(outcome.Vetoes);
        Assert.Empty(outcome.Receipts);
        Assert.Empty(committedEvents);
    }

    /// <summary>
    /// 验证多拦截器严格按 <see cref="IIntentInterceptor.Order"/> 升序执行阶段一投票：
    /// 当第二个拦截器（<c>goals</c>，<c>Order=20</c>）投出 <see cref="IntentVoteKind.Veto"/> 时，
    /// 最终结论为否决，且第一个已投赞成票的拦截器（<c>economy</c>，<c>Order=10</c>）的 <c>CommitAsync</c> 调用次数严格为 0（零脏写）。
    /// </summary>
    [Fact]
    public async Task TwoPhaseIntentBus_WhenSecondInterceptorVetoes_ShouldPreserveZeroDirtyWritesInFirstInterceptor()
    {
        var clock = new ManualSimulationClock(BaseSimTime);
        var factBus = new BlindFactEventBus();
        using var intentBus = new TwoPhaseIntentBus(clock, factBus);

        var committedEvents = new List<FactEvent>();
        using var sub = factBus.SubscribeTopic(
            NamespaceId.CreateForPlugin("memory"),
            KernelTopics.IntentCommitted,
            (evt, _) =>
            {
                committedEvents.Add(evt);
                return ValueTask.CompletedTask;
            });

        var economyNs = NamespaceId.CreateForPlugin("economy");
        var goalsNs = NamespaceId.CreateForPlugin("goals");
        var trace = new List<string>();
        var walletBalance = 1000.0m;

        var economyInterceptor = new RecordingIntentInterceptor(
            interceptorNamespace: economyNs,
            topicPattern: "resource.money.*",
            order: 10,
            onValidate: _ =>
            {
                trace.Add("economy.validate");
                return IntentVote.Allow("活期账户余额充足");
            },
            onCommit: _ =>
            {
                trace.Add("economy.commit");
                walletBalance -= 300.0m;
                return new IntentReceipt(economyNs, "已扣款 300 元");
            });

        var goalsInterceptor = new RecordingIntentInterceptor(
            interceptorNamespace: goalsNs,
            topicPattern: "resource.money.spend",
            order: 20,
            onValidate: _ =>
            {
                trace.Add("goals.validate");
                return IntentVote.Veto("RENT_RESERVE_LOCKED", "本月底需预留房租预算，禁止大额娱乐支出");
            },
            onCommit: _ =>
            {
                trace.Add("goals.commit");
                return new IntentReceipt(goalsNs, "已更新月度消费额度");
            });

        // 故意逆序注册（先注册 Order=20 再注册 Order=10），验证总线严格按 Order 确定性排序
        using var regGoals = intentBus.RegisterInterceptor(goalsInterceptor);
        using var regEconomy = intentBus.RegisterInterceptor(economyInterceptor);
        Assert.Equal(2, intentBus.InterceptorCount);

        var leisureNs = NamespaceId.CreateForPlugin("leisure");
        var proposal = new IntentProposal(
            source: leisureNs,
            intentTopic: "resource.money.spend",
            simTime: clock.Now,
            parameters: new Dictionary<string, object?> { ["amount"] = 300.0m, ["category"] = "entertainment" });

        var outcome = await intentBus.ProposeIntentAsync(proposal);

        // 阶段一严格按 Order=10 -> Order=20 顺序执行，阶段二完全未触发
        Assert.Equal(["economy.validate", "goals.validate"], trace);
        Assert.False(outcome.IsApproved);
        Assert.False(outcome.IsUnmanagedPassThrough);

        // 关键零脏写断言：第一个拦截器 CommitAsync 严格 0 次调用，钱包余额分毫不差
        Assert.Equal(1, economyInterceptor.ValidateCallCount);
        Assert.Equal(0, economyInterceptor.CommitCallCount);
        Assert.Equal(1000.0m, walletBalance);
        Assert.Equal(1, goalsInterceptor.ValidateCallCount);
        Assert.Equal(0, goalsInterceptor.CommitCallCount);

        var veto = Assert.Single(outcome.Vetoes);
        Assert.Equal(goalsNs, veto.VetoedBy);
        Assert.Equal("RENT_RESERVE_LOCKED", veto.ReasonCode);
        Assert.Contains("预留房租预算", veto.ReasonForAi);
        Assert.Empty(outcome.Receipts);
        Assert.Empty(committedEvents);
    }

    /// <summary>
    /// 验证所有匹配拦截器全票通过时，按 <see cref="IIntentInterceptor.Order"/> 顺序依次执行 <c>CommitAsync</c>
    /// 收集 <see cref="IntentReceipt"/>，并在事实总线上自动广播携带提案与回执快照的 <see cref="KernelTopics.IntentCommitted"/> 事件。
    /// </summary>
    [Fact]
    public async Task TwoPhaseIntentBus_WhenAllInterceptorsApprove_ShouldCommitInOrderAndBroadcastCommittedFact()
    {
        var clock = new ManualSimulationClock(BaseSimTime);
        var factBus = new BlindFactEventBus();
        using var intentBus = new TwoPhaseIntentBus(clock, factBus);

        var economyNs = NamespaceId.CreateForPlugin("economy");
        var goalsNs = NamespaceId.CreateForPlugin("goals");
        var auditNs = NamespaceId.CreateForPlugin("audit_log");
        var trace = new List<string>();
        var walletBalance = 1000.0m;

        var economyInterceptor = new RecordingIntentInterceptor(
            interceptorNamespace: economyNs,
            topicPattern: "resource.money.*",
            order: 10,
            onValidate: _ =>
            {
                trace.Add("economy.validate");
                return IntentVote.Allow();
            },
            onCommit: _ =>
            {
                trace.Add("economy.commit");
                walletBalance -= 260.0m;
                return new IntentReceipt(
                    economyNs,
                    "已扣除 260.00 元，剩余 740.00 元",
                    new Dictionary<string, object?> { ["balance_after"] = walletBalance });
            });

        var goalsInterceptor = new RecordingIntentInterceptor(
            interceptorNamespace: goalsNs,
            topicPattern: "resource.money.spend",
            order: 20,
            onValidate: _ =>
            {
                trace.Add("goals.validate");
                return IntentVote.Allow();
            },
            onCommit: _ =>
            {
                trace.Add("goals.commit");
                return new IntentReceipt(goalsNs, "已计入刚需出行预算");
            });

        // 验证拦截器动态卸载生效
        var transientInterceptor = new RecordingIntentInterceptor(
            interceptorNamespace: auditNs,
            topicPattern: "*",
            order: 5,
            onValidate: _ => IntentVote.Veto("SHOULD_BE_DISPOSED", "已被卸载不应执行"),
            onCommit: _ => null);

        var transientHandle = intentBus.RegisterInterceptor(transientInterceptor);
        transientHandle.Dispose();
        transientHandle.Dispose();

        using var regGoals = intentBus.RegisterInterceptor(goalsInterceptor);
        using var regEconomy = intentBus.RegisterInterceptor(economyInterceptor);
        Assert.Equal(2, intentBus.InterceptorCount);

        var broadcastEvents = new List<FactEvent>();
        using var committedSub = factBus.SubscribeTopic(
            auditNs,
            KernelTopics.IntentCommitted,
            (evt, _) =>
            {
                broadcastEvents.Add(evt);
                return ValueTask.CompletedTask;
            });

        var travelNs = NamespaceId.CreateForPlugin("travel");
        var proposal = new IntentProposal(
            source: travelNs,
            intentTopic: "resource.money.spend",
            simTime: clock.Now,
            parameters: new Dictionary<string, object?> { ["amount"] = 260.0m, ["purpose"] = "返乡高铁票" });

        var outcome = await intentBus.ProposeIntentAsync(proposal);

        // 验证两阶段严格有序：全员 Validate 完成后再按序 Commit
        Assert.Equal(
            ["economy.validate", "goals.validate", "economy.commit", "goals.commit"],
            trace);
        Assert.True(outcome.IsApproved);
        Assert.False(outcome.IsUnmanagedPassThrough);
        Assert.Empty(outcome.Vetoes);
        Assert.Equal(740.0m, walletBalance);
        Assert.Equal(2, outcome.Receipts.Count);
        Assert.Equal(economyNs, outcome.Receipts[0].InterceptorNamespace);
        Assert.Equal(goalsNs, outcome.Receipts[1].InterceptorNamespace);

        // 验证自动广播的 kernel.intent.committed 事实事件及其标准载荷键
        var committedEvt = Assert.Single(broadcastEvents);
        Assert.Equal(NamespaceId.Kernel, committedEvt.Source);
        Assert.Equal(KernelTopics.IntentCommitted, committedEvt.Topic);
        Assert.Equal(WakeupLevel.None, committedEvt.WakeupLevel);
        Assert.Equal(proposal.ProposalId, committedEvt.CausationId);

        var payloadProposal = Assert.IsType<IntentProposal>(committedEvt.Payload[TwoPhaseIntentBus.ProposalPayloadKey]);
        Assert.Equal(proposal.ProposalId, payloadProposal.ProposalId);

        var payloadReceipts = Assert.IsAssignableFrom<IReadOnlyList<IntentReceipt>>(
            committedEvt.Payload[TwoPhaseIntentBus.ReceiptsPayloadKey]);
        Assert.Equal(2, payloadReceipts.Count);
        Assert.Equal(economyNs, payloadReceipts[0].InterceptorNamespace);
        Assert.Equal(goalsNs, payloadReceipts[1].InterceptorNamespace);
    }

    /// <summary>
    /// 用于单元测试精确记录阶段一校验与阶段二提交调用次数的桩拦截器。
    /// </summary>
    private sealed class RecordingIntentInterceptor : IIntentInterceptor
    {
        private readonly Func<IntentProposal, IntentVote> _onValidate;
        private readonly Func<IntentProposal, IntentReceipt?> _onCommit;

        public RecordingIntentInterceptor(
            NamespaceId interceptorNamespace,
            string topicPattern,
            int order,
            Func<IntentProposal, IntentVote> onValidate,
            Func<IntentProposal, IntentReceipt?> onCommit)
        {
            InterceptorNamespace = interceptorNamespace;
            TopicPattern = topicPattern;
            Order = order;
            _onValidate = onValidate;
            _onCommit = onCommit;
        }

        public NamespaceId InterceptorNamespace { get; }

        public string TopicPattern { get; }

        public int Order { get; }

        public int ValidateCallCount { get; private set; }

        public int CommitCallCount { get; private set; }

        public ValueTask<IntentVote> ValidateAsync(IntentProposal proposal, CancellationToken cancellationToken = default)
        {
            ValidateCallCount++;
            return ValueTask.FromResult(_onValidate(proposal));
        }

        public ValueTask<IntentReceipt?> CommitAsync(IntentProposal proposal, CancellationToken cancellationToken = default)
        {
            CommitCallCount++;
            return ValueTask.FromResult(_onCommit(proposal));
        }
    }
}
