// ============================================================================
// 模块分层：Layer 3 - 事件内核子系统门面聚合层 (Avls.Kernel.Events)
// 文件职责：定义事件微内核聚合根门面类 (EventKernelSubsystem)，统一组装、暴露并托管
//           模拟时钟、盲盒事实总线、匿名两阶段意图总线、持续进程槽状态机、紧迫度上限
//           校准器、施密特越界监测器、双轨唤醒仲裁器与单飞防抖合并认知邮箱的全生命周期，
//           并提供世界时间步推进 (TickWorldAsync) 与沙箱故障集中查询入口。
// 边界约束：1. 主构造函数面向抽象接口契约（IFactEventBus / IIntentHookBus /
//              ISpanManager / ICognitiveInbox），支持测试替身灵活注入；
//           2. 静态工厂 CreateDefault 封装 BlindFactEventBus.SetWakeupSink 与
//              WakeupArbiter 的双向回环绑定及 EventKernelOptions 映射；
//           3. Dispose 按逆序幂等释放内部托管的 IDisposable 组件资源，杜绝句柄泄漏。
// ============================================================================

using System.Collections.Concurrent;
using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;
using Avls.Kernel.Events.Gatekeeping;
using Avls.Kernel.Events.Routing;
using Avls.Kernel.Events.Spans;

namespace Avls.Kernel.Events;

/// <summary>
/// 微内核事件系统门面聚合根（Facade &amp; Composition Root）：一站式聚合时间推进、盲盒路由、持续态托管与认知唤醒门控全链路核心组件。
/// </summary>
/// <remarks>
/// <para>装配与生命周期职责：</para>
/// <list type="bullet">
///   <item><description>向上层宿主、插件引导器与集成测试统一暴露 <see cref="Clock"/>、<see cref="FactBus"/>、<see cref="IntentBus"/>、<see cref="SpanManager"/>（别名 <see cref="Spans"/>）、<see cref="UrgencyCalibrator"/>、<see cref="UrgencyMonitor"/>、<see cref="WakeupArbiter"/> 与 <see cref="CognitiveInbox"/>（别名 <see cref="Inbox"/>）核心组件视图。</description></item>
///   <item><description>提供统一世界时间步推进方法 <see cref="TickWorldAsync"/>（同步驱动手动时钟、广播 <see cref="KernelTopics.WorldTick"/> 并推进活跃持续进程槽）及插件订阅异常审计查询 <see cref="GetRecordedFaults"/>。</description></item>
///   <item><description>实现幂等 <see cref="IDisposable"/>，在子系统卸载时按依赖逆序安全清理邮箱、持续态信号量及底层总线资源。</description></item>
/// </list>
/// </remarks>
public sealed class EventKernelSubsystem : IDisposable
{
    /// <summary>
    /// <see cref="KernelTopics.WorldTick"/> 全局脉冲事件载荷中记录本次推进模拟分钟数的标准键名。
    /// </summary>
    /// <remarks>键名固定为 <c>"delta_minutes"</c>。</remarks>
    public const string WorldTickDeltaMinutesPayloadKey = "delta_minutes";

    /// <summary>
    /// 线程安全记录自子系统创建以来，被事实总线沙箱隔离捕获的所有订阅插件异常日志队列。
    /// </summary>
    private readonly ConcurrentQueue<SubscriberFaultRecord> _recordedFaults;

    /// <summary>
    /// 子系统销毁幂等标记（<c>0</c> 表示存活，<c>1</c> 表示已执行过 <see cref="Dispose"/>）。
    /// </summary>
    private int _disposed;

