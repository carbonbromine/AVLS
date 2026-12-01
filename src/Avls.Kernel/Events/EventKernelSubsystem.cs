// ============================================================================
// 模块分层：Layer 3 - 事件内核子系统门面聚合层 (Avls.Kernel.Events)
// 文件职责：定义事件微内核纯粹的组合根与生命周期容器 (EventKernelSubsystem)，聚焦于
//           核心组件装配、唤醒回环接线 (SetWakeupSink)、统一只读门面暴露、沙箱故障
//           审计汇集与按依赖逆序安全销毁 (Dispose)。
// 边界约束：1. 严格遵循单一职责原则（SRP）：世界时间单步推进逻辑已彻底剥离至独立的
//              IWorldTickDriver / WorldTickDriver，通过 WorldTicker 属性统一暴露；
//           2. 仅保留 1 个公开全显式接口化 DI 构造函数 + 单一真值装配路径 (AssembleCore)，
//              彻底消除重复装配代码与模糊的半自动构造重载；
//           3. 本类定位为宿主 (Avls.Host) 与内核内部装配门面，后续业务插件应通过受限窄接口
//              IPluginContext 接入，严禁向业务插件直接裸露本聚合根实例。
// ============================================================================

using System.Collections.Concurrent;
using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;
using Avls.Kernel.Events.Gatekeeping;
using Avls.Kernel.Events.Routing;
using Avls.Kernel.Events.Spans;
using Avls.Kernel.Events.Ticking;

namespace Avls.Kernel.Events;

/// <summary>
/// 微内核事件系统顶层门面聚合根与生命周期容器（Facade &amp; Composition Root）。
/// </summary>
/// <remarks>
/// <para>职责边界与安全定位：</para>
/// <list type="bullet">
///   <item><description><b>纯粹装配与托管容器</b>：负责实例化并闭环连接 <see cref="Clock"/>、<see cref="FactBus"/>、<see cref="IntentBus"/>、<see cref="SpanManager"/>、<see cref="UrgencyCalibrator"/>、<see cref="UrgencyMonitor"/>、<see cref="WakeupArbiter"/>、<see cref="CognitiveInbox"/> 与 <see cref="WorldTicker"/> 九大核心组件，不混入运行期具体时间推进编排代码。</description></item>
///   <item><description><b>单一真值装配链路</b>：<see cref="CreateDefault"/> 与 <see cref="CreateWithBusFactories"/> 共享同一套内部装配核心，杜绝多处重复初始化带来的演进漏改隐患。</description></item>
///   <item><description><b>宿主级访问隔离</b>：仅供上层宿主（<c>Avls.Host</c>）、内核跨子系统协作与测试套件持有；外部业务插件须通过绑定自身命名空间的受限上下文接入。</description></item>
/// </list>
/// </remarks>
public sealed class EventKernelSubsystem : IDisposable
{
    /// <summary>
    /// 线程安全记录自子系统创建以来，被事实总线沙箱隔离捕获的所有订阅插件异常日志队列。
    /// </summary>
    private readonly ConcurrentQueue<SubscriberFaultRecord> _recordedFaults;

    /// <summary>
    /// 子系统销毁幂等标记（<c>0</c> 表示存活，<c>1</c> 表示已执行过 <see cref="Dispose"/>）。
    /// </summary>
    private int _disposed;

