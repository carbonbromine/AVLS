// ============================================================================
// 模块分层：Layer 2C - 紧迫度防抖与认知门控层 (Avls.Kernel.Events.Gatekeeping)
// 文件职责：实现认知唤醒滑动防抖合并邮箱 (CognitiveInbox)、配置模型 (CognitiveInboxOptions)
//           及单飞认知回合租约句柄。保证全局同一时刻至多只有一个 LLM 认知推理回合在途
//           (Single-Flight)，并在回合完成或异常释放时自动恢复未被中断的挂起进程。
// 边界约束：1. 防抖等待基于真实物理单调时钟 (Stopwatch) 度量（保护外部 LLM API 吞吐，
//              同时支持配置 TimeSpan.Zero 实现毫秒级零延迟确定性单元测试）；
//           2. 严格遵循锁分离原则：_bufferLock 仅保护内存队列与条件信号源，绝不跨越
//              await 点或外部总线/进程管理器调用，杜绝死锁；
//           3. 租约无论是正常调用 CompleteTurnAsync 还是异常走 DisposeAsync 兜底，
//              均自动恢复仍处于 SuspendedSoft 态的持续进程并精确释放一次 Single-Flight 锁。
// ============================================================================

using System.Diagnostics;
using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;
using Avls.Kernel.Events.Routing;
using Avls.Kernel.Events.Spans;

namespace Avls.Kernel.Events.Gatekeeping;

/// <summary>
/// 定义单飞防抖合并邮箱（<see cref="CognitiveInbox"/>）的真实时间滑动防抖窗口与单批次最长合并等待上限配置。
/// </summary>
/// <remarks>
/// <para>生产与测试双模式支持：</para>
/// <list type="bullet">
///   <item><description>生产环境默认采用 <c>DebounceWindow = 3s</c>、<c>MaxBatchWait = 8s</c>，可将短时间内连续到达的多条环境事件合并为单个 <see cref="WakeupBatch"/>，大幅削减冗余大模型调用。</description></item>
///   <item><description>确定性单元测试可将 <see cref="DebounceWindow"/>（及可选的 <see cref="MaxBatchWait"/>）设为 <see cref="TimeSpan.Zero"/>，此时邮箱跳过一切真实时钟延迟立即封帧交付。</description></item>
/// </list>
/// </remarks>
public sealed record CognitiveInboxOptions
{
    /// <summary>
    /// 每次新唤醒事件到达后顺延等待后续并发事件合并的真实时间滑动窗口长度（默认 <c>3</c> 秒）。
    /// </summary>
    /// <remarks>
    /// 取值不变式：必须大于等于 <see cref="TimeSpan.Zero"/>；当设为 <see cref="TimeSpan.Zero"/> 时完全关闭防抖睡眠等待，适用于零延迟单元测试。
    /// </remarks>
    public TimeSpan DebounceWindow { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 自本批次首条唤醒事件进入缓冲区起允许顺延等待合并的真实时间绝对上限（默认 <c>8</c> 秒）。
    /// </summary>
    /// <remarks>
    /// 取值不变式：必须大于等于 <see cref="TimeSpan.Zero"/>；用于阻断持续高频事件流无限顺延 <see cref="DebounceWindow"/> 导致的认知饥饿。
    /// </remarks>
    public TimeSpan MaxBatchWait { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// 核验防抖滑动窗口与批次最大等待上限的非负时间跨度不变式。
    /// </summary>
    /// <remarks>在 <see cref="CognitiveInbox"/> 构造时自动调用，拒绝任何负值 <see cref="TimeSpan"/> 配置。</remarks>
    /// <exception cref="ArgumentOutOfRangeException">当 <see cref="DebounceWindow"/> 或 <see cref="MaxBatchWait"/> 小于 <see cref="TimeSpan.Zero"/> 时抛出。</exception>
    public void Validate()
    {
        if (DebounceWindow < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(DebounceWindow), DebounceWindow, "DebounceWindow 不能为负时间跨度。");
        }

        if (MaxBatchWait < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxBatchWait), MaxBatchWait, "MaxBatchWait 不能为负时间跨度。");
        }
    }
}