    /// <summary>
    /// 使用全套已实例化的核心接口与门控引擎显式构造 <see cref="EventKernelSubsystem"/> 聚合根。
    /// </summary>
    /// <remarks>
    /// 适用于精细化单元测试或宿主自定义替换任意子组件实现的注入场景，构造阶段对全部八项核心依赖执行严格非空守卫。
    /// </remarks>
    /// <param name="clock">模拟世界统一双时钟接口实例。</param>
    /// <param name="factBus">盲盒事实广播事件总线接口实例。</param>
    /// <param name="intentBus">两阶段匿名跨插件意图校验总线接口实例。</param>
    /// <param name="spanManager">持续进程槽生命周期管理器接口实例。</param>
    /// <param name="urgencyCalibrator">马斯洛五级需求上限紧迫度校准器实例。</param>
    /// <param name="urgencyMonitor">基于施密特触发器与分级冷却的感知越界监测器实例。</param>
    /// <param name="wakeupArbiter">双轨唤醒屏障仲裁器实例。</param>
    /// <param name="cognitiveInbox">单飞防抖合并认知邮箱接口实例。</param>
    /// <exception cref="ArgumentNullException">当任一构造参数为 <see langword="null"/> 时抛出。</exception>
    public EventKernelSubsystem(
        ISimulationClock clock,
        IFactEventBus factBus,
        IIntentHookBus intentBus,
        ISpanManager spanManager,
        UrgencyCalibrator urgencyCalibrator,
        SchmittUrgencyMonitor urgencyMonitor,
        WakeupArbiter wakeupArbiter,
        ICognitiveInbox cognitiveInbox)
        : this(
            clock,
            factBus,
            intentBus,
            spanManager,
            urgencyCalibrator,
            urgencyMonitor,
            wakeupArbiter,
            cognitiveInbox,
            recordedFaults: null)
    {
    }

    /// <summary>
    /// 基于给定的模拟时钟、事实广播总线与匿名意图总线，一站式自动创建并组装持续进程管理器、紧迫度校准/监测器、认知邮箱与唤醒仲裁器。
    /// </summary>
    /// <remarks>
    /// 若调用方未显式提供 <paramref name="spanManager"/> 或 <paramref name="urgencyCalibrator"/>，
    /// 本构造函数将默认实例化标准生产实现 <see cref="Avls.Kernel.Events.Spans.SpanManager"/> 与 <see cref="Gatekeeping.UrgencyCalibrator"/>，
    /// 并在传入的 <paramref name="factBus"/> 为 <see cref="BlindFactEventBus"/> 时自动将其唤醒出口绑定至新建的 <see cref="WakeupArbiter"/>。
    /// </remarks>
    /// <param name="clock">模拟世界统一双时钟接口实例。</param>
    /// <param name="factBus">盲盒事实广播事件总线接口实例。</param>
    /// <param name="intentBus">两阶段匿名跨插件意图校验总线接口实例。</param>
    /// <param name="spanManager">可选自定义持续进程槽管理器；若为 <see langword="null"/> 则自动创建 <see cref="Avls.Kernel.Events.Spans.SpanManager"/>。</param>
    /// <param name="urgencyCalibrator">可选紧迫度上限校准器；若为 <see langword="null"/> 则自动创建默认 <see cref="Gatekeeping.UrgencyCalibrator"/>。</param>
    /// <param name="monitorOptions">可选施密特紧迫度监测器阈值与冷却配置。</param>
    /// <param name="inboxOptions">可选单飞认知邮箱滑动防抖配置。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="clock"/>、<paramref name="factBus"/> 或 <paramref name="intentBus"/> 为 <see langword="null"/> 时抛出。</exception>
    public EventKernelSubsystem(
        ISimulationClock clock,
        IFactEventBus factBus,
        IIntentHookBus intentBus,
        ISpanManager? spanManager = null,
        UrgencyCalibrator? urgencyCalibrator = null,
        SchmittMonitorOptions? monitorOptions = null,
        CognitiveInboxOptions? inboxOptions = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(factBus);
        ArgumentNullException.ThrowIfNull(intentBus);

        _recordedFaults = new ConcurrentQueue<SubscriberFaultRecord>();

        var resolvedSpanManager = spanManager ?? new SpanManager(clock, factBus);
        var resolvedCalibrator = urgencyCalibrator ?? new UrgencyCalibrator();
        var resolvedMonitor = new SchmittUrgencyMonitor(clock, resolvedCalibrator, factBus, monitorOptions);
        var resolvedInbox = new CognitiveInbox(clock, resolvedSpanManager, factBus, inboxOptions);
        var resolvedArbiter = new WakeupArbiter(resolvedSpanManager, resolvedInbox);

        if (factBus is BlindFactEventBus blindFactBus)
        {
            blindFactBus.SetWakeupSink((evt, ct) => resolvedArbiter.EvaluateAndRouteAsync(evt, ct));
        }

        Clock = clock;
        FactBus = factBus;
        IntentBus = intentBus;
        SpanManager = resolvedSpanManager;
        UrgencyCalibrator = resolvedCalibrator;
        UrgencyMonitor = resolvedMonitor;
        WakeupArbiter = resolvedArbiter;
        CognitiveInbox = resolvedInbox;
    }