    /// <summary>
    /// 使用全套已实例化的核心抽象契约与引擎显式构造 <see cref="EventKernelSubsystem"/> 组合根。
    /// </summary>
    /// <remarks>
    /// 适用于外部依赖注入（DI）容器托管或全量 Mock 替身注入的精细化测试场景；构造阶段对全部九项核心组件执行严格非空守卫。
    /// </remarks>
    /// <param name="clock">模拟世界统一双时钟接口实例。</param>
    /// <param name="factBus">盲盒事实广播事件总线接口实例。</param>
    /// <param name="intentBus">两阶段匿名跨插件意图校验总线接口实例。</param>
    /// <param name="spanManager">持续进程槽生命周期管理器接口实例。</param>
    /// <param name="urgencyCalibrator">马斯洛五级需求上限紧迫度校准器实例。</param>
    /// <param name="urgencyMonitor">基于施密特触发器与分级冷却的感知越界监测器实例。</param>
    /// <param name="wakeupArbiter">双轨唤醒屏障仲裁器接口实例。</param>
    /// <param name="cognitiveInbox">单飞防抖合并认知邮箱接口实例。</param>
    /// <param name="worldTicker">模拟世界时间单步推进驱动器接口实例。</param>
    /// <exception cref="ArgumentNullException">当任一构造参数为 <see langword="null"/> 时抛出。</exception>
    public EventKernelSubsystem(
        ISimulationClock clock,
        IFactEventBus factBus,
        IIntentHookBus intentBus,
        ISpanManager spanManager,
        UrgencyCalibrator urgencyCalibrator,
        SchmittUrgencyMonitor urgencyMonitor,
        IWakeupArbiter wakeupArbiter,
        ICognitiveInbox cognitiveInbox,
        IWorldTickDriver worldTicker)
        : this(
            clock,
            factBus,
            intentBus,
            spanManager,
            urgencyCalibrator,
            urgencyMonitor,
            wakeupArbiter,
            cognitiveInbox,
            worldTicker,
            recordedFaults: null)
    {
    }

    /// <summary>
    /// 供内部单一真值装配流程注入共享故障审计队列的私有委托构造函数。
    /// </summary>
    private EventKernelSubsystem(
        ISimulationClock clock,
        IFactEventBus factBus,
        IIntentHookBus intentBus,
        ISpanManager spanManager,
        UrgencyCalibrator urgencyCalibrator,
        SchmittUrgencyMonitor urgencyMonitor,
        IWakeupArbiter wakeupArbiter,
        ICognitiveInbox cognitiveInbox,
        IWorldTickDriver worldTicker,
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
        ArgumentNullException.ThrowIfNull(worldTicker);

        _recordedFaults = recordedFaults ?? new ConcurrentQueue<SubscriberFaultRecord>();
        Clock = clock;
        FactBus = factBus;
        IntentBus = intentBus;
        SpanManager = spanManager;
        UrgencyCalibrator = urgencyCalibrator;
        UrgencyMonitor = urgencyMonitor;
        WakeupArbiter = wakeupArbiter;
        CognitiveInbox = cognitiveInbox;
        WorldTicker = worldTicker;
    }

    /// <summary>
    /// 微内核全局共享的模拟世界统一时钟真值源。
    /// </summary>
    public ISimulationClock Clock { get; }

    /// <summary>
    /// 一对多单向盲盒事实广播事件总线。
    /// </summary>
    public IFactEventBus FactBus { get; }

    /// <summary>
    /// 两阶段匿名跨插件意图校验与有序提交钩子总线。
    /// </summary>
    public IIntentHookBus IntentBus { get; }

    /// <summary>
    /// 跨时间持续进程槽（Span）生命周期状态机管理器。
    /// </summary>
    public ISpanManager SpanManager { get; }

    /// <summary>
    /// 持续进程槽管理器的简短门面访问属性（指向同一 <see cref="SpanManager"/> 实例）。
    /// </summary>
    public ISpanManager Spans => SpanManager;

    /// <summary>
    /// 马斯洛（Maslow）五级需求紧迫度防通胀校准器。
    /// </summary>
    public UrgencyCalibrator UrgencyCalibrator { get; }

    /// <summary>
    /// 基于施密特迟滞回差与分级冷却期的环境感知越界监测器。
    /// </summary>
    public SchmittUrgencyMonitor UrgencyMonitor { get; }

    /// <summary>
    /// 衔接事实广播管道、持续进程屏障与认知邮箱的双轨唤醒仲裁器。
    /// </summary>
    public IWakeupArbiter WakeupArbiter { get; }

    /// <summary>
    /// 负责真实时间滑动防抖合并封帧与 Single-Flight 单轮认知租约管控的认知邮箱。
    /// </summary>
    public ICognitiveInbox CognitiveInbox { get; }

    /// <summary>
    /// 单飞防抖合并认知邮箱的简短门面访问属性（指向同一 <see cref="CognitiveInbox"/> 实例）。
    /// </summary>
    public ICognitiveInbox Inbox => CognitiveInbox;

    /// <summary>
    /// 独立解耦的模拟世界时间单步推进驱动器（负责推进手动时钟、广播 <see cref="KernelTopics.WorldTick"/> 与推进活跃持续进程）。
    /// </summary>
    public IWorldTickDriver WorldTicker { get; }