/// <summary>
/// 单飞门控（Single-Flight）与真实时间滑动防抖合并认知邮箱的默认生产级实现。
/// </summary>
/// <remarks>
/// <para>核心并发与防呆机制：</para>
/// <list type="number">
///   <item><description><b>Single-Flight 独占租约</b>：通过容量为 1 的异步信号量保证同一时刻最多仅有一个活跃认知回合；在途回合执行期间新到达的唤醒事件自动在后台队列安全累积。</description></item>
///   <item><description><b>有上界滑动防抖与硬抢占旁路</b>：在 <see cref="CognitiveInboxOptions.DebounceWindow"/> 内自动顺延吸纳并发事件，总等待严格受限于首条事件起算的 <see cref="CognitiveInboxOptions.MaxBatchWait"/>；一旦收到 <c>bypassDebounce: true</c>（如硬抢占事件），立即截断等待即刻封帧。</description></item>
///   <item><description><b>挂起进程全路径默认自动恢复</b>：无论是正常调用 <see cref="ICognitiveTurnLease.CompleteTurnAsync"/> 收尾，还是因网络超时异常直接调用 <see cref="IAsyncDisposable.DisposeAsync"/>，均自动将仍处于 <see cref="SpanStatus.SuspendedSoft"/> 态的持续进程恢复为 <see cref="SpanStatus.Active"/>，彻底杜绝角色永久冻结卡死。</description></item>
/// </list>
/// </remarks>
public sealed class CognitiveInbox : ICognitiveInbox, IDisposable
{
    /// <summary>
    /// <see cref="KernelTopics.TurnCompleted"/> 事件载荷中存放 <see cref="CognitiveTurnReport"/> 强类型对象的标准键名。
    /// </summary>
    /// <remarks>键名固定为 <c>"turn_report"</c>，供记忆与审计插件在回合完成事件载荷中提取本轮独白、情绪与动作摘要。</remarks>
    public const string TurnReportPayloadKey = "turn_report";

    /// <summary>
    /// 认知回合正常收尾且 LLM 未显式打断或替换挂起进程时，自动调用 <see cref="ISpanManager.ResumeSpanAsync"/> 传入的标准备注说明。
    /// </summary>
    /// <remarks>确保挂起态进程默认防呆恢复事件带有清晰可追溯的内核恢复原因文本。</remarks>
    public const string DefaultAutoResumeNote = "认知回合结束未中断，自动恢复原持续进程";

    /// <summary>
    /// 当单飞认知租约未经 <see cref="ICognitiveTurnLease.CompleteTurnAsync"/> 提交而直接异常销毁时，兜底恢复挂起进程所使用的说明文本。
    /// </summary>
    private const string FaultDisposeAutoResumeNote = "认知回合租约异常释放未提交，自动恢复原持续进程";

    /// <summary>
    /// 模拟世界统一时钟真值源，用于为待阅通知入队、唤醒批次封帧及回合完成事件打上世界时区时间戳。
    /// </summary>
    private readonly ISimulationClock _clock;

    /// <summary>
    /// 持续进程槽管理器，用于封帧时抓取主槽快照以及在回合结束时自动恢复未被中断的软挂起进程。
    /// </summary>
    private readonly ISpanManager _spanManager;

    /// <summary>
    /// 盲盒事实广播事件总线，用于在认知回合正常提交时向记忆等订阅插件广播 <see cref="KernelTopics.TurnCompleted"/> 回执。
    /// </summary>
    private readonly IFactEventBus _eventBus;

    /// <summary>
    /// 经校验的滑动防抖时间窗与最长合并等待配置对象。
    /// </summary>
    private readonly CognitiveInboxOptions _options;

    /// <summary>
    /// 保证全局同一时刻仅有一个消费者进入批次封帧及持有认知回合租约的 Single-Flight 互斥信号量（初始及最大计数均为 1）。
    /// </summary>
    private readonly SemaphoreSlim _singleFlightGate = new(1, 1);

    /// <summary>
    /// 保护待合并触发事件列表、待阅积压通知列表、bypass 标志与异步唤醒信号源切换的同步锁（锁内严禁 await）。
    /// </summary>
    private readonly object _bufferLock = new();

    /// <summary>
    /// 当前等待合并封帧的获批唤醒事件缓冲区（按入队先后顺序排列，仅在 <see cref="_bufferLock"/> 内访问）。
    /// </summary>
    private readonly List<FactEvent> _pendingTriggers = [];

    /// <summary>
    /// 因低于持续进程唤醒屏障而被静默暂存的待阅通知缓冲区（将在下一次唤醒批次封帧时一并排空，仅在 <see cref="_bufferLock"/> 内访问）。
    /// </summary>
    private readonly List<DeferredNotice> _deferredNotices = [];