    /// <summary>
    /// 供内部静态工厂共享故障记录队列的私有全参构造函数。
    /// </summary>
    /// <param name="clock">模拟时钟实例。</param>
    /// <param name="factBus">事实事件总线实例。</param>
    /// <param name="intentBus">两阶段意图总线实例。</param>
    /// <param name="spanManager">持续进程管理器实例。</param>
    /// <param name="urgencyCalibrator">紧迫度校准器实例。</param>
    /// <param name="urgencyMonitor">施密特监测器实例。</param>
    /// <param name="wakeupArbiter">唤醒仲裁器实例。</param>
    /// <param name="cognitiveInbox">单飞认知邮箱实例。</param>
    /// <param name="recordedFaults">可选预创建的故障记录队列。</param>
    private EventKernelSubsystem(
        ISimulationClock clock,
        IFactEventBus factBus,
        IIntentHookBus intentBus,
        ISpanManager spanManager,
        UrgencyCalibrator urgencyCalibrator,
        SchmittUrgencyMonitor urgencyMonitor,
        WakeupArbiter wakeupArbiter,
        ICognitiveInbox cognitiveInbox,
        ConcurrentQueue<SubscriberFaultRecord>? recordedFaults)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(factBus);
        ArgumentNullException.ThrowIfNull(intentBus);
        ArgumentNullException.ThrowIfNull(spanManager);
        ArgumentNullException.ThrowIfNull(urgencyCalibrator);
        ArgumentNullException.ThrowIfNull(urgencyMonitor);
        ArgumentNullException.ThrowIfNull(wakeupArbiter);
        ArgumentNullException.ThrowIfNull(cognitiveInbox);

