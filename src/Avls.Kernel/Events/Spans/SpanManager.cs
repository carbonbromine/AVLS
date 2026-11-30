// ============================================================================
// 模块分层：Layer 3 - 持续进程槽状态机与双轨中断控制实现层 (Avls.Kernel.Events.Spans)
// 文件职责：实现微内核托管跨时间持续进程（Span）的生命周期状态机引擎（SpanManager），
//           完整覆盖启动校验、同互斥组自动顶替（MutexSuperseded）、零漂移周期脉冲推进、
//           软中断挂起冻结（SuspendedSoft）与恢复、插件归属权鉴权优雅早退（PluginGraceful）、
//           通用保底强退（LlmAbrupt）及不可抗力硬抢占（HardPreempt）全链路状态跃迁与事件广播。
// 边界约束：
//   1. 语义失明红线：本文件严禁耦合任何具体生活业务词汇（金钱、健康、睡眠等），对插件传入的
//      OpaqueContext 盲盒字典与 ExitTag 字符串保持完全透明，仅做不可变冻结托管与生命周期回传。
//   2. 双层并发与防重入死锁红线：写路径使用 SemaphoreSlim(1, 1) 严格串行化所有异步状态变迁方法，
//      并配合 AsyncLocal 广播重入作用域避免事件订阅回调/唤醒仲裁回调触发同链路二次状态变迁时死锁；
//      读路径独立维护由轻量级同步 lock 保护的 Dictionary<string, SpanSnapshot> 内存快照字典，
//      确保 GetActiveSpan 与 GetAllActiveSpans 随时零异步等待、零阻塞读取最新一致快照。
//   3. 标准载荷红线：所有派发的 kernel.span.* 事实事件必须在 Payload 中携带键
//      SpanDefaults.LifecycleDetailPayloadKey 指向对应的 SpanLifecycleEventData 实例。
// ============================================================================

using System.Collections.Frozen;
using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;
using Avls.Kernel.Events.Routing;

namespace Avls.Kernel.Events.Spans;

/// <summary>
/// 微内核持续进程槽（Span）生命周期状态机与软硬双轨中断控制器的核心生产实现。
/// </summary>
/// <remarks>
/// <para>架构与并发机制说明：</para>
/// <list type="number">
///   <item><description><b>写路径异步串行门控</b>：所有改变槽位生命周期状态的异步方法均由容量为 <c>1</c> 的 <see cref="SemaphoreSlim"/> 严格串行化执行，确保并发请求下的状态跃迁与事件发布满足全序因果一致性；同时针对 <see cref="IFactEventBus.PublishAsync"/> 回调链内的同上下文重入操作提供作用域级内部信号量承接，彻底消除非可重入异步锁自死锁风险。</description></item>
///   <item><description><b>读路径零阻塞快照镜像</b>：内部独立维护受极轻量对象锁保护的 <c>Dictionary&lt;string, SpanSnapshot&gt;</c> 快照镜像表，每次槽位创建、推进、挂起、恢复或终结时原子同步镜像，使高频同步查询方法无需等待异步门控即可立即读取一致的不可变快照。</description></item>
///   <item><description><b>脉冲总量守恒与防浮点漂移</b>：基于已派发脉冲计数与累计已脉冲分钟数精确计算跨越的脉冲刻度点，并在到达 <see cref="SpanSnapshot.PlannedMinutes"/> 时先行补齐残余尾脉冲再触发完成事件，确保自然完成进程的全部脉冲增量之和严格等于计划总时长。</description></item>
///   <item><description><b>插件命名空间归属防越权</b>：<see cref="TerminateGracefullyAsync"/> 强制校验调用方 <see cref="NamespaceId"/> 与目标进程 <see cref="SpanSnapshot.Owner"/> 严格相等，杜绝任意插件伪造或冒名优雅结束其他插件托管进程的行为。</description></item>
/// </list>
/// </remarks>
public sealed class SpanManager : ISpanManager, IDisposable
{
    /// <summary>
    /// 默认模拟分钟数浮点比较基准容差上限，用于消除十进制小数（如 <c>0.1</c> 分钟步长）在 IEEE-754 双精度累加时的尾数舍入误差。
    /// 当脉冲周期或计划时长本身极小时，实际容差会按比例进一步自适应缩小（参见 <see cref="ComputeTimeEpsilon"/>）。
    /// </summary>
    private const double BaseTimeEpsilon = 1e-9;

    /// <summary>
    /// 模拟世界统一时钟真值源，只读引用，用于为新建持续进程及所有 <c>kernel.span.*</c> 生命周期事实事件打上世界时区时间戳。
    /// </summary>
    private readonly ISimulationClock _clock;

    /// <summary>
    /// 微内核盲盒事实广播事件总线，只读引用，负责向所有匹配订阅插件与唤醒仲裁管道异步投递生命周期事件。
    /// </summary>
    private readonly IFactEventBus _eventBus;

    /// <summary>
    /// 写路径顶层异步互斥信号量（初始与最大并发许可均为 <c>1</c>），用于串行化外部并发发起的所有异步状态变迁方法。
    /// </summary>
    private readonly SemaphoreSlim _stateGate = new(1, 1);

    /// <summary>
    /// 追踪当前异步执行上下文是否正处于 <see cref="PublishSpanEventAsync"/> 事件广播回调链内部的重入作用域槽；
    /// 仅在广播期间激活，防止订阅者或唤醒仲裁器在同一异步调用链中回调本管理器时与外层持有的 <see cref="_stateGate"/> 发生死锁。
    /// </summary>
    private readonly AsyncLocal<ReentrantPublishScope?> _reentrantPublishScope = new();

    /// <summary>
    /// 保护内存快照字典 <see cref="_activeSnapshots"/> 与内部可变槽位表 <see cref="_activeSlots"/> 原子同步读写的轻量级互斥对象锁；
    /// 临界区内严禁执行任何耗时 I/O 或异步等待，从而保障同步读取路径零阻塞。
    /// </summary>
    private readonly object _snapshotLock = new();

    /// <summary>
    /// 面向同步读路径公开语义的一致性只读快照镜像字典（键为规范化后的 <c>MutexGroup</c> 名称，值为当前最新不可变 <see cref="SpanSnapshot"/>）。
    /// 取值不变式：字典内仅包含处于 <see cref="SpanStatus.Active"/> 或 <see cref="SpanStatus.SuspendedSoft"/> 状态的未终结槽位，
    /// 其键集合与 <see cref="_activeSlots"/> 始终保持严格一一对应。所有读写均须持有 <see cref="_snapshotLock"/>。
    /// </summary>
    private readonly Dictionary<string, SpanSnapshot> _activeSnapshots = new(StringComparer.Ordinal);

    /// <summary>
    /// 面向写路径维护的内部可变运行时槽位字典（键为规范化后的 <c>MutexGroup</c> 名称，值为携带脉冲累加器的 <see cref="MutableSpanSlot"/>）。
    /// 取值不变式：同一互斥组在同一时刻最多仅存在一个活跃或软挂起槽位；一旦进入 <see cref="SpanStatus.Completed"/> 或
    /// <see cref="SpanStatus.Interrupted"/> 终态，必须立即在 <see cref="_snapshotLock"/> 内与 <see cref="_activeSnapshots"/> 同步移除。
    /// </summary>
    private readonly Dictionary<string, MutableSpanSlot> _activeSlots = new(StringComparer.Ordinal);

    /// <summary>
    /// 单调递增的槽位分配序号（仅在 <see cref="_snapshotLock"/> 内递增），用于在多互斥组并存时提供完全确定性的推进、遍历与抢占清算顺序。
    /// </summary>
    private long _nextSlotSequence;

    /// <summary>
    /// 实例生命周期释放标志位（<c>0</c> 表示未释放可用，<c>1</c> 表示已执行 <see cref="Dispose"/> 销毁），通过原子指令读写以保证多线程安全释放。
    /// </summary>
    private int _disposed;

    /// <summary>
    /// 使用指定的模拟世界时钟与事实事件总线初始化 <see cref="SpanManager"/> 实例。
    /// </summary>
    /// <remarks>
    /// 构造过程仅绑定基础设施依赖并初始化空的内存槽位字典与容量为 <c>1</c> 的异步门控信号量，不产生任何外部副作用。
    /// </remarks>
    /// <param name="clock">提供模拟世界当前时间戳的统一时钟实例，不可为 <see langword="null"/>。</param>
    /// <param name="eventBus">承载 <c>kernel.span.*</c> 生命周期广播的盲盒事实事件总线，不可为 <see langword="null"/>。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="clock"/> 或 <paramref name="eventBus"/> 为 <see langword="null"/> 时抛出。</exception>
    public SpanManager(ISimulationClock clock, IFactEventBus eventBus)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(eventBus);