    /// <summary>
    /// 实例级销毁取消源，用于在调用 <see cref="Dispose"/> 时立即唤醒阻塞在 <see cref="_singleFlightGate"/> 或防抖定时器上的等待方。
    /// </summary>
    private readonly CancellationTokenSource _disposeCts = new();

    /// <summary>
    /// 用于在新事件入队、收到 bypassDebounce 信号或邮箱释放时无轮询唤醒消费者的异步条件信号源（仅在 <see cref="_bufferLock"/> 内读取与轮换）。
    /// </summary>
    private TaskCompletionSource<bool> _signalTcs = CreateSignalSource();

    /// <summary>
    /// 当前待合并批次中首条唤醒事件到达时的物理单调计时器刻度（<see cref="Stopwatch.GetTimestamp"/>），用于精确计算 <see cref="CognitiveInboxOptions.MaxBatchWait"/> 上限。
    /// </summary>
    private long _firstTriggerMonoTimestamp;

    /// <summary>
    /// 当前待合并批次中最近一条唤醒事件到达时的物理单调计时器刻度（<see cref="Stopwatch.GetTimestamp"/>），用于精确顺延 <see cref="CognitiveInboxOptions.DebounceWindow"/>。
    /// </summary>
    private long _lastTriggerMonoTimestamp;

    /// <summary>
    /// 指示当前待合并批次中是否已收到至少一次 <c>bypassDebounce == true</c> 的立即冲刷指令（封帧排空时复位为 <see langword="false"/>）。
    /// </summary>
    private bool _bypassDebounceRequested;

    /// <summary>
    /// 标记当前是否已有已签发且尚未释放的 <see cref="ICognitiveTurnLease"/> 租约在途（<c>0</c> 为空闲，<c>1</c> 为在途，通过 <see cref="Volatile"/> 读写）。
    /// </summary>
    private int _turnLeaseActive;

    /// <summary>
    /// 实例销毁状态原子标记（<c>0</c> 表示可用，<c>1</c> 表示已调用 <see cref="Dispose"/>）。
    /// </summary>
    private int _disposed;

    /// <summary>
    /// 使用模拟时钟、持续进程管理器、事实事件总线及可选配置项初始化 <see cref="CognitiveInbox"/> 实例。
    /// </summary>
    /// <remarks>初始状态下 Single-Flight 信号量处于空闲可获取状态，触发队列与待阅通知队列均为空。</remarks>
    /// <param name="clock">模拟世界统一时钟接口实例。</param>
    /// <param name="spanManager">持续进程槽管理器接口实例。</param>
    /// <param name="eventBus">盲盒事实广播事件总线接口实例。</param>
    /// <param name="options">可选的防抖时间窗与最长等待配置；若为 <see langword="null"/> 则使用默认生产配置（3 秒防抖 / 8 秒上限）。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="clock"/>、<paramref name="spanManager"/> 或 <paramref name="eventBus"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="options"/> 包含负数时长配置时抛出。</exception>
    public CognitiveInbox(
        ISimulationClock clock,
        ISpanManager spanManager,
        IFactEventBus eventBus,
        CognitiveInboxOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(spanManager);
        ArgumentNullException.ThrowIfNull(eventBus);

        var resolvedOptions = options ?? new CognitiveInboxOptions();
        resolvedOptions.Validate();

        _clock = clock;
        _spanManager = spanManager;
        _eventBus = eventBus;
        _options = resolvedOptions;
    }

    /// <summary>
    /// 使用显式指定的滑动防抖窗口与最大合并等待时长初始化 <see cref="CognitiveInbox"/> 实例的便捷构造函数。
    /// </summary>
    /// <remarks>单元测试可直接传入两个 <see cref="TimeSpan.Zero"/> 快速构建无延迟确定性邮箱。</remarks>
    /// <param name="clock">模拟世界统一时钟接口实例。</param>
    /// <param name="spanManager">持续进程槽管理器接口实例。</param>
    /// <param name="eventBus">盲盒事实广播事件总线接口实例。</param>
    /// <param name="debounceWindow">每次新事件到达后顺延的滑动防抖时间窗（非负）。</param>
    /// <param name="maxBatchWait">自批次首条事件起算的最大合并等待上限时长（非负）。</param>
    public CognitiveInbox(
        ISimulationClock clock,
        ISpanManager spanManager,
        IFactEventBus eventBus,
        TimeSpan debounceWindow,
        TimeSpan maxBatchWait)
        : this(
            clock,
            spanManager,
            eventBus,
            new CognitiveInboxOptions
            {
                DebounceWindow = debounceWindow,
                MaxBatchWait = maxBatchWait
            })
    {
    }