        _recordedFaults = recordedFaults ?? new ConcurrentQueue<SubscriberFaultRecord>();
        Clock = clock;
        FactBus = factBus;
        IntentBus = intentBus;
        SpanManager = spanManager;
        UrgencyCalibrator = urgencyCalibrator;
        UrgencyMonitor = urgencyMonitor;
        WakeupArbiter = wakeupArbiter;
        CognitiveInbox = cognitiveInbox;
    }

    /// <summary>
    /// 微内核全局共享的模拟世界统一时钟真值源。
    /// </summary>
    /// <remarks>提供显式绑定世界时区（默认东八区）的时间点查询，供所有脉冲、冷却与事件打标共用。</remarks>
    public ISimulationClock Clock { get; }

    /// <summary>
    /// 一对多单向盲盒事实广播事件总线。
    /// </summary>
    /// <remarks>承载全系统不可变 <see cref="FactEvent"/> 的主题/语义标签分发与单插件异常隔离。</remarks>
    public IFactEventBus FactBus { get; }

    /// <summary>
    /// 两阶段匿名跨插件意图校验与有序提交钩子总线。
    /// </summary>
    /// <remarks>负责在不耦合具体插件名的前提下执行前置条件只读投票、一票否决回退与原子提交回执广播。</remarks>
    public IIntentHookBus IntentBus { get; }

    /// <summary>
    /// 跨时间持续进程槽（Span）生命周期状态机管理器。
    /// </summary>
    /// <remarks>托管主身体槽及扩展互斥槽上的启动顶替、周期脉冲推进、软中断冻结恢复与四分类中断结算。</remarks>
    public ISpanManager SpanManager { get; }

    /// <summary>
    /// 持续进程槽管理器的简短门面访问属性（指向同一 <see cref="SpanManager"/> 实例）。
    /// </summary>
    /// <remarks>便于宿主与集成测试通过 <c>kernel.Spans</c> 简洁语法操控持续进程。</remarks>
    public ISpanManager Spans => SpanManager;

    /// <summary>
    /// 马斯洛（Maslow）五级需求紧迫度防通胀校准器。
    /// </summary>
    /// <remarks>对各插件上报的原始紧迫度施加命名空间权重与需求层级硬上限封顶。</remarks>
    public UrgencyCalibrator UrgencyCalibrator { get; }

    /// <summary>
    /// 基于施密特迟滞回差与分级冷却期的环境感知越界监测器。
    /// </summary>
    /// <remarks>负责过滤连续数值临界震荡，仅在向上跨越水位档或同档冷却到期时发布 <see cref="KernelTopics.UrgencyCrossed"/>。</remarks>
    public SchmittUrgencyMonitor UrgencyMonitor { get; }

    /// <summary>
    /// 衔接事实广播管道、持续进程屏障与认知邮箱的双轨唤醒仲裁器。
    /// </summary>
    /// <remarks>执行硬抢占先行强断进程、软唤醒屏障比对拦截积压及活跃进程挂起待裁决分流。</remarks>
    public WakeupArbiter WakeupArbiter { get; }

    /// <summary>
    /// 负责真实时间滑动防抖合并封帧与 Single-Flight 单轮认知租约管控的认知邮箱。
    /// </summary>
    /// <remarks>保证同一时刻仅有一个大模型认知回合运行，并在回合提交或异常销毁时自动恢复未被中断的软挂起进程。</remarks>
    public ICognitiveInbox CognitiveInbox { get; }

    /// <summary>
    /// 单飞防抖合并认知邮箱的简短门面访问属性（指向同一 <see cref="CognitiveInbox"/> 实例）。
    /// </summary>
    /// <remarks>便于宿主循环通过 <c>kernel.Inbox.AcquireNextTurnAsync(...)</c> 获取单轮认知租约。</remarks>
    public ICognitiveInbox Inbox => CognitiveInbox;

    /// <summary>
    /// 基于统一配置包 <see cref="EventKernelOptions"/> 与指定模拟时钟构建全套默认生产级 <see cref="EventKernelSubsystem"/> 实例。
    /// </summary>
    /// <remarks>
    /// 自动挂载订阅故障观测器队列，并将 <see cref="BlindFactEventBus"/> 的尾端唤醒管道连接至 <see cref="WakeupArbiter"/>。
    /// </remarks>
    /// <param name="clock">模拟世界统一时钟实例；若为 <see langword="null"/> 默认创建实时东八区 <see cref="SystemSimulationClock"/>。</param>
    /// <param name="options">统一事件内核配置包；若为 <see langword="null"/> 则采用默认生产参数。</param>
    /// <returns>已完成全链路装配的 <see cref="EventKernelSubsystem"/> 实例。</returns>
    public static EventKernelSubsystem CreateDefault(
        ISimulationClock? clock,
        EventKernelOptions? options)
    {
        var resolvedClock = clock ?? new SystemSimulationClock();
        var resolvedOptions = options ?? new EventKernelOptions();
        var faultQueue = new ConcurrentQueue<SubscriberFaultRecord>();

        var factBus = new BlindFactEventBus(
            wakeupSink: null,
            faultObserver: fault =>
            {
                faultQueue.Enqueue(fault);
                resolvedOptions.FaultObserver?.Invoke(fault);
            });

        var intentBus = new TwoPhaseIntentBus(resolvedClock, factBus);
        var spanManager = new SpanManager(resolvedClock, factBus);
        var calibrator = new UrgencyCalibrator(resolvedOptions.NamespaceUrgencyWeights);
        var monitor = new SchmittUrgencyMonitor(
            resolvedClock,
            calibrator,
            factBus,
            resolvedOptions.CustomUrgencyBands,
            resolvedOptions.SchmittHysteresisMargin);

        var inbox = new CognitiveInbox(
            resolvedClock,
            spanManager,
            factBus,
            new CognitiveInboxOptions
            {
                DebounceWindow = resolvedOptions.DebounceWindow,
                MaxBatchWait = resolvedOptions.MaxBatchWait
            });

        var arbiter = new WakeupArbiter(spanManager, inbox);
        factBus.SetWakeupSink((evt, ct) => arbiter.EvaluateAndRouteAsync(evt, ct));

        return new EventKernelSubsystem(
            clock: resolvedClock,
            factBus: factBus,
            intentBus: intentBus,
            spanManager: spanManager,
            urgencyCalibrator: calibrator,
            urgencyMonitor: monitor,
            wakeupArbiter: arbiter,
            cognitiveInbox: inbox,
            recordedFaults: faultQueue);
    }

    /// <summary>
    /// 使用全套默认生产级引擎一键构建完成双向唤醒链路绑定的 <see cref="EventKernelSubsystem"/> 实例（支持快捷防抖覆盖参数）。
    /// </summary>
    /// <remarks>
    /// <para>分步装配流程：</para>
    /// <list type="number">
    ///   <item><description>解析模拟时钟（缺省时创建绑定东八区的实时 <see cref="SystemSimulationClock"/>）并合并认知邮箱防抖覆盖参数；</description></item>
    ///   <item><description>实例化带沙箱故障归档队列的 <see cref="BlindFactEventBus"/> 与 <see cref="TwoPhaseIntentBus"/>；</description></item>
    ///   <item><description>构建持续进程槽管理器、紧迫度校准与施密特监测器、认知邮箱及唤醒仲裁器；</description></item>
    ///   <item><description>调用 <see cref="BlindFactEventBus.SetWakeupSink"/> 将事实总线尾端唤醒出口闭环连接至 <see cref="Gatekeeping.WakeupArbiter.EvaluateAndRouteAsync"/>。</description></item>
    /// </list>
    /// </remarks>
    /// <param name="clock">可选模拟世界时钟；若为 <see langword="null"/> 默认创建实时东八区 <see cref="SystemSimulationClock"/>。</param>
    /// <param name="debounceWindow">可选快捷覆盖的防抖时间窗（例如单元测试传入 <see cref="TimeSpan.Zero"/>）；若非空则覆盖 <paramref name="inboxOptions"/> 中的同名项。</param>
    /// <param name="maxBatchWait">可选快捷覆盖的单批次最大等待时长；若非空则覆盖 <paramref name="inboxOptions"/> 中的同名项。</param>
    /// <param name="monitorOptions">可选施密特紧迫度监测器阈值与冷却配置。</param>
    /// <param name="inboxOptions">可选单飞认知邮箱完整配置对象。</param>
    /// <param name="namespaceWeights">可选的各命名空间紧迫度缩放权重字典。</param>
    /// <param name="faultObserver">可选的事实总线单插件订阅异常隔离审计回调。</param>
    /// <returns>已完成全链路事件广播、意图钩子、持续态管理与单飞唤醒闭环装配的 <see cref="EventKernelSubsystem"/> 实例。</returns>
    public static EventKernelSubsystem CreateDefault(
        ISimulationClock? clock = null,
        TimeSpan? debounceWindow = null,
        TimeSpan? maxBatchWait = null,
        SchmittMonitorOptions? monitorOptions = null,
        CognitiveInboxOptions? inboxOptions = null,
        IReadOnlyDictionary<NamespaceId, double>? namespaceWeights = null,
        Action<SubscriberFaultRecord>? faultObserver = null)
    {
        var resolvedClock = clock ?? new SystemSimulationClock();
        var faultQueue = new ConcurrentQueue<SubscriberFaultRecord>();

        var resolvedInboxOptions = inboxOptions ?? new CognitiveInboxOptions();
        if (debounceWindow.HasValue)
        {
            resolvedInboxOptions = resolvedInboxOptions with { DebounceWindow = debounceWindow.Value };
        }

        if (maxBatchWait.HasValue)
        {
            resolvedInboxOptions = resolvedInboxOptions with { MaxBatchWait = maxBatchWait.Value };
        }

        var factBus = new BlindFactEventBus(
            wakeupSink: null,
            faultObserver: fault =>
            {
                faultQueue.Enqueue(fault);
                faultObserver?.Invoke(fault);
            });

        var intentBus = new TwoPhaseIntentBus(resolvedClock, factBus);
        var spanManager = new SpanManager(resolvedClock, factBus);
        var calibrator = new UrgencyCalibrator(namespaceWeights);
        var monitor = new SchmittUrgencyMonitor(resolvedClock, calibrator, factBus, monitorOptions);
        var inbox = new CognitiveInbox(resolvedClock, spanManager, factBus, resolvedInboxOptions);
        var arbiter = new WakeupArbiter(spanManager, inbox);

        factBus.SetWakeupSink((evt, ct) => arbiter.EvaluateAndRouteAsync(evt, ct));

        return new EventKernelSubsystem(
            clock: resolvedClock,
            factBus: factBus,
            intentBus: intentBus,
            spanManager: spanManager,
            urgencyCalibrator: calibrator,
            urgencyMonitor: monitor,
            wakeupArbiter: arbiter,
            cognitiveInbox: inbox,
            recordedFaults: faultQueue);
    }

    /// <summary>
    /// 通过自定义总线工厂委托一站式装配完整的事件内核子系统，自动闭合“事实总线唤醒候选转发 -&gt; <see cref="Gatekeeping.WakeupArbiter.HandleWakeupCandidateAsync"/>”双向回环引用。
    /// </summary>
    /// <remarks>适用于需要注入装饰器总线或自定义 <see cref="IFactEventBus"/> / <see cref="IIntentHookBus"/> 包装实现的扩展场景。</remarks>
    /// <param name="clock">模拟世界统一双时钟接口实例；若为 <see langword="null"/> 默认创建实时东八区 <see cref="SystemSimulationClock"/>。</param>
    /// <param name="factBusFactory">接收唤醒候选处理委托并返回 <see cref="IFactEventBus"/> 实例的工厂委托。</param>
    /// <param name="intentBusFactory">接收已创建的 <see cref="IFactEventBus"/> 并返回 <see cref="IIntentHookBus"/> 实例的工厂委托。</param>
    /// <param name="namespaceWeights">可选的各命名空间紧迫度缩放权重字典。</param>
    /// <param name="monitorOptions">可选的施密特紧迫度监测器配置项。</param>
    /// <param name="inboxOptions">可选的单飞认知邮箱防抖配置项。</param>
    /// <returns>已完成全链路事件路由与唤醒门控闭环绑定的 <see cref="EventKernelSubsystem"/> 实例。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="factBusFactory"/> 或 <paramref name="intentBusFactory"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="InvalidOperationException">当工厂委托返回 <see langword="null"/> 实例时抛出。</exception>
    public static EventKernelSubsystem CreateWithBusFactories(
        ISimulationClock? clock,
        Func<Func<FactEvent, CancellationToken, ValueTask>, IFactEventBus> factBusFactory,
        Func<IFactEventBus, IIntentHookBus> intentBusFactory,
        IReadOnlyDictionary<NamespaceId, double>? namespaceWeights = null,
        SchmittMonitorOptions? monitorOptions = null,
        CognitiveInboxOptions? inboxOptions = null)
    {
        ArgumentNullException.ThrowIfNull(factBusFactory);
        ArgumentNullException.ThrowIfNull(intentBusFactory);

        var resolvedClock = clock ?? new SystemSimulationClock();
        WakeupArbiter? wiredArbiter = null;

        var factBus = factBusFactory((evt, ct) =>
            wiredArbiter is null
                ? ValueTask.CompletedTask
                : wiredArbiter.HandleWakeupCandidateAsync(evt, ct))
            ?? throw new InvalidOperationException("factBusFactory 返回的 IFactEventBus 实例不能为 null。");

        var intentBus = intentBusFactory(factBus)
            ?? throw new InvalidOperationException("intentBusFactory 返回的 IIntentHookBus 实例不能为 null。");

        var calibrator = new UrgencyCalibrator(namespaceWeights);
        var subsystem = new EventKernelSubsystem(
            clock: resolvedClock,
            factBus: factBus,
            intentBus: intentBus,
            spanManager: null,
            urgencyCalibrator: calibrator,
            monitorOptions: monitorOptions,
            inboxOptions: inboxOptions);

        wiredArbiter = subsystem.WakeupArbiter;
        return subsystem;
    }

    /// <summary>
    /// 将模拟世界向前推进指定的分钟步长：若绑定的是可控 <see cref="ManualSimulationClock"/> 则同步拨快时钟，
    /// 随后广播 <see cref="KernelTopics.WorldTick"/> 后台演化事件并驱动 <see cref="SpanManager"/> 推进所有活跃持续进程。
    /// </summary>
    /// <remarks>
    /// <para>分步推进顺序：</para>
    /// <list type="number">
    ///   <item><description>校验 <paramref name="deltaMinutes"/> 为有限非负实数；若为 <c>0.0</c> 则幂等直接返回；</description></item>
    ///   <item><description>当 <see cref="Clock"/> 为 <see cref="ManualSimulationClock"/> 时调用 <see cref="ManualSimulationClock.Advance"/> 对齐模拟世界时钟；</description></item>
    ///   <item><description>在 <see cref="FactBus"/> 上广播静默级 <see cref="KernelTopics.WorldTick"/> 事件驱动插件后台数值演化；</description></item>
    ///   <item><description>调用 <see cref="ISpanManager.AdvanceTimeAsync"/> 结算周期脉冲及自然到期的持续进程完成唤醒。</description></item>
    /// </list>
    /// </remarks>
    /// <param name="deltaMinutes">本次向前推进的正向模拟分钟数。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>表示本次世界时钟步进、全局脉冲广播与持续进程推进全部完成的异步任务。</returns>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="deltaMinutes"/> 小于零、为 <see cref="double.NaN"/> 或无穷大时抛出。</exception>
    /// <exception cref="ObjectDisposedException">当子系统实例已调用 <see cref="Dispose"/> 销毁时抛出。</exception>
    public async Task TickWorldAsync(double deltaMinutes, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (double.IsNaN(deltaMinutes) || double.IsInfinity(deltaMinutes) || deltaMinutes < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(deltaMinutes), deltaMinutes, "推进模拟世界的分钟步长必须为有限非负实数。");
        }

        if (deltaMinutes == 0.0)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (Clock is ManualSimulationClock manualClock)
        {
            manualClock.Advance(TimeSpan.FromMinutes(deltaMinutes));
        }

        // 自定义只读黑板，但是在全局脉冲事件中只包含间隔的模拟时间参数
        var tickPayload = new Dictionary<string, object?>(1, StringComparer.Ordinal)
        {
            [WorldTickDeltaMinutesPayloadKey] = deltaMinutes
        };

        var worldTickEvent = new FactEvent(
            source: NamespaceId.Kernel,
            topic: KernelTopics.WorldTick,
            simTime: Clock.Now,
            wakeupLevel: WakeupLevel.None,
            urgency: 0.0,
            isVisibleToAi: false,
            aiSummary: string.Empty,
            payload: tickPayload);

        await FactBus.PublishAsync(worldTickEvent, cancellationToken).ConfigureAwait(false);
        await SpanManager.AdvanceTimeAsync(deltaMinutes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 获取自子系统启动以来由事实总线异常隔离沙箱捕获记录的全部插件订阅故障快照列表。
    /// </summary>
    /// <remarks>无锁线程安全快照拷贝，可用于健康检查端点或集成测试断言零隐藏插件崩溃。</remarks>
    /// <returns>按捕获时间先后顺序排列的只读 <see cref="SubscriberFaultRecord"/> 列表。</returns>
    public IReadOnlyList<SubscriberFaultRecord> GetRecordedFaults() => [.. _recordedFaults];

    /// <summary>
    /// 按依赖逆序幂等释放子系统内部实现了 <see cref="IDisposable"/> 的托管组件资源。
    /// </summary>
    /// <remarks>
    /// 释放顺序依次为：<see cref="CognitiveInbox"/>、<see cref="SpanManager"/>、<see cref="IntentBus"/>、<see cref="FactBus"/>；
    /// 多次重复调用通过原子锁存直接短路返回。
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        (CognitiveInbox as IDisposable)?.Dispose();
        (SpanManager as IDisposable)?.Dispose();
        (IntentBus as IDisposable)?.Dispose();
        (FactBus as IDisposable)?.Dispose();
    }
}
