// ============================================================================
// 模块分层：Layer 2D - 世界时间推进编排实现层 (Avls.Kernel.Events.Ticking)
// 文件职责：实现微内核模拟世界时间单步推进驱动器 (WorldTickDriver)，以单飞异步互斥门控
//           严格串行执行“手动时钟拨快 -> 广播 kernel.world.tick -> 推进活跃 Span”三步序列。
// 边界约束：1. 仅注入最小必要依赖 (ISimulationClock / IFactEventBus / ISpanManager)，
//              100% 保持业务语义失明；
//           2. 内置 SemaphoreSlim(1, 1) 单步门控锁，防止倍速压测或调试指令并发跳帧乱序；
//           3. 实现幂等 IDisposable，支持由顶层门面容器按逆序统一托管销毁。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;
using Avls.Kernel.Events.Routing;
using Avls.Kernel.Events.Spans;

namespace Avls.Kernel.Events.Ticking;

/// <summary>
/// 微内核模拟世界时间单步推进驱动器的默认线程安全实现。
/// </summary>
/// <remarks>
/// 将动态时间演进编排从 <see cref="Avls.Kernel.Events.EventKernelSubsystem"/> 组合根中解耦独立，
/// 后续 M2 里程碑扩展持久化闹钟扫描与停机缺口三级恢复（<c>GapRecoveryPolicy</c>）时可直接在本驱动器内聚演进。
/// </remarks>
public sealed class WorldTickDriver : IWorldTickDriver, IDisposable
{
    /// <summary>
    /// <see cref="KernelTopics.WorldTick"/> 全局脉冲事件载荷中记录本次推进模拟分钟数的标准键名（等价于 <see cref="KernelTopics.WorldTickDeltaMinutesPayloadKey"/>）。
    /// </summary>
    public const string DeltaMinutesPayloadKey = KernelTopics.WorldTickDeltaMinutesPayloadKey;

    /// <summary>
    /// 模拟世界统一时钟真值源，用于推进手动时钟及为全局脉冲事件打上精确世界时区时间戳。
    /// </summary>
    private readonly ISimulationClock _clock;

    /// <summary>
    /// 盲盒事实广播事件总线，用于向所有订阅了全局时间脉搏的插件分发 <see cref="KernelTopics.WorldTick"/>。
    /// </summary>
    private readonly IFactEventBus _factBus;

    /// <summary>
    /// 持续进程槽生命周期管理器，用于在后台插件算术演化完成后推进活跃进程进度并结算到期唤醒。
    /// </summary>
    private readonly ISpanManager _spanManager;

    /// <summary>
    /// 串行化单步世界时间推进的异步互斥门控（容量 1），杜绝并发跳帧引发时钟刻度与 Span 进度交错乱序。
    /// </summary>
    private readonly SemaphoreSlim _tickGate = new(1, 1);

    /// <summary>
    /// 保护累计推进模拟分钟数 <see cref="_totalAdvancedSimMinutes"/> 读写的轻量同步锁。
    /// </summary>
    private readonly object _statsLock = new();

    /// <summary>
    /// 累计已完成的非零世界脉冲推进次数（通过 <see cref="Interlocked"/> 原子递增）。
    /// </summary>
    private long _completedTickCount;

    /// <summary>
    /// 累计已向前推进的模拟世界总分钟数。
    /// </summary>
    private double _totalAdvancedSimMinutes;

    /// <summary>
    /// 实例销毁幂等原子标记（<c>0</c> 为存活，<c>1</c> 为已释放）。
    /// </summary>
    private int _disposed;

    /// <summary>
    /// 使用最小必要核心契约依赖初始化 <see cref="WorldTickDriver"/> 实例。
    /// </summary>
    /// <param name="clock">模拟世界统一时钟接口实例。</param>
    /// <param name="factBus">盲盒事实广播事件总线接口实例。</param>
    /// <param name="spanManager">持续进程槽生命周期管理器接口实例。</param>
    /// <exception cref="ArgumentNullException">当任一构造参数为 <see langword="null"/> 时抛出。</exception>
    public WorldTickDriver(
        ISimulationClock clock,
        IFactEventBus factBus,
        ISpanManager spanManager)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(factBus);
        ArgumentNullException.ThrowIfNull(spanManager);

        _clock = clock;
        _factBus = factBus;
        _spanManager = spanManager;
    }

    /// <inheritdoc />
    public long CompletedTickCount => Interlocked.Read(ref _completedTickCount);

    /// <inheritdoc />
    public double TotalAdvancedSimMinutes
    {
        get
        {
            lock (_statsLock)
            {
                return _totalAdvancedSimMinutes;
            }
        }
    }

    /// <inheritdoc />
    public async Task TickWorldAsync(double deltaMinutes = 1.0, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (double.IsNaN(deltaMinutes) || double.IsInfinity(deltaMinutes) || deltaMinutes < 0.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(deltaMinutes),
                deltaMinutes,
                "推进模拟世界的分钟步长 deltaMinutes 必须为有限非负实数。");
        }

        if (deltaMinutes == 0.0)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        await _tickGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            // 步骤 1：当绑定可控 ManualSimulationClock 时，先行拨快对齐模拟世界当前时刻
            if (_clock is ManualSimulationClock manualClock)
            {
                manualClock.Advance(TimeSpan.FromMinutes(deltaMinutes));
            }

            // 步骤 2：构建自定义只读黑盒载荷（全局脉冲事件仅携带模拟时间步长参数），广播静默级 kernel.world.tick
            var tickPayload = new Dictionary<string, object?>(1, StringComparer.Ordinal)
            {
                [DeltaMinutesPayloadKey] = deltaMinutes
            };

            var worldTickEvent = new FactEvent(
                source: NamespaceId.Kernel,
                topic: KernelTopics.WorldTick,
                simTime: _clock.Now,
                wakeupLevel: WakeupLevel.None,
                urgency: 0.0,
                isVisibleToAi: false,
                aiSummary: string.Empty,
                payload: tickPayload);

            await _factBus.PublishAsync(worldTickEvent, cancellationToken).ConfigureAwait(false);

            // 步骤 3：推进所有处于 Active 状态的持续进程槽，派发周期脉冲并结算自然完工软唤醒
            await _spanManager.AdvanceTimeAsync(deltaMinutes, cancellationToken).ConfigureAwait(false);

            Interlocked.Increment(ref _completedTickCount);
            lock (_statsLock)
            {
                _totalAdvancedSimMinutes += deltaMinutes;
            }
        }
        finally
        {
            _tickGate.Release();
        }
    }

    /// <summary>
    /// 幂等释放内部持有的单步推进异步门控信号量。
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _tickGate.Dispose();
        }
    }
}