    /// <summary>
    /// 当前认知邮箱实例绑定生效的只读滑动防抖与最大批次等待参数配置。
    /// </summary>
    /// <remarks>构造后引用与属性值均不可变，支持任意线程无锁读取。</remarks>
    public CognitiveInboxOptions Options => _options;

    /// <summary>
    /// 当前待阅积压通知缓冲区（被高屏障持续进程静默挡下的低优可见事件）中的未读条目数。
    /// </summary>
    /// <remarks>内部通过轻量同步锁读取实时队列长度，当下一次唤醒批次封帧排空后将归零。</remarks>
    public int DeferredNoticeCount
    {
        get
        {
            lock (_bufferLock)
            {
                return _deferredNotices.Count;
            }
        }
    }

    /// <summary>
    /// 当前已在唤醒合并窗口排队、尚未封帧交付认知引擎的获批直接唤醒事件数量。
    /// </summary>
    /// <remarks>内部通过同步锁线程安全读取，批次一旦排空封帧即归零。</remarks>
    public int PendingWakeupCount
    {
        get
        {
            lock (_bufferLock)
            {
                return _pendingTriggers.Count;
            }
        }
    }

    /// <summary>
    /// 当前待合并触发事件数量的同义只读属性（与 <see cref="PendingWakeupCount"/> 返回值相同）。
    /// </summary>
    /// <remarks>提供与 <see cref="WakeupBatch.TriggerEvents"/> 命名对齐的监控观测视图。</remarks>
    public int PendingTriggerCount => PendingWakeupCount;

    /// <summary>
    /// 指示当前是否存在已正式签发且尚未调用完成或释放的单飞认知回合租约（<see cref="ICognitiveTurnLease"/>）。
    /// </summary>
    /// <remarks>
    /// 当消费者仅调用 <see cref="AcquireNextTurnAsync"/> 挂起等待未来首条唤醒事件到达时，尚未产生在途回合租约，本属性保持为 <see langword="false"/>；
    /// 唯有批次正式封帧并交出独占租约后才置为 <see langword="true"/>，直至租约完成或销毁时复位。
    /// </remarks>
    public bool IsTurnInFlight => Volatile.Read(ref _turnLeaseActive) != 0;

    /// <summary>
    /// 将一条已通过唤醒仲裁的事件投入滑动合并缓冲区，并唤醒正在等待事件或防抖计时的消费者协程。
    /// </summary>
    /// <remarks>
    /// <para>分步入队逻辑：</para>
    /// <list type="number">
    ///   <item><description>记录当前物理单调时钟刻度；若缓冲区原本为空则同步锚定本批次首条事件到达时刻；</description></item>
    ///   <item><description>按先后顺序追加事件并刷新最近事件到达刻度，若 <paramref name="bypassDebounce"/> 为真则置位立即冲刷标志；</description></item>
    ///   <item><description>在锁内轮换新一代异步信号源并在锁外触发旧信号源，确保不阻塞或劫持发布方调用线程。</description></item>
    /// </list>
    /// </remarks>
    /// <param name="approvedWakeupEvent">已通过屏障校验获准唤醒认知引擎的不可变事实事件。</param>
    /// <param name="bypassDebounce">是否立即截断滑动防抖等待窗口（硬抢占事件应传入 <see langword="true"/>）。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="approvedWakeupEvent"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ObjectDisposedException">当邮箱实例已销毁释放时抛出。</exception>
    public void EnqueueApprovedWakeup(FactEvent approvedWakeupEvent, bool bypassDebounce = false)
    {
        ArgumentNullException.ThrowIfNull(approvedWakeupEvent);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        TaskCompletionSource<bool> signalToPulse;
        var nowMono = Stopwatch.GetTimestamp();

        lock (_bufferLock)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);

            if (_pendingTriggers.Count == 0)
            {
                _firstTriggerMonoTimestamp = nowMono;
            }

            _pendingTriggers.Add(approvedWakeupEvent);
            _lastTriggerMonoTimestamp = nowMono;

            if (bypassDebounce)
            {
                _bypassDebounceRequested = true;
            }