    /// <summary>
    /// 基于统一配置包 <see cref="EventKernelOptions"/> 与可选模拟时钟，一键构建全套默认生产级 <see cref="EventKernelSubsystem"/> 实例。
    /// </summary>
    /// <remarks>
    /// 单元测试可直接传入 <see cref="EventKernelOptions.DeterministicTest"/> 或 <see cref="EventKernelOptions.WithDebounce"/> 预设以跳过真实防抖等待。
    /// </remarks>
    /// <param name="clock">可选模拟世界时钟；若为 <see langword="null"/> 默认创建实时东八区 <see cref="SystemSimulationClock"/>。</param>
    /// <param name="options">可选统一事件内核配置包；若为 <see langword="null"/> 则采用默认生产参数（3s 防抖 / 8s 上限）。</param>
    /// <returns>已完成双向唤醒回环接线与故障审计绑定的 <see cref="EventKernelSubsystem"/> 实例。</returns>
    public static EventKernelSubsystem CreateDefault(
        ISimulationClock? clock = null,
        EventKernelOptions? options = null)
    {
        var resolvedClock = clock ?? new SystemSimulationClock();
        var resolvedOptions = options ?? new EventKernelOptions();
        resolvedOptions.Validate();

        var faultQueue = new ConcurrentQueue<SubscriberFaultRecord>();
        var externalFaultObserver = resolvedOptions.FaultObserver;

        var factBus = new BlindFactEventBus(
            wakeupSink: null,
            faultObserver: fault =>
            {
                faultQueue.Enqueue(fault);
                externalFaultObserver?.Invoke(fault);
            });

        TwoPhaseIntentBus? intentBus = null;
        try
        {
            intentBus = new TwoPhaseIntentBus(resolvedClock, factBus);
            var subsystem = AssembleCore(
                clock: resolvedClock,
                factBus: factBus,
                intentBus: intentBus,
                options: resolvedOptions,
                faultQueue: faultQueue);

            factBus.SetWakeupSink((evt, ct) => subsystem.WakeupArbiter.EvaluateAndRouteAsync(evt, ct));
            return subsystem;
        }
        catch
        {
            intentBus?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 通过自定义事实总线与意图总线工厂委托装配完整的事件内核子系统，自动闭合唤醒候选转发至 <see cref="IWakeupArbiter"/> 的双向回环。
    /// </summary>
    /// <remarks>
    /// 专门服务于装饰器模式总线（如外部审计日志包装总线）或自定义 <see cref="IFactEventBus"/> / <see cref="IIntentHookBus"/> 实现场景，
    /// 内部与 <see cref="CreateDefault"/> 共享同一套核心组件装配逻辑。
    /// </remarks>
    /// <param name="clock">可选模拟世界统一双时钟；若为 <see langword="null"/> 默认创建实时东八区 <see cref="SystemSimulationClock"/>。</param>
    /// <param name="factBusFactory">接收唤醒候选处理委托并返回 <see cref="IFactEventBus"/> 实例的工厂委托。</param>
    /// <param name="intentBusFactory">接收已创建的 <see cref="IFactEventBus"/> 并返回 <see cref="IIntentHookBus"/> 实例的工厂委托。</param>
    /// <param name="options">可选统一事件内核配置包；若为 <see langword="null"/> 则采用默认生产参数。</param>
    /// <returns>已完成全链路事件路由与唤醒门控闭环绑定的 <see cref="EventKernelSubsystem"/> 实例。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="factBusFactory"/> 或 <paramref name="intentBusFactory"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="InvalidOperationException">当工厂委托返回 <see langword="null"/> 实例时抛出。</exception>
    public static EventKernelSubsystem CreateWithBusFactories(
        ISimulationClock? clock,
        Func<Func<FactEvent, CancellationToken, ValueTask>, IFactEventBus> factBusFactory,
        Func<IFactEventBus, IIntentHookBus> intentBusFactory,
        EventKernelOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(factBusFactory);
        ArgumentNullException.ThrowIfNull(intentBusFactory);

        var resolvedClock = clock ?? new SystemSimulationClock();
        var resolvedOptions = options ?? new EventKernelOptions();
        resolvedOptions.Validate();

        IWakeupArbiter? wiredArbiter = null;
        var factBus = factBusFactory(async (evt, ct) =>
            {
                var arbiter = Volatile.Read(ref wiredArbiter);
                if (arbiter is not null)
                {
                    _ = await arbiter.EvaluateAndRouteAsync(evt, ct).ConfigureAwait(false);
                }
            })
            ?? throw new InvalidOperationException("factBusFactory 返回的 IFactEventBus 实例不能为 null。");

        var intentBus = intentBusFactory(factBus)
            ?? throw new InvalidOperationException("intentBusFactory 返回的 IIntentHookBus 实例不能为 null。");

        try
        {
            var subsystem = AssembleCore(
                clock: resolvedClock,
                factBus: factBus,
                intentBus: intentBus,
                options: resolvedOptions,
                faultQueue: new ConcurrentQueue<SubscriberFaultRecord>());

            Volatile.Write(ref wiredArbiter, subsystem.WakeupArbiter);
            if (factBus is BlindFactEventBus blindFactBus)
            {
                blindFactBus.SetWakeupSink((evt, ct) => subsystem.WakeupArbiter.EvaluateAndRouteAsync(evt, ct));
            }

            return subsystem;
        }
        catch
        {
            (intentBus as IDisposable)?.Dispose();
            (factBus as IDisposable)?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 获取自子系统启动以来由事实总线异常隔离沙箱捕获记录的全部插件订阅故障快照列表。
    /// </summary>
    /// <returns>按捕获时间先后顺序排列的只读 <see cref="SubscriberFaultRecord"/> 列表。</returns>
    public IReadOnlyList<SubscriberFaultRecord> GetRecordedFaults() => [.. _recordedFaults];

    /// <summary>
    /// 解绑唤醒出口并按依赖逆序幂等释放子系统内部实现了 <see cref="IDisposable"/> 的托管组件资源。
    /// </summary>
    /// <remarks>
    /// 逆序销毁链：<see cref="WorldTicker"/> -&gt; <see cref="CognitiveInbox"/> -&gt; <see cref="SpanManager"/> -&gt; <see cref="IntentBus"/> -&gt; <see cref="FactBus"/>。
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (FactBus is BlindFactEventBus blindBus)
        {
            blindBus.SetWakeupSink(null);
        }

        (WorldTicker as IDisposable)?.Dispose();
        (CognitiveInbox as IDisposable)?.Dispose();
        (SpanManager as IDisposable)?.Dispose();
        (IntentBus as IDisposable)?.Dispose();
        (FactBus as IDisposable)?.Dispose();
    }

    /// <summary>
    /// 单一真值核心组件装配方法：基于已就绪的时钟与双总线统一构建持续进程槽、紧迫度校准/监测、认知邮箱、唤醒仲裁与世界推进驱动器。
    /// </summary>
    private static EventKernelSubsystem AssembleCore(
        ISimulationClock clock,
        IFactEventBus factBus,
        IIntentHookBus intentBus,
        EventKernelOptions options,
        ConcurrentQueue<SubscriberFaultRecord> faultQueue)
    {
        SpanManager? spanManager = null;
        CognitiveInbox? inbox = null;
        WorldTickDriver? worldTicker = null;

        try
        {
            spanManager = new SpanManager(clock, factBus);
            var calibrator = new UrgencyCalibrator(options.NamespaceUrgencyWeights);
            var monitor = options.CustomUrgencyBands is not null
                ? new SchmittUrgencyMonitor(clock, calibrator, factBus, options.CustomUrgencyBands, options.Monitor.HysteresisMargin)
                : new SchmittUrgencyMonitor(clock, calibrator, factBus, options.Monitor);

            inbox = new CognitiveInbox(clock, spanManager, factBus, options.Inbox);
            var arbiter = new WakeupArbiter(spanManager, inbox);
            worldTicker = new WorldTickDriver(clock, factBus, spanManager);

            return new EventKernelSubsystem(
                clock: clock,
                factBus: factBus,
                intentBus: intentBus,
                spanManager: spanManager,
                urgencyCalibrator: calibrator,
                urgencyMonitor: monitor,
                wakeupArbiter: arbiter,
                cognitiveInbox: inbox,
                worldTicker: worldTicker,
                recordedFaults: faultQueue);
        }
        catch
        {
            worldTicker?.Dispose();
            inbox?.Dispose();
            spanManager?.Dispose();
            throw;
        }
    }
}