        _clock = clock;
        _eventBus = eventBus;
    }

    /// <summary>
    /// 零阻塞同步读取指定互斥槽组上当前处于运行中（<see cref="SpanStatus.Active"/>）或软中断挂起中（<see cref="SpanStatus.SuspendedSoft"/>）的持续进程快照。
    /// </summary>
    /// <remarks>
    /// 分步机制：
    /// <list type="number">
    ///   <item><description>若传入的 <paramref name="mutexGroup"/> 为空或全空白字符串，直接返回 <see langword="null"/>；</description></item>
    ///   <item><description>去除首尾空白后，在轻量级 <see cref="_snapshotLock"/> 保护下直接查询 <see cref="_activeSnapshots"/> 内存字典，完全无需等待写路径异步信号量。</description></item>
    /// </list>
    /// </remarks>
    /// <param name="mutexGroup">要查询的互斥槽组名称，默认为主槽 <see cref="SpanDefaults.PrimaryMutexGroup"/>。</param>
    /// <returns>若该互斥槽存在未终结进程则返回其最新不可变 <see cref="SpanSnapshot"/>；若槽位空闲则返回 <see langword="null"/>。</returns>
    public SpanSnapshot? GetActiveSpan(string mutexGroup = SpanDefaults.PrimaryMutexGroup)
    {
        if (string.IsNullOrWhiteSpace(mutexGroup))
        {
            return null;
        }

        var normalizedGroup = mutexGroup.Trim();
        lock (_snapshotLock)
        {
            return _activeSnapshots.TryGetValue(normalizedGroup, out var snapshot)
                ? snapshot
                : null;
        }
    }

    /// <summary>
    /// 零阻塞同步获取当前所有互斥槽组中尚未终结（处于 <see cref="SpanStatus.Active"/> 或 <see cref="SpanStatus.SuspendedSoft"/>）的全部持续进程快照列表。
    /// </summary>
    /// <remarks>
    /// 分步机制：在轻量级 <see cref="_snapshotLock"/> 保护下直接读取 <see cref="_activeSnapshots"/> 内存快照字典；
    /// 当无活跃槽位时直接返回空数组零分配，存在多个槽位时按启动模拟时间与互斥组名称确定性排序后拷贝为只读数组返回。
    /// </remarks>
    /// <returns>包含所有当前活跃或挂起持续进程不可变快照的只读列表。</returns>
    public IReadOnlyList<SpanSnapshot> GetAllActiveSpans()
    {
        lock (_snapshotLock)
        {
            if (_activeSnapshots.Count == 0)
            {
                return [];
            }

            return _activeSnapshots.Values
                .OrderBy(static s => s.StartedSimAt)
                .ThenBy(static s => s.MutexGroup, StringComparer.Ordinal)
                .ToArray();
        }
    }

    /// <summary>
    /// 校验启动请求并在目标互斥槽上开启一段新的持续进程；若同互斥组已存在活跃或软挂起的旧进程，则自动先行以互斥顶替模式终结旧进程并广播中断结算事件。
    /// </summary>
    /// <remarks>
    /// 分步执行语义：
    /// <list type="number">
    ///   <item><description>校验实例未释放，并严格验证 <paramref name="request"/> 的 <c>Owner</c> 有效非空、<c>MutexGroup</c> / <c>SpanType</c> / <c>DisplayTitle</c> 非空白，且 <c>PlannedMinutes &gt; 0</c>、<c>PulseIntervalMinutes &gt; 0</c>；</description></item>
    ///   <item><description>获取异步状态串行锁；检查目标 <c>MutexGroup</c> 是否已有 <see cref="SpanStatus.Active"/> 或 <see cref="SpanStatus.SuspendedSoft"/> 旧进程；</description></item>
    ///   <item><description>若存在旧进程，先在锁内将其从活跃槽字典与快照字典移除、置为 <see cref="SpanStatus.Interrupted"/>，构造携带 <see cref="InterruptMode.MutexSuperseded"/> 的生命周期详情并发布 <see cref="KernelTopics.SpanInterrupted"/> 事件；</description></item>
    ///   <item><description>随后在锁内创建处于 <see cref="SpanStatus.Active"/> 状态的新进程槽并写入快照镜像字典，发布 <see cref="KernelTopics.SpanStarted"/> 事件并返回初始快照。</description></item>
    /// </list>
    /// </remarks>
    /// <param name="request">封装所属命名空间、进程类别、计划时长、脉冲周期、屏障分值及盲盒上下文的启动请求对象。</param>
    /// <param name="causationEventId">可选引发本次进程启动的上游因果事件 ID，将透传至顶替中断事件与新进程启动事件的 <see cref="FactEvent.CausationId"/>。</param>
    /// <param name="cancellationToken">用于取消锁等待或异步事件广播的取消令牌。</param>
    /// <returns>新建完成且处于 <see cref="SpanStatus.Active"/> 状态的不可变进程快照。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="request"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">当 <see cref="SpanStartRequest.Owner"/> 无效，或 <see cref="SpanStartRequest.MutexGroup"/>、<see cref="SpanStartRequest.SpanType"/>、<see cref="SpanStartRequest.DisplayTitle"/> 为空白时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当 <see cref="SpanStartRequest.PlannedMinutes"/> 或 <see cref="SpanStartRequest.PulseIntervalMinutes"/> 非有限正数，或唤醒屏障/完成紧迫度为非有限浮点数时抛出。</exception>
    /// <exception cref="ObjectDisposedException">当管理器实例已释放时抛出。</exception>
    public async Task<SpanSnapshot> StartSpanAsync(
        SpanStartRequest request,
        string? causationEventId = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ValidateStartRequest(request);

        var spanType = request.SpanType.Trim();
        var displayTitle = request.DisplayTitle.Trim();
        var mutexGroup = request.MutexGroup.Trim();
        var wakeupBarrier = Math.Clamp(request.WakeupBarrier, 0.0, 1.0);
        var completionUrgency = Math.Clamp(request.CompletionWakeupUrgency, 0.0, 1.0);

        var semanticTags = request.SemanticTags is null
            ? FrozenSet<string>.Empty
            : request.SemanticTags
                .Where(static tag => !string.IsNullOrWhiteSpace(tag))
                .Select(static tag => tag.Trim())
                .ToFrozenSet(StringComparer.Ordinal);

        var opaqueContext = request.OpaqueContext is null || request.OpaqueContext.Count == 0
            ? FrozenDictionary<string, object?>.Empty
            : request.OpaqueContext.ToFrozenDictionary(StringComparer.Ordinal);

        var acquiredGate = await WaitStateGateAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            // 第一步：若目标互斥槽已有 Active 或 SuspendedSoft 旧进程，先在锁内终结旧槽并立即发布 MutexSuperseded 中断事件
            FactEvent? supersededEvent = null;
            lock (_snapshotLock)
            {
                if (_activeSlots.Remove(mutexGroup, out var existingSlot))
                {
                    _activeSnapshots.Remove(mutexGroup);
                    existingSlot.Status = SpanStatus.Interrupted;
                    var interruptedSnapshot = existingSlot.RefreshSnapshot();

                    var supersededBy = $"{request.Owner}.{spanType}";
                    var supersededReason = $"被新持续进程 {supersededBy} 自动顶替";

                    supersededEvent = CreateLifecycleFactEvent(
                        topic: KernelTopics.SpanInterrupted,
                        simTime: _clock.Now,
                        snapshot: interruptedSnapshot,
                        detail: new SpanLifecycleEventData(
                            Span: interruptedSnapshot,
                            DeltaMinutes: 0.0,
                            InterruptMode: InterruptMode.MutexSuperseded,
                            ExitTag: string.Empty,
                            Reason: supersededReason,
                            SupersededBy: supersededBy),
                        wakeupLevel: WakeupLevel.None,
                        urgency: 0.0,
                        isVisibleToAi: true,
                        aiSummary: BuildInterruptedAiSummary(interruptedSnapshot, InterruptMode.MutexSuperseded, supersededReason),
                        causationId: causationEventId);
                }
            }

            if (supersededEvent is not null)
            {
                await PublishSpanEventAsync(supersededEvent, cancellationToken).ConfigureAwait(false);
            }

            // 第二步：创建新进程槽（初始状态为 Active），同步写入快照镜像字典并发布 SpanStarted 事件
            SpanSnapshot newSnapshot;
            FactEvent startedEvent;
            lock (_snapshotLock)
            {
                // 防御极端重入：若上述旧进程中断事件订阅回调内已抢先向同互斥组写入了其他进程，此处同样确保槽位表与快照表一致覆盖
                var now = _clock.Now;
                var newSlot = new MutableSpanSlot(
                    sequence: ++_nextSlotSequence,
                    spanId: Guid.NewGuid().ToString("N"),
                    owner: request.Owner,
                    spanType: spanType,
                    displayTitle: displayTitle,
                    mutexGroup: mutexGroup,
                    startedSimAt: now,
                    plannedEndSimAt: now.AddMinutes(request.PlannedMinutes),
                    plannedMinutes: request.PlannedMinutes,
                    pulseIntervalMinutes: request.PulseIntervalMinutes,
                    wakeupBarrier: wakeupBarrier,
                    completionWakeupUrgency: completionUrgency,
                    semanticTags: semanticTags,
                    opaqueContext: opaqueContext);

                _activeSlots[mutexGroup] = newSlot;
                newSnapshot = newSlot.CurrentSnapshot;
                _activeSnapshots[mutexGroup] = newSnapshot;

                var startedSummary = FormattableString.Invariant(
                    $"开始持续活动「{newSnapshot.DisplayTitle}」（计划历时 {newSnapshot.PlannedMinutes:F1} 分钟）。");

                startedEvent = CreateLifecycleFactEvent(
                    topic: KernelTopics.SpanStarted,
                    simTime: now,
                    snapshot: newSnapshot,
                    detail: new SpanLifecycleEventData(Span: newSnapshot),
                    wakeupLevel: WakeupLevel.None,
                    urgency: 0.0,
                    isVisibleToAi: true,
                    aiSummary: startedSummary,
                    causationId: causationEventId);
            }

            await PublishSpanEventAsync(startedEvent, cancellationToken).ConfigureAwait(false);
            return newSnapshot;
        }
        finally
        {
            acquiredGate.Release();
        }
    }

    /// <summary>
    /// 随模拟时钟向前推进所有处于 <see cref="SpanStatus.Active"/> 状态的持续进程，按脉冲周期派发增量脉冲并在到达计划总时长时完成收尾唤醒。
    /// </summary>
    /// <remarks>
    /// 分步执行语义：
    /// <list type="number">
    ///   <item><description>校验 <paramref name="deltaMinutes"/> 为非负有限实数；若等于 <c>0</c> 则无副作用直接返回；</description></item>
    ///   <item><description>在异步串行门控内按槽位创建序号筛选当前处于 <see cref="SpanStatus.Active"/> 的进程（处于 <see cref="SpanStatus.SuspendedSoft"/> 冻结态的进程严格跳过，不累加任何有效执行时长）；</description></item>
    ///   <item><description>利用槽位内部累计器精确计算本次推进跨越了多少个 <see cref="SpanSnapshot.PulseIntervalMinutes"/> 刻度点：对完成前跨越的每个脉冲点，按实际跨越增量发布 <see cref="KernelTopics.SpanPulse"/>（<see cref="WakeupLevel.None"/>，继承进程的 <c>SemanticTags</c>）；</description></item>
    ///   <item><description>当累计时长达到 <see cref="SpanSnapshot.PlannedMinutes"/> 时，严格钳制 <c>ElapsedMinutes = PlannedMinutes</c>，按实际剩余未脉冲时长先补发最后一次 <see cref="KernelTopics.SpanPulse"/>（若有剩余正向增量），随后从活跃槽字典与快照字典移除槽位、将状态置为 <see cref="SpanStatus.Completed"/>，并发布 <see cref="KernelTopics.SpanCompleted"/> 软唤醒事件。</description></item>
    /// </list>
    /// </remarks>
    /// <param name="deltaMinutes">本次向前推进的模拟分钟数（必须大于或等于 <c>0.0</c>）。</param>
    /// <param name="cancellationToken">用于取消锁等待或异步事件广播的取消令牌。</param>
    /// <returns>表示异步时钟推进与脉冲/完成事件派发流程的任务句柄。</returns>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="deltaMinutes"/> 小于 <c>0</c>、为 <see cref="double.NaN"/> 或无穷大时抛出。</exception>
    /// <exception cref="ObjectDisposedException">当管理器实例已释放时抛出。</exception>
    public async Task AdvanceTimeAsync(double deltaMinutes, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (deltaMinutes < 0.0 || double.IsNaN(deltaMinutes) || double.IsInfinity(deltaMinutes))
        {
            throw new ArgumentOutOfRangeException(
                nameof(deltaMinutes),
                deltaMinutes,
                "推进模拟时长 deltaMinutes 必须为大于或等于 0 的有限实数。");
        }

        if (deltaMinutes == 0.0)
        {
            return;
        }

        var acquiredGate = await WaitStateGateAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            MutableSpanSlot[] activeCandidates;
            lock (_snapshotLock)
            {
                if (_activeSlots.Count == 0)
                {
                    return;
                }

                // 仅提取当前处于 Active 状态的进程按创建顺序推进，SuspendedSoft 冻结态进程严禁累加时长
                activeCandidates = _activeSlots.Values
                    .Where(static slot => slot.Status == SpanStatus.Active)
                    .OrderBy(static slot => slot.Sequence)
                    .ToArray();
            }

            foreach (var slot in activeCandidates)
            {
                await AdvanceSingleActiveSlotAsync(slot, deltaMinutes, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            acquiredGate.Release();
        }
    }

    /// <summary>
    /// 将指定互斥槽上正在运行的 <see cref="SpanStatus.Active"/> 持续进程临时冻结为 <see cref="SpanStatus.SuspendedSoft"/> 待裁决状态。
    /// </summary>
    /// <remarks>
    /// 分步执行语义：
    /// <list type="number">
    ///   <item><description>校验参数非空后进入异步串行锁，查找目标互斥槽上的当前进程；</description></item>
    ///   <item><description>若存在 <see cref="SpanStatus.Active"/> 进程，将其状态切换为 <see cref="SpanStatus.SuspendedSoft"/>、同步更新快照镜像字典，并发布 <see cref="KernelTopics.SpanSuspended"/>（<see cref="WakeupLevel.None"/>，<c>CausationId</c> 指向 <paramref name="triggeringEvent"/> 的 <c>EventId</c>）；</description></item>
    ///   <item><description>若该槽位已处于 <see cref="SpanStatus.SuspendedSoft"/>，则保持幂等直接返回当前快照；若槽位空闲则返回 <see langword="null"/>。</description></item>
    /// </list>
    /// </remarks>
    /// <param name="mutexGroup">要冻结的目标互斥槽组名称。</param>
    /// <param name="triggeringEvent">越过唤醒屏障并引发本次挂起裁决的外部软唤醒事实事件。</param>
    /// <param name="cancellationToken">用于取消锁等待或异步事件广播的取消令牌。</param>
    /// <returns>处于 <see cref="SpanStatus.SuspendedSoft"/> 状态的进程快照；若目标互斥槽无未终结进程则返回 <see langword="null"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="mutexGroup"/> 或 <paramref name="triggeringEvent"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ObjectDisposedException">当管理器实例已释放时抛出。</exception>
    public async Task<SpanSnapshot?> SuspendForDecisionAsync(
        string mutexGroup,
        FactEvent triggeringEvent,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(mutexGroup);
        ArgumentNullException.ThrowIfNull(triggeringEvent);

        if (string.IsNullOrWhiteSpace(mutexGroup))
        {
            return null;
        }

        var normalizedGroup = mutexGroup.Trim();
        var acquiredGate = await WaitStateGateAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            SpanSnapshot? resultSnapshot = null;
            FactEvent? suspendedEvent = null;

            lock (_snapshotLock)
            {
                if (_activeSlots.TryGetValue(normalizedGroup, out var slot))
                {
                    if (slot.Status == SpanStatus.Active)
                    {
                        slot.Status = SpanStatus.SuspendedSoft;
                        resultSnapshot = slot.RefreshSnapshot();
                        _activeSnapshots[normalizedGroup] = resultSnapshot;

                        suspendedEvent = CreateLifecycleFactEvent(
                            topic: KernelTopics.SpanSuspended,
                            simTime: _clock.Now,
                            snapshot: resultSnapshot,
                            detail: new SpanLifecycleEventData(
                                Span: resultSnapshot,
                                Reason: triggeringEvent.AiSummary),
                            wakeupLevel: WakeupLevel.None,
                            urgency: 0.0,
                            isVisibleToAi: false,
                            aiSummary: string.Empty,
                            causationId: triggeringEvent.EventId);
                    }
                    else if (slot.Status == SpanStatus.SuspendedSoft)
                    {
                        resultSnapshot = slot.CurrentSnapshot;
                    }
                }
            }

            if (suspendedEvent is not null)
            {
                await PublishSpanEventAsync(suspendedEvent, cancellationToken).ConfigureAwait(false);
            }

            return resultSnapshot;
        }
        finally
        {
            acquiredGate.Release();
        }
    }

    /// <summary>
    /// 将指定互斥槽上处于 <see cref="SpanStatus.SuspendedSoft"/> 软挂起态的持续进程恢复为 <see cref="SpanStatus.Active"/> 继续计时。
    /// </summary>
    /// <remarks>
    /// 分步执行语义：进入异步串行锁后检查目标互斥槽；仅当槽位存在且状态严格为 <see cref="SpanStatus.SuspendedSoft"/> 时，
    /// 将其状态恢复为 <see cref="SpanStatus.Active"/>、同步刷新快照镜像字典，并发布 <see cref="KernelTopics.SpanResumed"/>（<see cref="WakeupLevel.None"/>）；
    /// 若槽位空闲或原本已处于 <see cref="SpanStatus.Active"/> 状态，则无操作直接返回 <see langword="null"/>。
    /// </remarks>
    /// <param name="mutexGroup">要恢复的目标互斥槽组名称，默认为主槽 <see cref="SpanDefaults.PrimaryMutexGroup"/>。</param>
    /// <param name="note">可选恢复说明备注，将写入生命周期详情的 <see cref="SpanLifecycleEventData.Reason"/> 字段。</param>
    /// <param name="cancellationToken">用于取消锁等待或异步事件广播的取消令牌。</param>
    /// <returns>恢复至 <see cref="SpanStatus.Active"/> 后的最新进程快照；若目标槽不处于挂起态则返回 <see langword="null"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="mutexGroup"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ObjectDisposedException">当管理器实例已释放时抛出。</exception>
    public async Task<SpanSnapshot?> ResumeSpanAsync(
        string mutexGroup = SpanDefaults.PrimaryMutexGroup,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(mutexGroup);

        if (string.IsNullOrWhiteSpace(mutexGroup))
        {
            return null;
        }

        var normalizedGroup = mutexGroup.Trim();
        var safeNote = note ?? string.Empty;

        var acquiredGate = await WaitStateGateAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            SpanSnapshot? resumedSnapshot = null;
            FactEvent? resumedEvent = null;

            lock (_snapshotLock)
            {
                if (_activeSlots.TryGetValue(normalizedGroup, out var slot) &&
                    slot.Status == SpanStatus.SuspendedSoft)
                {
                    slot.Status = SpanStatus.Active;
                    resumedSnapshot = slot.RefreshSnapshot();
                    _activeSnapshots[normalizedGroup] = resumedSnapshot;

                    resumedEvent = CreateLifecycleFactEvent(
                        topic: KernelTopics.SpanResumed,
                        simTime: _clock.Now,
                        snapshot: resumedSnapshot,
                        detail: new SpanLifecycleEventData(
                            Span: resumedSnapshot,
                            Reason: safeNote),
                        wakeupLevel: WakeupLevel.None,
                        urgency: 0.0,
                        isVisibleToAi: false,
                        aiSummary: string.Empty,
                        causationId: resumedSnapshot.SpanId);
                }
            }

            if (resumedEvent is not null)
            {
                await PublishSpanEventAsync(resumedEvent, cancellationToken).ConfigureAwait(false);
            }

            return resumedSnapshot;
        }
        finally
        {
            acquiredGate.Release();
        }
    }

    /// <summary>
    /// 供所属业务插件通过专属语义工具优雅提前终结自身持续进程，强制执行命名空间所有权鉴权。
    /// </summary>
    /// <remarks>
    /// 分步执行语义：
    /// <list type="number">
    ///   <item><description>进入异步串行锁后，按 <paramref name="spanId"/> 在当前所有活跃或软挂起槽位中精确检索目标进程；若未找到则返回 <see langword="null"/>；</description></item>
    ///   <item><description>若找到目标进程但 <c>span.Owner != callerNamespace</c>，立即在不破坏原槽位状态的前提下抛出 <see cref="UnauthorizedAccessException"/>，严防跨插件越权冒名结束他人进程；</description></item>
    ///   <item><description>鉴权通过后，原子移除活跃槽与快照镜像、将状态置为 <see cref="SpanStatus.Interrupted"/>，并携带 <see cref="InterruptMode.PluginGraceful"/>、<paramref name="exitTag"/> 与 <paramref name="reason"/> 发布 <see cref="KernelTopics.SpanInterrupted"/> 事件。</description></item>
    /// </list>
    /// </remarks>
    /// <param name="callerNamespace">发起优雅结束调用的业务插件命名空间标识（必须严格等于目标进程的 <see cref="SpanSnapshot.Owner"/>）。</param>
    /// <param name="spanId">待终结的目标持续进程全局唯一 ID。</param>
    /// <param name="exitTag">插件自定义的语义退出子标签（如 <c>"sick_leave"</c>），将原样封装进结算载荷回传插件。</param>
    /// <param name="reason">本次优雅提前结束的原因说明文本。</param>
    /// <param name="cancellationToken">用于取消锁等待或异步事件广播的取消令牌。</param>
    /// <returns>终结后处于 <see cref="SpanStatus.Interrupted"/> 状态的进程快照；若指定 <paramref name="spanId"/> 不在当前未终结槽位中则返回 <see langword="null"/>。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="callerNamespace"/> 未有效初始化时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当找到目标进程但 <paramref name="callerNamespace"/> 不等于该进程的 <see cref="SpanSnapshot.Owner"/> 时抛出。</exception>
    /// <exception cref="ObjectDisposedException">当管理器实例已释放时抛出。</exception>
    public async Task<SpanSnapshot?> TerminateGracefullyAsync(
        NamespaceId callerNamespace,
        string spanId,
        string exitTag,
        string reason,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (!callerNamespace.IsValid)
        {
            throw new ArgumentException("调用方命名空间 callerNamespace 未有效初始化。", nameof(callerNamespace));
        }

        if (string.IsNullOrWhiteSpace(spanId))
        {
            return null;
        }

        var trimmedSpanId = spanId.Trim();
        var safeExitTag = exitTag?.Trim() ?? string.Empty;
        var safeReason = reason ?? string.Empty;

        var acquiredGate = await WaitStateGateAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            SpanSnapshot? terminatedSnapshot = null;
            FactEvent? interruptedEvent = null;

            lock (_snapshotLock)
            {
                MutableSpanSlot? matchedSlot = null;
                foreach (var candidate in _activeSlots.Values)
                {
                    if (string.Equals(candidate.SpanId, trimmedSpanId, StringComparison.Ordinal))
                    {
                        matchedSlot = candidate;
                        break;
                    }
                }

                if (matchedSlot is not null)
                {
                    if (matchedSlot.Owner != callerNamespace)
                    {
                        throw new UnauthorizedAccessException(
                            $"命名空间越权拒绝：调用方 '{callerNamespace}' 无权优雅终结归属于 '{matchedSlot.Owner}' 的持续进程 '{matchedSlot.SpanId}'。");
                    }

                    _activeSlots.Remove(matchedSlot.MutexGroup);
                    _activeSnapshots.Remove(matchedSlot.MutexGroup);
                    matchedSlot.Status = SpanStatus.Interrupted;
                    terminatedSnapshot = matchedSlot.RefreshSnapshot();

                    interruptedEvent = CreateLifecycleFactEvent(
                        topic: KernelTopics.SpanInterrupted,
                        simTime: _clock.Now,
                        snapshot: terminatedSnapshot,
                        detail: new SpanLifecycleEventData(
                            Span: terminatedSnapshot,
                            DeltaMinutes: 0.0,
                            InterruptMode: InterruptMode.PluginGraceful,
                            ExitTag: safeExitTag,
                            Reason: safeReason,
                            SupersededBy: null),
                        wakeupLevel: WakeupLevel.None,
                        urgency: 0.0,
                        isVisibleToAi: true,
                        aiSummary: BuildInterruptedAiSummary(terminatedSnapshot, InterruptMode.PluginGraceful, safeReason),
                        causationId: terminatedSnapshot.SpanId);
                }
            }

            if (interruptedEvent is not null)
            {
                await PublishSpanEventAsync(interruptedEvent, cancellationToken).ConfigureAwait(false);
            }

            return terminatedSnapshot;
        }
        finally
        {
            acquiredGate.Release();
        }
    }

    /// <summary>
    /// 供内核通用保底原语（<c>kernel__interrupt_span</c>）调用，直接强行中断目标互斥槽上的活跃或挂起进程。
    /// </summary>
    /// <remarks>
    /// 分步执行语义：在异步串行锁内移除指定互斥槽中的未终结槽位及对应快照镜像，将进程状态置为 <see cref="SpanStatus.Interrupted"/>，
    /// 并以 <see cref="InterruptMode.LlmAbrupt"/> 模式发布对 AI 可见的 <see cref="KernelTopics.SpanInterrupted"/> 结算事件；若槽位原本空闲则返回 <see langword="null"/>。
    /// </remarks>
    /// <param name="mutexGroup">要强行打断的目标互斥槽组名称，默认为主槽 <see cref="SpanDefaults.PrimaryMutexGroup"/>。</param>
    /// <param name="reason">LLM 给出的强行中断原因说明。</param>
    /// <param name="causationEventId">可选触发本次中断决策的上游因果事件 ID。</param>
    /// <param name="cancellationToken">用于取消锁等待或异步事件广播的取消令牌。</param>
    /// <returns>终结后处于 <see cref="SpanStatus.Interrupted"/> 状态的进程快照；若目标互斥槽空闲则返回 <see langword="null"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="mutexGroup"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ObjectDisposedException">当管理器实例已释放时抛出。</exception>
    public async Task<SpanSnapshot?> InterruptAbruptlyAsync(
        string mutexGroup = SpanDefaults.PrimaryMutexGroup,
        string reason = "",
        string? causationEventId = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(mutexGroup);

        if (string.IsNullOrWhiteSpace(mutexGroup))
        {
            return null;
        }

        var normalizedGroup = mutexGroup.Trim();
        var safeReason = reason ?? string.Empty;

        var acquiredGate = await WaitStateGateAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            SpanSnapshot? interruptedSnapshot = null;
            FactEvent? interruptedEvent = null;

            lock (_snapshotLock)
            {
                if (_activeSlots.Remove(normalizedGroup, out var slot))
                {
                    _activeSnapshots.Remove(normalizedGroup);
                    slot.Status = SpanStatus.Interrupted;
                    interruptedSnapshot = slot.RefreshSnapshot();

                    interruptedEvent = CreateLifecycleFactEvent(
                        topic: KernelTopics.SpanInterrupted,
                        simTime: _clock.Now,
                        snapshot: interruptedSnapshot,
                        detail: new SpanLifecycleEventData(
                            Span: interruptedSnapshot,
                            DeltaMinutes: 0.0,
                            InterruptMode: InterruptMode.LlmAbrupt,
                            ExitTag: string.Empty,
                            Reason: safeReason,
                            SupersededBy: null),
                        wakeupLevel: WakeupLevel.None,
                        urgency: 0.0,
                        isVisibleToAi: true,
                        aiSummary: BuildInterruptedAiSummary(interruptedSnapshot, InterruptMode.LlmAbrupt, safeReason),
                        causationId: causationEventId);
                }
            }

            if (interruptedEvent is not null)
            {
                await PublishSpanEventAsync(interruptedEvent, cancellationToken).ConfigureAwait(false);
            }

            return interruptedSnapshot;
        }
        finally
        {
            acquiredGate.Release();
        }
    }

    /// <summary>
    /// 响应不可抗力硬抢占事件（<see cref="WakeupLevel.HardPreempt"/>），无需等待 LLM 裁决即刻强制终结目标互斥组或全部互斥组上的未终结进程。
    /// </summary>
    /// <remarks>
    /// 分步执行语义：
    /// <list type="number">
    ///   <item><description>校验 <paramref name="hardPreemptEvent"/> 非空后进入异步串行锁；</description></item>
    ///   <item><description>若 <paramref name="targetMutexGroup"/> 为 <see langword="null"/>，按槽位创建序号一次性摘除全部当前活跃/挂起槽位并清空 <see cref="_activeSnapshots"/>；否则仅摘除指定互斥组槽位；</description></item>
    ///   <item><description>将被抢占进程统一置为 <see cref="SpanStatus.Interrupted"/>，构建携带 <see cref="InterruptMode.HardPreempt"/>、<c>Reason = hardPreemptEvent.AiSummary</c>、<c>CausationId = hardPreemptEvent.EventId</c> 的 <see cref="KernelTopics.SpanInterrupted"/> 事件并依次广播，最终返回所有被抢占终结的快照列表。</description></item>
    /// </list>
    /// </remarks>
    /// <param name="hardPreemptEvent">触发本次强制清场抢占的不可抗力事实事件信封。</param>
    /// <param name="targetMutexGroup">指定要强制抢占的互斥槽组名称；若传入 <see langword="null"/> 则针对所有当前活跃或挂起互斥组执行全场抢占。</param>
    /// <param name="cancellationToken">用于取消锁等待或异步事件广播的取消令牌。</param>
    /// <returns>本次被强制终结并置为 <see cref="SpanStatus.Interrupted"/> 的全部进程快照只读列表（若无受影响槽位则返回空集合）。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="hardPreemptEvent"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ObjectDisposedException">当管理器实例已释放时抛出。</exception>
    public async Task<IReadOnlyList<SpanSnapshot>> PreemptHardAsync(
        FactEvent hardPreemptEvent,
        string? targetMutexGroup = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(hardPreemptEvent);

        var acquiredGate = await WaitStateGateAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            List<SpanSnapshot>? preemptedSnapshots = null;
            List<FactEvent>? interruptedEvents = null;

            lock (_snapshotLock)
            {
                var now = _clock.Now;
                if (targetMutexGroup is null)
                {
                    if (_activeSlots.Count > 0)
                    {
                        var orderedSlots = _activeSlots.Values
                            .OrderBy(static slot => slot.Sequence)
                            .ToArray();

                        _activeSlots.Clear();
                        _activeSnapshots.Clear();

                        preemptedSnapshots = new List<SpanSnapshot>(orderedSlots.Length);
                        interruptedEvents = new List<FactEvent>(orderedSlots.Length);

                        foreach (var slot in orderedSlots)
                        {
                            BuildHardPreemptOutcomeLocked(slot, hardPreemptEvent, now, preemptedSnapshots, interruptedEvents);
                        }
                    }
                }
                else if (!string.IsNullOrWhiteSpace(targetMutexGroup))
                {
                    var normalizedGroup = targetMutexGroup.Trim();
                    if (_activeSlots.Remove(normalizedGroup, out var slot))
                    {
                        _activeSnapshots.Remove(normalizedGroup);
                        preemptedSnapshots = new List<SpanSnapshot>(1);
                        interruptedEvents = new List<FactEvent>(1);
                        BuildHardPreemptOutcomeLocked(slot, hardPreemptEvent, now, preemptedSnapshots, interruptedEvents);
                    }
                }
            }

            if (interruptedEvents is not null)
            {
                foreach (var evt in interruptedEvents)
                {
                    await PublishSpanEventAsync(evt, cancellationToken).ConfigureAwait(false);
                }
            }

            return preemptedSnapshots is null ? [] : preemptedSnapshots;
        }
        finally
        {
            acquiredGate.Release();
        }
    }

    /// <summary>
    /// 幂等释放当前管理器内部持有的异步状态串行化信号量资源。
    /// </summary>
    /// <remarks>
    /// 通过原子交换标记确保多次并发调用 <see cref="Dispose"/> 时仅执行一次底层 <see cref="SemaphoreSlim.Dispose()"/>；
    /// 释放后所有异步状态变迁方法将立即抛出 <see cref="ObjectDisposedException"/>。
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _stateGate.Dispose();
        }
    }

    /// <summary>
    /// 推进单个活跃槽位的模拟时间进度，逐步触发跨越的固定周期脉冲事件，并在到达计划总时长时执行尾脉冲补齐与自然完成收尾。
    /// 每派发一次脉冲后均会复核槽位是否仍处于活跃在册状态，确保订阅回调内触发的早退、强抢占或软挂起立即生效。
    /// </summary>
    /// <param name="slot">待推进的内部可变持续进程槽。</param>
    /// <param name="deltaMinutes">本次外部请求推进的正向模拟分钟数。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>表示单个槽位推进及对应事件广播完成的异步任务。</returns>
    private async Task AdvanceSingleActiveSlotAsync(
        MutableSpanSlot slot,
        double deltaMinutes,
        CancellationToken cancellationToken)
    {
        double targetElapsed;
        double epsilon;
        bool reachesCompletion;

        lock (_snapshotLock)
        {
            if (!IsSlotStillActiveLocked(slot))
            {
                return;
            }

            epsilon = ComputeTimeEpsilon(slot.PulseIntervalMinutes, slot.PlannedMinutes);
            var remainingMinutes = Math.Max(0.0, slot.PlannedMinutes - slot.ElapsedMinutes);
            var actualAdvance = Math.Min(deltaMinutes, remainingMinutes);
            targetElapsed = slot.ElapsedMinutes + actualAdvance;
            reachesCompletion = (slot.PlannedMinutes - targetElapsed) <= epsilon;
            if (reachesCompletion)
            {
                targetElapsed = slot.PlannedMinutes;
            }
        }

        // 第一阶段：逐个派发在到达计划终点前跨越的完整周期脉冲点
        while (true)
        {
            FactEvent? pulseEvent = null;

            lock (_snapshotLock)
            {
                if (!IsSlotStillActiveLocked(slot))
                {
                    return;
                }

                var nextPulseMark = (slot.EmittedPulseCount + 1) * slot.PulseIntervalMinutes;
                if (nextPulseMark < slot.PlannedMinutes - epsilon &&
                    nextPulseMark <= targetElapsed + epsilon)
                {
                    var pulseDelta = nextPulseMark - slot.PulsedMinutes;
                    slot.EmittedPulseCount++;
                    slot.PulsedMinutes = nextPulseMark;
                    slot.ElapsedMinutes = nextPulseMark;

                    var pulseSnapshot = slot.RefreshSnapshot();
                    _activeSnapshots[slot.MutexGroup] = pulseSnapshot;

                    pulseEvent = CreateLifecycleFactEvent(
                        topic: KernelTopics.SpanPulse,
                        simTime: _clock.Now,
                        snapshot: pulseSnapshot,
                        detail: new SpanLifecycleEventData(
                            Span: pulseSnapshot,
                            DeltaMinutes: pulseDelta),
                        wakeupLevel: WakeupLevel.None,
                        urgency: 0.0,
                        isVisibleToAi: false,
                        aiSummary: string.Empty,
                        causationId: pulseSnapshot.SpanId);
                }
            }

            if (pulseEvent is null)
            {
                break;
            }

            await PublishSpanEventAsync(pulseEvent, cancellationToken).ConfigureAwait(false);
        }

        // 第二阶段：若尚未到达计划总时长，将槽位有效推进时长更新至 targetElapsed 并同步刷新快照字典后结束
        if (!reachesCompletion)
        {
            lock (_snapshotLock)
            {
                if (IsSlotStillActiveLocked(slot))
                {
                    slot.ElapsedMinutes = targetElapsed;
                    _activeSnapshots[slot.MutexGroup] = slot.RefreshSnapshot();
                }
            }

            return;
        }

        // 第三阶段：已达到 PlannedMinutes，钳制 ElapsedMinutes = PlannedMinutes；若有剩余未脉冲增量则先发最后一次尾脉冲
        FactEvent? finalPulseEvent = null;
        lock (_snapshotLock)
        {
            if (!IsSlotStillActiveLocked(slot))
            {
                return;
            }

            slot.ElapsedMinutes = slot.PlannedMinutes;
            var remainingPulseDelta = slot.PlannedMinutes - slot.PulsedMinutes;
            if (remainingPulseDelta > epsilon)
            {
                slot.EmittedPulseCount++;
                slot.PulsedMinutes = slot.PlannedMinutes;

                var finalPulseSnapshot = slot.RefreshSnapshot();
                _activeSnapshots[slot.MutexGroup] = finalPulseSnapshot;

                finalPulseEvent = CreateLifecycleFactEvent(
                    topic: KernelTopics.SpanPulse,
                    simTime: _clock.Now,
                    snapshot: finalPulseSnapshot,
                    detail: new SpanLifecycleEventData(
                        Span: finalPulseSnapshot,
                        DeltaMinutes: remainingPulseDelta),
                    wakeupLevel: WakeupLevel.None,
                    urgency: 0.0,
                    isVisibleToAi: false,
                    aiSummary: string.Empty,
                    causationId: finalPulseSnapshot.SpanId);
            }
        }

        if (finalPulseEvent is not null)
        {
            await PublishSpanEventAsync(finalPulseEvent, cancellationToken).ConfigureAwait(false);
        }

        // 第四阶段：核验尾脉冲回调未提前中断或挂起该进程后，正式移除活跃槽位、置为 Completed 并发布软唤醒完成事件
        FactEvent? completedEvent = null;
        lock (_snapshotLock)
        {
            if (!IsSlotStillActiveLocked(slot))
            {
                return;
            }

            slot.ElapsedMinutes = slot.PlannedMinutes;
            slot.PulsedMinutes = slot.PlannedMinutes;
            _activeSlots.Remove(slot.MutexGroup);
            _activeSnapshots.Remove(slot.MutexGroup);

            slot.Status = SpanStatus.Completed;
            var completedSnapshot = slot.RefreshSnapshot();

            var completedSummary = FormattableString.Invariant(
                $"持续活动「{completedSnapshot.DisplayTitle}」已完成（共历时 {completedSnapshot.ElapsedMinutes:F1} 分钟）。");

            completedEvent = CreateLifecycleFactEvent(
                topic: KernelTopics.SpanCompleted,
                simTime: _clock.Now,
                snapshot: completedSnapshot,
                detail: new SpanLifecycleEventData(Span: completedSnapshot),
                wakeupLevel: WakeupLevel.SoftWakeup,
                urgency: completedSnapshot.CompletionWakeupUrgency,
                isVisibleToAi: true,
                aiSummary: completedSummary,
                causationId: completedSnapshot.SpanId);
        }

        if (completedEvent is not null)
        {
            await PublishSpanEventAsync(completedEvent, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 在已持有 <see cref="_snapshotLock"/> 的前提下，检验指定槽位实例是否仍然登记在册且保持 <see cref="SpanStatus.Active"/> 运行态。
    /// </summary>
    /// <param name="slot">待核验的内部槽位对象。</param>
    /// <returns>若槽位仍处于在册活跃态则返回 <see langword="true"/>，若已被中断、顶替或软挂起则返回 <see langword="false"/>。</returns>
    private bool IsSlotStillActiveLocked(MutableSpanSlot slot)
    {
        return _activeSlots.TryGetValue(slot.MutexGroup, out var current) &&
               ReferenceEquals(current, slot) &&
               slot.Status == SpanStatus.Active;
    }

    /// <summary>
    /// 在已持有 <see cref="_snapshotLock"/> 的前提下，将已被摘除的目标槽位置为硬抢占中断态，并生成对应快照与 <see cref="KernelTopics.SpanInterrupted"/> 事件。
    /// </summary>
    /// <param name="slot">被硬抢占摘除的槽位实例。</param>
    /// <param name="hardPreemptEvent">触发本次硬抢占的外部不可抗力事实事件。</param>
    /// <param name="simTime">当前模拟世界时间戳。</param>
    /// <param name="preemptedSnapshots">用于收集被抢占终结快照的输出列表。</param>
    /// <param name="interruptedEvents">用于收集待广播中断事件的输出列表。</param>
    private static void BuildHardPreemptOutcomeLocked(
        MutableSpanSlot slot,
        FactEvent hardPreemptEvent,
        DateTimeOffset simTime,
        List<SpanSnapshot> preemptedSnapshots,
        List<FactEvent> interruptedEvents)
    {
        slot.Status = SpanStatus.Interrupted;
        var interruptedSnapshot = slot.RefreshSnapshot();
        preemptedSnapshots.Add(interruptedSnapshot);

        var reason = hardPreemptEvent.AiSummary;
        interruptedEvents.Add(CreateLifecycleFactEvent(
            topic: KernelTopics.SpanInterrupted,
            simTime: simTime,
            snapshot: interruptedSnapshot,
            detail: new SpanLifecycleEventData(
                Span: interruptedSnapshot,
                DeltaMinutes: 0.0,
                InterruptMode: InterruptMode.HardPreempt,
                ExitTag: string.Empty,
                Reason: reason,
                SupersededBy: null),
            wakeupLevel: WakeupLevel.None,
            urgency: 0.0,
            isVisibleToAi: true,
            aiSummary: BuildInterruptedAiSummary(interruptedSnapshot, InterruptMode.HardPreempt, reason),
            causationId: hardPreemptEvent.EventId));
    }

    /// <summary>
    /// 异步获取写路径串行门控信号量：外部并发调用统一等待顶层 <see cref="_stateGate"/>；
    /// 若检测到当前处于 <see cref="PublishSpanEventAsync"/> 事件广播的同上下文重入链路内，则切换等待当前广播作用域的内部串行信号量以避免自死锁。
    /// </summary>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>本次成功获取并需在 <c>finally</c> 块中调用 <see cref="SemaphoreSlim.Release()"/> 归还的信号量实例。</returns>
    private async ValueTask<SemaphoreSlim> WaitStateGateAsync(CancellationToken cancellationToken)
    {
        var activeScope = _reentrantPublishScope.Value;
        if (activeScope is not null && Volatile.Read(ref activeScope.IsActive) == 1)
        {
            await activeScope.InnerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref activeScope.IsActive) == 1)
            {
                return activeScope.InnerGate;
            }

            activeScope.InnerGate.Release();
        }

        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return _stateGate;
    }

    /// <summary>
    /// 在受控的重入作用域上下文中向 <see cref="IFactEventBus"/> 异步广播一条持续进程生命周期事实事件。
    /// </summary>
    /// <param name="factEvent">已构造完毕且包含标准生命周期详情载荷的不可变事实事件。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>表示事件总线广播流程完成的异步任务。</returns>
    private async Task PublishSpanEventAsync(FactEvent factEvent, CancellationToken cancellationToken)
    {
        var previousScope = _reentrantPublishScope.Value;
        var currentScope = new ReentrantPublishScope();
        _reentrantPublishScope.Value = currentScope;
        try
        {
            await _eventBus.PublishAsync(factEvent, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref currentScope.IsActive, 0);
            _reentrantPublishScope.Value = previousScope;
        }
    }

    /// <summary>
    /// 检查当前管理器实例是否已被释放；若已释放则立即抛出 <see cref="ObjectDisposedException"/>。
    /// </summary>
    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    /// <summary>
    /// 根据当前持续进程的脉冲间隔与原计划总时长计算自适应浮点比较容差，兼顾常规步长防尾差与极微小步长精确触发。
    /// </summary>
    /// <param name="pulseIntervalMinutes">进程的脉冲派发周期（正数）。</param>
    /// <param name="plannedMinutes">进程的原定计划总时长（正数）。</param>
    /// <returns>自适应缩放后的正向比较容差阈值。</returns>
    private static double ComputeTimeEpsilon(double pulseIntervalMinutes, double plannedMinutes)
    {
        var minScale = Math.Min(pulseIntervalMinutes, plannedMinutes);
        return Math.Min(BaseTimeEpsilon, minScale * 1e-6);
    }

    /// <summary>
    /// 对持续进程启动参数包执行完整的合法性与数值边界校验。
    /// </summary>
    /// <param name="request">调用方传入的启动参数描述包。</param>
    private static void ValidateStartRequest(SpanStartRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!request.Owner.IsValid)
        {
            throw new ArgumentException("持续进程所属插件命名空间 Owner 必须为有效且非空的 NamespaceId。", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.MutexGroup))
        {
            throw new ArgumentException("持续进程所属互斥槽组名称 MutexGroup 不能为空白字符串。", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.SpanType))
        {
            throw new ArgumentException("持续进程类别标识 SpanType 不能为空白字符串。", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.DisplayTitle))
        {
            throw new ArgumentException("持续进程展示标题 DisplayTitle 不能为空白字符串。", nameof(request));
        }

        if (request.PlannedMinutes <= 0.0 || double.IsNaN(request.PlannedMinutes) || double.IsInfinity(request.PlannedMinutes))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                request.PlannedMinutes,
                "持续进程计划时长 PlannedMinutes 必须为严格大于 0 的有限数值。");
        }

        if (request.PulseIntervalMinutes <= 0.0 || double.IsNaN(request.PulseIntervalMinutes) || double.IsInfinity(request.PulseIntervalMinutes))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                request.PulseIntervalMinutes,
                "持续进程脉冲周期 PulseIntervalMinutes 必须为严格大于 0 的有限数值。");
        }

        if (double.IsNaN(request.WakeupBarrier) || double.IsInfinity(request.WakeupBarrier))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                request.WakeupBarrier,
                "持续进程软中断唤醒屏障 WakeupBarrier 不能为 NaN 或无穷大。");
        }

        if (double.IsNaN(request.CompletionWakeupUrgency) || double.IsInfinity(request.CompletionWakeupUrgency))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                request.CompletionWakeupUrgency,
                "持续进程完成唤醒紧迫度 CompletionWakeupUrgency 不能为 NaN 或无穷大。");
        }
    }

    /// <summary>
    /// 统一构造归属于微内核保留命名空间（<see cref="NamespaceId.Kernel"/>）的 <c>kernel.span.*</c> 事实事件信封，
    /// 强制在 <see cref="FactEvent.Payload"/> 中注入 <see cref="SpanDefaults.LifecycleDetailPayloadKey"/> 标准详情对象，并自动继承进程的抽象语义标签。
    /// </summary>
    /// <param name="topic">内核持续进程生命周期标准主题（<c>kernel.span.*</c>）。</param>
    /// <param name="simTime">事件产生时的模拟世界时间戳。</param>
    /// <param name="snapshot">本次生命周期跃迁对应的不可变进程快照。</param>
    /// <param name="detail">写入标准载荷键的强类型生命周期结算详情记录。</param>
    /// <param name="wakeupLevel">对大模型认知引擎的唤醒意图级别。</param>
    /// <param name="urgency">事件紧迫度数值（<c>[0.0, 1.0]</c>）。</param>
    /// <param name="isVisibleToAi">指示该事件是否对 AI 主观意识与记忆归档流可见。</param>
    /// <param name="aiSummary">面向 AI 第一人称视角的自然语言事件摘要。</param>
    /// <param name="causationId">可选上游因果溯源事件或进程 ID。</param>
    /// <returns>封装完毕且载荷不可变冻结的 <see cref="FactEvent"/> 实例。</returns>
    private static FactEvent CreateLifecycleFactEvent(
        string topic,
        DateTimeOffset simTime,
        SpanSnapshot snapshot,
        SpanLifecycleEventData detail,
        WakeupLevel wakeupLevel,
        double urgency,
        bool isVisibleToAi,
        string aiSummary,
        string? causationId)
    {
        var payload = new Dictionary<string, object?>(1, StringComparer.Ordinal)
        {
            [SpanDefaults.LifecycleDetailPayloadKey] = detail
        };

        return new FactEvent(
            source: NamespaceId.Kernel,
            topic: topic,
            simTime: simTime,
            wakeupLevel: wakeupLevel,
            urgency: urgency,
            isVisibleToAi: isVisibleToAi,
            aiSummary: aiSummary,
            payload: payload,
            semanticTags: snapshot.SemanticTags,
            causationId: causationId);
    }

    /// <summary>
    /// 按中断成因枚举格式化生成面向 AI 主观意识与记忆沉淀的自然语言中断简述文本。
    /// </summary>
    /// <param name="snapshot">中断发生时刻的持续进程快照。</param>
    /// <param name="mode">四种标准中断成因之一。</param>
    /// <param name="reason">具体中断原因说明。</param>
    /// <returns>包含活动标题、中断性质、已执行时长对比及原因说明的中文摘要字符串。</returns>
    private static string BuildInterruptedAiSummary(
        SpanSnapshot snapshot,
        InterruptMode mode,
        string reason)
    {
        var modeDescription = mode switch
        {
            InterruptMode.PluginGraceful => "已提前结束",
            InterruptMode.LlmAbrupt => "已被主动打断",
            InterruptMode.MutexSuperseded => "已被新活动自动顶替",
            InterruptMode.HardPreempt => "因突发不可抗力被迫中断",
            _ => "已中断"
        };

        if (string.IsNullOrWhiteSpace(reason))
        {
            return FormattableString.Invariant(
                $"持续活动「{snapshot.DisplayTitle}」{modeDescription}（已历时 {snapshot.ElapsedMinutes:F1}/{snapshot.PlannedMinutes:F1} 分钟）。");
        }

        var trimmed = reason.Trim();
        var normalizedReason = trimmed.EndsWith('。') || trimmed.EndsWith('.') || trimmed.EndsWith('！') || trimmed.EndsWith('!')
            ? trimmed
            : $"{trimmed}。";

        return FormattableString.Invariant(
            $"持续活动「{snapshot.DisplayTitle}」{modeDescription}（已历时 {snapshot.ElapsedMinutes:F1}/{snapshot.PlannedMinutes:F1} 分钟）：{normalizedReason}");
    }

    /// <summary>
    /// 表示单次 <see cref="PublishSpanEventAsync"/> 事件广播期间激活的异步重入串行作用域，
    /// 使订阅回调内发起的嵌套状态变迁能够在不阻塞外层 <see cref="_stateGate"/> 的同时保持同层级串行互斥。
    /// </summary>
    private sealed class ReentrantPublishScope
    {
        /// <summary>
        /// 同一广播作用域内串行化所有重入调用的内部容量 <c>1</c> 信号量（纯托管状态，不分配操作系统内核句柄）。
        /// </summary>
        public SemaphoreSlim InnerGate { get; } = new(1, 1);

        /// <summary>
        /// 标记当前广播作用域是否仍处于活跃栈帧生命周期内（<c>1</c> 表示活跃，<c>0</c> 表示广播已结束退出）。
        /// </summary>
        public int IsActive = 1;
    }

    /// <summary>
    /// 封装内核写路径内部维护的可变持续进程槽运行时状态与脉冲刻度累计器。
    /// 线程安全约束：本类型的所有可变成员仅允许在持有外层 <see cref="SpanManager._snapshotLock"/> 期间读写。
    /// </summary>
    private sealed class MutableSpanSlot
    {
        /// <summary>
        /// 槽位分配时的全局单调递增序号，保证相同时钟刻度下多槽位迭代顺序的绝对确定性。
        /// </summary>
        public long Sequence { get; }

        /// <summary>
        /// 持续进程实例在全生命周期内恒定不变的全局唯一标识符（32 位无连字符 GUID）。
        /// </summary>
        public string SpanId { get; }

        /// <summary>
        /// 创建并拥有该持续进程的业务插件命名空间标识，用于优雅终结时的严格所有权核验。
        /// </summary>
        public NamespaceId Owner { get; }

        /// <summary>
        /// 业务插件定义的进程细分类型标识（如 <c>"office_work"</c>），在互斥顶替与插件结算过滤时原样呈现。
        /// </summary>
        public string SpanType { get; }

        /// <summary>
        /// 面向 Prompt 骨架与唤醒简述展示的人类可读当前活动名称。
        /// </summary>
        public string DisplayTitle { get; }

        /// <summary>
        /// 该进程占用的规范化互斥槽组名称，决定与哪些新启动进程形成互斥顶替关系。
        /// </summary>
        public string MutexGroup { get; }

        /// <summary>
        /// 进程正式激活启动瞬间的模拟世界时间戳。
        /// </summary>
        public DateTimeOffset StartedSimAt { get; }

        /// <summary>
        /// 启动时按无挂起理想情况推算的预计结束模拟世界时间戳。
        /// </summary>
        public DateTimeOffset PlannedEndSimAt { get; }

        /// <summary>
        /// 原定计划总有效执行分钟数（恒为有限正数）。
        /// </summary>
        public double PlannedMinutes { get; }

        /// <summary>
        /// 触发 <see cref="KernelTopics.SpanPulse"/> 增量脉冲事件的固定模拟分钟步长（恒为有限正数）。
        /// </summary>
        public double PulseIntervalMinutes { get; }

        /// <summary>
        /// 钳制在 <c>[0.0, 1.0]</c> 区间内的软中断唤醒屏障阈值。
        /// </summary>
        public double WakeupBarrier { get; }

        /// <summary>
        /// 钳制在 <c>[0.0, 1.0]</c> 区间内的自然完成软唤醒紧迫度分值。
        /// </summary>
        public double CompletionWakeupUrgency { get; }

        /// <summary>
        /// 不可变冻结的跨插件松散联动抽象语义标签集合，自动随本进程的所有生命周期事实事件一并广播。
        /// </summary>
        public FrozenSet<string> SemanticTags { get; }

        /// <summary>
        /// 不可变冻结的业务插件私有盲盒上下文字典，内核不解析其内容，仅在每次快照回传时原样携带。
        /// </summary>
        public IReadOnlyDictionary<string, object?> OpaqueContext { get; }

        /// <summary>
        /// 截至当前已实际有效累积推进的模拟分钟数（取值区间 <c>[0.0, PlannedMinutes]</c>，处于 <see cref="SpanStatus.SuspendedSoft"/> 期间严禁累加）。
        /// </summary>
        public double ElapsedMinutes { get; set; }

        /// <summary>
        /// 已成功生成并派发的 <see cref="KernelTopics.SpanPulse"/> 次数累计值（非负整数），用于无累积浮点漂移地定位下一脉冲刻度点。
        /// </summary>
        public long EmittedPulseCount { get; set; }

        /// <summary>
        /// 已通过脉冲事件向订阅方结算派发过的累计模拟分钟总数（取值区间 <c>[0.0, ElapsedMinutes]</c>），用于在进程完成时精确计算尾脉冲剩余增量。
        /// </summary>
        public double PulsedMinutes { get; set; }

        /// <summary>
        /// 当前槽位所处的实时生命周期状态枚举值。
        /// </summary>
        public SpanStatus Status { get; set; }

        /// <summary>
        /// 最近一次状态或时长变更后生成的不可变快照缓存引用，供快照字典同步更新与幂等读取直接复用。
        /// </summary>
        public SpanSnapshot CurrentSnapshot { get; private set; }

        /// <summary>
        /// 初始化一个新的可变持续进程槽实例，并立即生成处于 <see cref="SpanStatus.Active"/> 且已执行时长为 <c>0</c> 的初始不可变快照。
        /// </summary>
        /// <param name="sequence">槽位全局单调递增序号。</param>
        /// <param name="spanId">进程全局唯一 ID。</param>
        /// <param name="owner">拥有该进程的插件命名空间。</param>
        /// <param name="spanType">插件内部进程类型标识。</param>
        /// <param name="displayTitle">人类可读的活动展示标题。</param>
        /// <param name="mutexGroup">规范化后的互斥槽组名。</param>
        /// <param name="startedSimAt">启动时刻的模拟世界时间。</param>
        /// <param name="plannedEndSimAt">初始预计完成的模拟世界时间。</param>
        /// <param name="plannedMinutes">原定计划总持续分钟数。</param>
        /// <param name="pulseIntervalMinutes">周期脉冲间隔分钟数。</param>
        /// <param name="wakeupBarrier">软中断唤醒屏障阈值。</param>
        /// <param name="completionWakeupUrgency">自然完成唤醒紧迫度。</param>
        /// <param name="semanticTags">冻结后的抽象语义标签集合。</param>
        /// <param name="opaqueContext">冻结后的插件盲盒上下文字典。</param>
        public MutableSpanSlot(
            long sequence,
            string spanId,
            NamespaceId owner,
            string spanType,
            string displayTitle,
            string mutexGroup,
            DateTimeOffset startedSimAt,
            DateTimeOffset plannedEndSimAt,
            double plannedMinutes,
            double pulseIntervalMinutes,
            double wakeupBarrier,
            double completionWakeupUrgency,
            FrozenSet<string> semanticTags,
            IReadOnlyDictionary<string, object?> opaqueContext)
        {
            Sequence = sequence;
            SpanId = spanId;
            Owner = owner;
            SpanType = spanType;
            DisplayTitle = displayTitle;
            MutexGroup = mutexGroup;
            StartedSimAt = startedSimAt;
            PlannedEndSimAt = plannedEndSimAt;
            PlannedMinutes = plannedMinutes;
            PulseIntervalMinutes = pulseIntervalMinutes;
            WakeupBarrier = wakeupBarrier;
            CompletionWakeupUrgency = completionWakeupUrgency;
            SemanticTags = semanticTags;
            OpaqueContext = opaqueContext;
            ElapsedMinutes = 0.0;
            EmittedPulseCount = 0;
            PulsedMinutes = 0.0;
            Status = SpanStatus.Active;
            CurrentSnapshot = BuildSnapshot();
        }

        /// <summary>
        /// 基于槽位当前的最新 <see cref="ElapsedMinutes"/> 与 <see cref="Status"/> 重新构建一份不可变 <see cref="SpanSnapshot"/> 并刷新 <see cref="CurrentSnapshot"/>。
        /// </summary>
        /// <returns>刷新后的最新不可变进程快照实例。</returns>
        public SpanSnapshot RefreshSnapshot()
        {
            CurrentSnapshot = BuildSnapshot();
            return CurrentSnapshot;
        }

        /// <summary>
        /// 将当前槽位的静态属性与动态实时进度封装为全新的不可变 <see cref="SpanSnapshot"/> 记录对象。
        /// </summary>
        /// <returns>新分配的不可变运行态快照。</returns>
        private SpanSnapshot BuildSnapshot()
        {
            return new SpanSnapshot
            {
                SpanId = SpanId,
                Owner = Owner,
                SpanType = SpanType,
                DisplayTitle = DisplayTitle,
                MutexGroup = MutexGroup,
                StartedSimAt = StartedSimAt,
                PlannedEndSimAt = PlannedEndSimAt,
                PlannedMinutes = PlannedMinutes,
                ElapsedMinutes = ElapsedMinutes,
                PulseIntervalMinutes = PulseIntervalMinutes,
                WakeupBarrier = WakeupBarrier,
                CompletionWakeupUrgency = CompletionWakeupUrgency,
                Status = Status,
                SemanticTags = SemanticTags,
                OpaqueContext = OpaqueContext
            };
        }
    }
}