            signalToPulse = _signalTcs;
            _signalTcs = CreateSignalSource();
        }

        signalToPulse.TrySetResult(true);
    }

    /// <summary>
    /// 将一条因紧迫度低于当前活跃进程唤醒屏障而被静默拦截的可见事件存入待阅积压缓冲区。
    /// </summary>
    /// <remarks>
    /// 入队仅追加 <see cref="DeferredNotice"/> 记录而不触发唤醒信号；积压条目将在后续任意一次正式唤醒封帧时随 <see cref="WakeupBatch.DrainedDeferredNotices"/> 一并排空交付。
    /// </remarks>
    /// <param name="deferredEvent">被屏障挡下的原始可见事实事件。</param>
    /// <param name="blockedBySpanId">拦截该事件时主槽活跃持续进程的唯一 <c>SpanId</c>。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="deferredEvent"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="blockedBySpanId"/> 为空或纯空白字符串时抛出。</exception>
    /// <exception cref="ObjectDisposedException">当邮箱实例已销毁释放时抛出。</exception>
    public void AddDeferredNotice(FactEvent deferredEvent, string blockedBySpanId)
    {
        ArgumentNullException.ThrowIfNull(deferredEvent);
        if (string.IsNullOrWhiteSpace(blockedBySpanId))
        {
            throw new ArgumentException("拦截该通知的持续进程 SpanId 不能为空白字符串。", nameof(blockedBySpanId));
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var notice = new DeferredNotice(
            OriginalEvent: deferredEvent,
            BufferedSimAt: _clock.Now,
            BlockedBySpanId: blockedBySpanId.Trim());

        lock (_bufferLock)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            _deferredNotices.Add(notice);
        }
    }

    /// <summary>
    /// 异步获取下一轮经防抖合并封帧完成的独占单飞认知回合租约（<see cref="ICognitiveTurnLease"/>）。
    /// </summary>
    /// <remarks>
    /// <para>分步门控协议：</para>
    /// <list type="number">
    ///   <item><description>首先申请 Single-Flight 异步互斥信号量，若上一回合租约尚未释放则在此排队等待；</description></item>
    ///   <item><description>等待缓冲区内至少到达 1 条获批唤醒触发事件；</description></item>
    ///   <item><description>若 <see cref="CognitiveInboxOptions.DebounceWindow"/> 大于零且未收到 <c>bypassDebounce</c> 旁路信号，执行受 <see cref="CognitiveInboxOptions.MaxBatchWait"/> 封顶的真实时间滑动防抖等待；</description></item>
    ///   <item><description>原子排空全部待处理触发事件与待阅积压通知，读取主槽 <see cref="ISpanManager.GetActiveSpan"/> 快照拼装为 <see cref="WakeupBatch"/>，将 Single-Flight 锁所有权移交给新建租约并返回。</description></item>
    /// </list>
    /// </remarks>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>独占持有本轮合并唤醒批次包且负责收尾解锁的 <see cref="ICognitiveTurnLease"/> 实例。</returns>
    /// <exception cref="OperationCanceledException">当 <paramref name="cancellationToken"/> 请求取消时抛出。</exception>
    /// <exception cref="ObjectDisposedException">当邮箱已销毁或在等待过程中被调用 <see cref="Dispose"/> 时抛出。</exception>
    public async Task<ICognitiveTurnLease> AcquireNextTurnAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var effectiveToken = linkedCts.Token;

        try
        {
            await _singleFlightGate.WaitAsync(effectiveToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(CognitiveInbox));
        }

        var leaseOwnershipTransferred = false;
        try
        {
            // 阶段 1：等待缓冲区中至少到达 1 条获批唤醒触发事件
            await WaitForFirstTriggerAsync(effectiveToken, cancellationToken).ConfigureAwait(false);

            // 阶段 2：若开启了非零防抖窗口且未收到旁路冲刷指令，执行受 MaxBatchWait 约束的真实时间滑动防抖等待
            if (_options.DebounceWindow > TimeSpan.Zero && _options.MaxBatchWait > TimeSpan.Zero)
            {
                await WaitSlidingDebounceWindowAsync(effectiveToken, cancellationToken).ConfigureAwait(false);
            }

            // 阶段 3：原子排空当前累积的全部触发事件与待阅通知，组合主槽快照封装为 WakeupBatch 并移交单飞租约所有权
            var batch = DrainAndBuildBatch();
            Volatile.Write(ref _turnLeaseActive, 1);
            var lease = new CognitiveTurnLease(this, batch);
            leaseOwnershipTransferred = true;
            return lease;
        }
        finally
        {
            if (!leaseOwnershipTransferred)
            {
                SafeReleaseSingleFlightGate();
            }
        }
    }

    /// <summary>
    /// 幂等销毁认知邮箱实例，立即取消所有挂起等待中的租约请求并释放底层信号量与取消源句柄。
    /// </summary>
    /// <remarks>
    /// 通过原子交换标记确保多次调用安全无副作用；若销毁时仍有外部未归还租约，后续租约调用 <c>DisposeAsync</c> 时亦会自动容错已释放的信号量。
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        TaskCompletionSource<bool> pendingSignal;
        lock (_bufferLock)
        {
            pendingSignal = _signalTcs;
        }

        pendingSignal.TrySetResult(true);

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 防御性忽略重复销毁竞态
        }

        _disposeCts.Dispose();
        _singleFlightGate.Dispose();
    }

    /// <summary>
    /// 异步等待缓冲区内至少存在一条待处理唤醒触发事件；若在等待期间邮箱被销毁则转换为 <see cref="ObjectDisposedException"/>。
    /// </summary>
    /// <param name="effectiveToken">合并了外部取消令牌与内部销毁令牌的联动取消令牌。</param>
    /// <param name="callerToken">调用方原始传入的取消令牌。</param>
    /// <returns>表示等待完成的异步任务。</returns>
    private async Task WaitForFirstTriggerAsync(CancellationToken effectiveToken, CancellationToken callerToken)
    {
        while (true)
        {
            Task signalTask;
            lock (_bufferLock)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                if (_pendingTriggers.Count > 0)
                {
                    return;
                }

                signalTask = _signalTcs.Task;
            }

            try
            {
                await signalTask.WaitAsync(effectiveToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && !callerToken.IsCancellationRequested)
            {
                throw new ObjectDisposedException(nameof(CognitiveInbox));
            }
        }
    }

    /// <summary>
    /// 执行真实时间滑动防抖等待循环：每次新事件入队自动顺延 <see cref="CognitiveInboxOptions.DebounceWindow"/>，
    /// 总等待时长严格不超过自首条事件起算的 <see cref="CognitiveInboxOptions.MaxBatchWait"/>，且收到 <c>bypassDebounce</c> 信号立即退出。
    /// </summary>
    /// <param name="effectiveToken">合并了外部取消令牌与内部销毁令牌的联动取消令牌。</param>
    /// <param name="callerToken">调用方原始取消令牌。</param>
    /// <returns>表示防抖合并窗口结束的异步任务。</returns>
    private async Task WaitSlidingDebounceWindowAsync(CancellationToken effectiveToken, CancellationToken callerToken)
    {
        while (true)
        {
            TimeSpan sleepDuration;
            Task signalTask;

            lock (_bufferLock)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);

                if (_bypassDebounceRequested)
                {
                    return;
                }

                var nowMono = Stopwatch.GetTimestamp();
                var elapsedSinceFirst = Stopwatch.GetElapsedTime(_firstTriggerMonoTimestamp, nowMono);
                var elapsedSinceLast = Stopwatch.GetElapsedTime(_lastTriggerMonoTimestamp, nowMono);

                var remainingMaxWait = _options.MaxBatchWait - elapsedSinceFirst;
                var remainingDebounce = _options.DebounceWindow - elapsedSinceLast;

                if (remainingMaxWait <= TimeSpan.Zero || remainingDebounce <= TimeSpan.Zero)
                {
                    return;
                }

                sleepDuration = remainingDebounce <= remainingMaxWait ? remainingDebounce : remainingMaxWait;
                signalTask = _signalTcs.Task;
            }

            using var timerCts = CancellationTokenSource.CreateLinkedTokenSource(effectiveToken);
            var delayTask = Task.Delay(sleepDuration, timerCts.Token);
            var completed = await Task.WhenAny(signalTask, delayTask).ConfigureAwait(false);

            if (completed == signalTask)
            {
                await timerCts.CancelAsync().ConfigureAwait(false);
                if (_disposeCts.IsCancellationRequested && !callerToken.IsCancellationRequested)
                {
                    throw new ObjectDisposedException(nameof(CognitiveInbox));
                }

                callerToken.ThrowIfCancellationRequested();
            }
            else
            {
                try
                {
                    await delayTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && !callerToken.IsCancellationRequested)
                {
                    throw new ObjectDisposedException(nameof(CognitiveInbox));
                }
            }
        }
    }

    /// <summary>
    /// 在内部缓冲区锁内原子排空所有待合并唤醒事件与待阅积压通知，随后在锁外组合主槽持续进程快照生成 <see cref="WakeupBatch"/>。
    /// </summary>
    /// <returns>构建完成的不可变认知唤醒批次包。</returns>
    private WakeupBatch DrainAndBuildBatch()
    {
        FactEvent[] triggerSnapshot;
        DeferredNotice[] deferredSnapshot;

        lock (_bufferLock)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);

            triggerSnapshot = [.. _pendingTriggers];
            _pendingTriggers.Clear();

            deferredSnapshot = _deferredNotices.Count == 0 ? [] : [.. _deferredNotices];
            _deferredNotices.Clear();

            _bypassDebounceRequested = false;
            _firstTriggerMonoTimestamp = 0;
            _lastTriggerMonoTimestamp = 0;
        }

        var containsHardPreempt = false;
        var maxUrgency = 0.0;
        foreach (var evt in triggerSnapshot)
        {
            if (evt.WakeupLevel == WakeupLevel.HardPreempt)
            {
                containsHardPreempt = true;
            }

            if (evt.Urgency > maxUrgency)
            {
                maxUrgency = evt.Urgency;
            }
        }

        var activeOrSuspendedSpan = _spanManager.GetActiveSpan(SpanDefaults.PrimaryMutexGroup);
        var wakeupSimTime = _clock.Now;

        return new WakeupBatch(
            BatchId: Guid.NewGuid().ToString("N"),
            WakeupSimTime: wakeupSimTime,
            ContainsHardPreempt: containsHardPreempt,
            MaxUrgency: maxUrgency,
            TriggerEvents: triggerSnapshot,
            DrainedDeferredNotices: deferredSnapshot,
            ActiveOrSuspendedSpan: activeOrSuspendedSpan);
    }

    /// <summary>
    /// 遍历当前所有未终结持续进程槽，凡仍处于 <see cref="SpanStatus.SuspendedSoft"/> 状态的进程一律自动调用恢复原语继续计时。
    /// </summary>
    /// <param name="resumeNote">写入恢复生命周期事件的原因备注文本。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>表示自动恢复扫描与执行完成的异步任务。</returns>
    private async Task AutoResumeSuspendedSpansAsync(string resumeNote, CancellationToken cancellationToken)
    {
        var activeSpans = _spanManager.GetAllActiveSpans();
        foreach (var span in activeSpans)
        {
            if (span.Status == SpanStatus.SuspendedSoft)
            {
                await _spanManager.ResumeSpanAsync(
                    span.MutexGroup,
                    resumeNote,
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 由内部租约实例在完成回合或释放兜底时调用：复位在途标志并安全归还 Single-Flight 信号量许可。
    /// </summary>
    private void ReleaseTurnLease()
    {
        Volatile.Write(ref _turnLeaseActive, 0);
        SafeReleaseSingleFlightGate();
    }

    /// <summary>
    /// 安全释放 <see cref="_singleFlightGate"/> 信号量（若外层 <see cref="CognitiveInbox"/> 已先行释放则静默容错）。
    /// </summary>
    private void SafeReleaseSingleFlightGate()
    {
        try
        {
            _singleFlightGate.Release();
        }
        catch (ObjectDisposedException)
        {
            // 若邮箱实例在租约释放前已被 Dispose，则忽略已销毁信号量的释放异常
        }
    }

    /// <summary>
    /// 创建一个强制异步延续执行的条件信号源，确保生产者调用 <c>EnqueueApprovedWakeup</c> 时绝不会被消费者后续逻辑同步借用线程。
    /// </summary>
    /// <returns>配置了 <see cref="TaskCreationOptions.RunContinuationsAsynchronously"/> 的信号源实例。</returns>
    private static TaskCompletionSource<bool> CreateSignalSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// <see cref="ICognitiveTurnLease"/> 的内部单飞租约实现：负责回合末挂起进程自动恢复、回合回执事件广播与幂等锁释放。
    /// </summary>
    private sealed class CognitiveTurnLease : ICognitiveTurnLease
    {
        /// <summary>租约刚签发、尚未提交且未释放的活跃状态码。</summary>
        private const int LeaseStateActive = 0;

        /// <summary>租约已进入或完成 <see cref="CompleteTurnAsync"/> 正常提交流程的状态码。</summary>
        private const int LeaseStateCompleted = 1;

        /// <summary>租约未经提交直接通过 <see cref="DisposeAsync"/> 兜底释放的状态码。</summary>
        private const int LeaseStateDisposed = 2;

        /// <summary>所属父级认知邮箱实例引用。</summary>
        private readonly CognitiveInbox _owner;

        /// <summary>本回合独占持有的唤醒上下文批次包。</summary>
        private readonly WakeupBatch _batch;

        /// <summary>通过 CAS 原子转换保证锁仅释放一次的三态生命周期标记。</summary>
        private int _leaseState = LeaseStateActive;

        /// <summary>
        /// 构造绑定至当前唤醒批次的单飞认知回合租约。
        /// </summary>
        /// <param name="owner">签发本租约的认知邮箱实例。</param>
        /// <param name="batch">本回合合并封帧生成的唤醒批次数据。</param>
        public CognitiveTurnLease(CognitiveInbox owner, WakeupBatch batch)
        {
            _owner = owner;
            _batch = batch;
        }

        /// <summary>本轮认知回合独占处理的合并唤醒批次数据包。</summary>
        /// <remarks>只读批次快照引用。</remarks>
        public WakeupBatch Batch => _batch;

        /// <summary>
        /// 提交本轮认知产出报告：自动恢复所有仍处于软挂起态的持续进程，广播 <see cref="KernelTopics.TurnCompleted"/> 事件并释放单飞锁。
        /// </summary>
        /// <remarks>同一租约实例仅允许提交一次，重复调用将抛出 <see cref="InvalidOperationException"/>。</remarks>
        /// <param name="report">本轮 LLM 推理独白与动作执行结果摘要。</param>
        /// <param name="cancellationToken">异步取消令牌。</param>
        /// <returns>表示回合收尾完成的异步任务。</returns>
        public async Task CompleteTurnAsync(CognitiveTurnReport report, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(report);

            if (Interlocked.CompareExchange(ref _leaseState, LeaseStateCompleted, LeaseStateActive) != LeaseStateActive)
            {
                throw new InvalidOperationException("当前单飞认知回合租约已完成提交或已被释放，严禁重复调用 CompleteTurnAsync。");
            }

            try
            {
                // 步骤 1：落地挂起默认自动恢复防呆语义——凡本回合结束时仍处于 SuspendedSoft 态的进程一律自动恢复运行
                await _owner.AutoResumeSuspendedSpansAsync(DefaultAutoResumeNote, cancellationToken).ConfigureAwait(false);

                // 步骤 2：向事实总线发布 kernel.turn.completed 回执事件，供记忆与统计插件无感沉淀本轮独白与动作
                var payload = new Dictionary<string, object?>(1, StringComparer.Ordinal)
                {
                    [TurnReportPayloadKey] = report
                };

                var causationId = string.IsNullOrWhiteSpace(report.TurnId)
                    ? _batch.BatchId
                    : report.TurnId;

                var turnCompletedEvent = new FactEvent(
                    source: NamespaceId.Kernel,
                    topic: KernelTopics.TurnCompleted,
                    simTime: _owner._clock.Now,
                    wakeupLevel: WakeupLevel.None,
                    urgency: 0.0,
                    isVisibleToAi: true,
                    aiSummary: report.InnerMonologue ?? string.Empty,
                    payload: payload,
                    causationId: causationId);

                await _owner._eventBus.PublishAsync(turnCompletedEvent, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // 步骤 3：无论广播过程中是否发生取消或异常，均确保归还 Single-Flight 锁以防系统永久死锁
                _owner.ReleaseTurnLease();
            }
        }

        /// <summary>
        /// 异步兜底释放租约：若调用方因异常中断未调用 <see cref="CompleteTurnAsync"/>，自动恢复挂起进程（不发布完成回执）并安全归还 Single-Flight 锁。
        /// </summary>
        /// <remarks>保证网络异常或推理崩溃绝不会导致持续进程永久卡在 <see cref="SpanStatus.SuspendedSoft"/> 或单飞锁死锁。</remarks>
        /// <returns>异步清理完成的 <see cref="ValueTask"/>。</returns>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.CompareExchange(ref _leaseState, LeaseStateDisposed, LeaseStateActive) != LeaseStateActive)
            {
                return;
            }

            try
            {
                await _owner.AutoResumeSuspendedSpansAsync(FaultDisposeAutoResumeNote, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                // 异常销毁路径吞吐底层恢复异常，确保 finally 必然释放 Single-Flight 信号量
            }
            finally
            {
                _owner.ReleaseTurnLease();
            }
        }
    }
}
