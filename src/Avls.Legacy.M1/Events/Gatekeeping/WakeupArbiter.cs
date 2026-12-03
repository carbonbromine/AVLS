// ============================================================================
// 模块分层：Layer 2C - 紧迫度防抖与认知门控层 (Avls.Kernel.Events.Gatekeeping)
// 文件职责：实现连接盲盒事实广播总线、持续进程槽状态机 (ISpanManager) 与单飞认知邮箱
//           (ICognitiveInbox) 的双轨唤醒仲裁器 (WakeupArbiter，实现 IWakeupArbiter)。
//           负责区分内部静默流转、软中断屏障比对（积压待阅 vs 冻结待裁决）以及不可抗力硬抢占强断通道。
// 边界约束：1. 严禁解析 FactEvent.Payload 中的任何具体业务键或自然语言词义；
//           2. 仅依据 WakeupLevel 枚举、Urgency 数值、IsVisibleToAi 标志、Topic 头与
//              主槽 SpanSnapshot.WakeupBarrier 阈值执行确定性门控分流；
//           3. 所有统计计数器均采用 Interlocked 原子指令维护，支持多线程无锁安全观测。
// ============================================================================

using Avls.Kernel.Events.Contracts;
using Avls.Kernel.Events.Spans;

namespace Avls.Kernel.Events.Gatekeeping;

/// <summary>
/// 微内核双轨唤醒仲裁器：衔接事实广播管道与单飞认知循环的核心门控枢纽（实现 <see cref="IWakeupArbiter"/>）。
/// </summary>
/// <remarks>
/// <para>三级唤醒分流协议：</para>
/// <list type="bullet">
///   <item><description><see cref="WakeupLevel.None"/>：纯后台事实流转事件（如常规分钟脉冲），直接忽略并返回 <see cref="WakeupRoutingAction.Ignored"/>，零认知唤醒开销。</description></item>
///   <item><description><see cref="WakeupLevel.HardPreempt"/>：极端不可抗力事件（如急性休克昏迷），无需征求 LLM 同意，先调用 <see cref="ISpanManager.PreemptHardAsync"/> 强制终结所有活跃持续进程完成被动结算，随后以 <c>bypassDebounce: true</c> 旁路防抖直通投入 <see cref="ICognitiveInbox"/>。</description></item>
///   <item><description><see cref="WakeupLevel.SoftWakeup"/>：常规高优候选事件，读取主互斥槽（<see cref="SpanDefaults.PrimaryMutexGroup"/>）当前进程快照：若存在活跃或已挂起进程且 <c>evt.Urgency &lt; activeSpan.WakeupBarrier</c>，则静默拦截并将对 AI 可见的事件转入待阅积压缓冲区；若主槽空闲或紧迫度达到/越过屏障，则在主槽处于 <see cref="SpanStatus.Active"/> 时先行将其冻结为 <see cref="SpanStatus.SuspendedSoft"/>（跳过刚结束该进程自身的 <see cref="KernelTopics.SpanCompleted"/> 事件），再投入防抖唤醒窗口。</description></item>
/// </list>
/// </remarks>
public sealed class WakeupArbiter : IWakeupArbiter
{
    /// <summary>
    /// 持续进程槽生命周期管理器，用于读取主槽唤醒屏障阈值、执行软中断挂起冻结及硬抢占强制终止。
    /// </summary>
    private readonly ISpanManager _spanManager;

    /// <summary>
    /// 单飞防抖合并认知邮箱，用于投递获批唤醒事件或暂存被屏障挡下的低优待阅通知。
    /// </summary>
    private readonly ICognitiveInbox _inbox;

    /// <summary>
    /// 累计通过屏障仲裁（含软唤醒放行与硬抢占直通）并压入认知邮箱的唤醒事件总数（通过 <see cref="Interlocked"/> 原子递增）。
    /// </summary>
    private long _approvedWakeupCount;

    /// <summary>
    /// 累计因低于主槽持续进程唤醒屏障而被拦截转入待阅积压队列的可见事件总数（通过 <see cref="Interlocked"/> 原子递增）。
    /// </summary>
    private long _deferredByBarrierCount;

    /// <summary>
    /// 累计触发 <see cref="WakeupLevel.HardPreempt"/> 硬抢占强制中断通道的事件总数（通过 <see cref="Interlocked"/> 原子递增）。
    /// </summary>
    private long _hardPreemptCount;

    /// <summary>
    /// 初始化 <see cref="WakeupArbiter"/> 实例并绑定持续进程槽管理器与单飞认知邮箱。
    /// </summary>
    /// <remarks>
    /// 仲裁器自身不持有重型锁资源，所有状态决策依托下游 <see cref="ISpanManager"/> 快照查询与 <see cref="ICognitiveInbox"/> 线程安全入队完成。
    /// </remarks>
    /// <param name="spanManager">持续进程槽管理器接口实例。</param>
    /// <param name="inbox">单飞防抖合并认知邮箱接口实例。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="spanManager"/> 或 <paramref name="inbox"/> 为 <see langword="null"/> 时抛出。</exception>
    public WakeupArbiter(ISpanManager spanManager, ICognitiveInbox inbox)
    {
        ArgumentNullException.ThrowIfNull(spanManager);
        ArgumentNullException.ThrowIfNull(inbox);

        _spanManager = spanManager;
        _inbox = inbox;
    }

    /// <summary>
    /// 自子系统启动以来累计获准进入认知邮箱唤醒窗口的事件总数（包含软唤醒放行与硬抢占直通事件）。
    /// </summary>
    /// <remarks>基于 <see cref="Interlocked.Read(ref readonly long)"/> 原子读取，非负单调递增，线程安全。</remarks>
    public long ApprovedWakeupCount => Interlocked.Read(ref _approvedWakeupCount);

    /// <summary>
    /// 自子系统启动以来因紧迫度低于主槽唤醒屏障而被拦截并静默转入待阅积压队列的可见事件总数。
    /// </summary>
    /// <remarks>仅统计 <see cref="FactEvent.IsVisibleToAi"/> 为 <see langword="true"/> 且实际写入积压队列的事件；线程安全。</remarks>
    public long DeferredByBarrierCount => Interlocked.Read(ref _deferredByBarrierCount);

    /// <summary>
    /// 自子系统启动以来累计触发 <see cref="WakeupLevel.HardPreempt"/> 强制中断与旁路直通唤醒的次数。
    /// </summary>
    /// <remarks>基于 <see cref="Interlocked.Read(ref readonly long)"/> 原子读取，非负单调递增，线程安全。</remarks>
    public long HardPreemptCount => Interlocked.Read(ref _hardPreemptCount);

    /// <summary>
    /// 评估一条候选事实事件的唤醒级别与紧迫度，联动持续进程槽执行屏障过滤、软挂起或硬抢占，并向认知邮箱执行对应投递，返回结构化路由回执。
    /// </summary>
    /// <remarks>
    /// 本方法完整实现 <see cref="IWakeupArbiter.EvaluateAndRouteAsync"/> 契约，供测试断言或需要审计具体门控动作与关联进程 ID 的调用方使用。
    /// </remarks>
    /// <param name="candidateEvent">待仲裁的不可变事实事件。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>包含最终路由动作类别（<see cref="WakeupRoutingAction"/>）与关联进程 ID 的 <see cref="WakeupRoutingDecision"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="candidateEvent"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当 <see cref="FactEvent.WakeupLevel"/> 为未定义枚举值时抛出。</exception>
    public async Task<WakeupRoutingDecision> EvaluateAndRouteAsync(
        FactEvent candidateEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidateEvent);
        cancellationToken.ThrowIfCancellationRequested();

        switch (candidateEvent.WakeupLevel)
        {
            case WakeupLevel.None:
                return new WakeupRoutingDecision(WakeupRoutingAction.Ignored, AffectedSpanId: null);

            case WakeupLevel.HardPreempt:
            {
                var preemptedSpans = await _spanManager
                    .PreemptHardAsync(candidateEvent, targetMutexGroup: null, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                Interlocked.Increment(ref _hardPreemptCount);
                Interlocked.Increment(ref _approvedWakeupCount);
                _inbox.EnqueueApprovedWakeup(candidateEvent, bypassDebounce: true);

                var firstPreemptedId = preemptedSpans.Count > 0 ? preemptedSpans[0].SpanId : null;
                return new WakeupRoutingDecision(WakeupRoutingAction.PreemptedHard, AffectedSpanId: firstPreemptedId);
            }

            case WakeupLevel.SoftWakeup:
            {
                var activeSpan = _spanManager.GetActiveSpan(SpanDefaults.PrimaryMutexGroup);
                var hasUnfinishedPrimarySpan = activeSpan is not null &&
                    (activeSpan.Status == SpanStatus.Active || activeSpan.Status == SpanStatus.SuspendedSoft);

                if (hasUnfinishedPrimarySpan && candidateEvent.Urgency < activeSpan!.WakeupBarrier)
                {
                    if (candidateEvent.IsVisibleToAi)
                    {
                        _inbox.AddDeferredNotice(candidateEvent, activeSpan.SpanId);
                        Interlocked.Increment(ref _deferredByBarrierCount);
                    }

                    return new WakeupRoutingDecision(WakeupRoutingAction.DeferredByBarrier, AffectedSpanId: activeSpan.SpanId);
                }

                string? affectedSpanId = null;
                if (activeSpan is not null)
                {
                    if (activeSpan.Status == SpanStatus.Active && !IsSpanCompletedForTargetSpan(candidateEvent, activeSpan))
                    {
                        var suspended = await _spanManager
                            .SuspendForDecisionAsync(activeSpan.MutexGroup, candidateEvent, cancellationToken)
                            .ConfigureAwait(false);
                        affectedSpanId = suspended?.SpanId ?? activeSpan.SpanId;
                    }
                    else if (activeSpan.Status == SpanStatus.SuspendedSoft)
                    {
                        affectedSpanId = activeSpan.SpanId;
                    }
                }

                Interlocked.Increment(ref _approvedWakeupCount);
                _inbox.EnqueueApprovedWakeup(candidateEvent, bypassDebounce: false);
                return new WakeupRoutingDecision(WakeupRoutingAction.EnqueuedSoftWakeup, AffectedSpanId: affectedSpanId);
            }

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(candidateEvent),
                    candidateEvent.WakeupLevel,
                    $"未知的事件唤醒意图级别：{candidateEvent.WakeupLevel}。");
        }
    }

    /// <summary>
    /// 对事实总线上流经的单条事件执行唤醒资格仲裁、持续进程冻结/抢占协同及认知邮箱投递（轻量无返回值快速入口）。
    /// </summary>
    /// <remarks>
    /// <para>分步仲裁机制：</para>
    /// <list type="number">
    ///   <item><description>若 <c>evt.WakeupLevel == WakeupLevel.None</c>，同步返回已完成 <see cref="ValueTask"/>，零堆内存分配；</description></item>
    ///   <item><description>若 <c>evt.WakeupLevel == WakeupLevel.HardPreempt</c>，异步调用 <c>PreemptHardAsync(evt, targetMutexGroup: null, ct)</c> 强断全部活跃持续进程完成中断结算，随后以 <c>bypassDebounce: true</c> 立即压入认知邮箱；</description></item>
    ///   <item><description>若 <c>evt.WakeupLevel == WakeupLevel.SoftWakeup</c>，查询主槽 <see cref="SpanDefaults.PrimaryMutexGroup"/> 快照：若主槽存在未终结进程（<see cref="SpanStatus.Active"/> 或 <see cref="SpanStatus.SuspendedSoft"/>）且 <c>evt.Urgency &lt; activeSpan.WakeupBarrier</c>，则拦截唤醒并在 <c>evt.IsVisibleToAi</c> 为真时调用 <see cref="ICognitiveInbox.AddDeferredNotice"/> 存入待阅积压队列；否则当主槽处于 <see cref="SpanStatus.Active"/>（且本事件不是刚结束该进程的 <see cref="KernelTopics.SpanCompleted"/> 事件）时先调用 <see cref="ISpanManager.SuspendForDecisionAsync"/> 挂起待裁决，最后以 <c>bypassDebounce: false</c> 压入认知邮箱。</description></item>
    /// </list>
    /// </remarks>
    /// <param name="evt">待仲裁的不可变事实事件信封。</param>
    /// <param name="ct">异步取消令牌。</param>
    /// <returns>表示异步仲裁、持续态挂起/抢占与入箱操作的 <see cref="ValueTask"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="evt"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当 <see cref="FactEvent.WakeupLevel"/> 为未定义枚举值时抛出。</exception>
    public ValueTask HandleWakeupCandidateAsync(FactEvent evt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);
        ct.ThrowIfCancellationRequested();

        if (evt.WakeupLevel == WakeupLevel.None)
        {
            return ValueTask.CompletedTask;
        }

        return AwaitRouteDecisionAsync(evt, ct);
    }

    /// <summary>
    /// 将非 <see cref="WakeupLevel.None"/> 的仲裁路由任务适配封装为 <see cref="ValueTask"/>。
    /// </summary>
    /// <param name="evt">待路由的候选唤醒事件。</param>
    /// <param name="ct">异步取消令牌。</param>
    /// <returns>异步执行结果句柄。</returns>
    private async ValueTask AwaitRouteDecisionAsync(FactEvent evt, CancellationToken ct)
    {
        _ = await EvaluateAndRouteAsync(evt, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 判断当前触发软唤醒的事件是否正是刚刚自然结束目标持续进程自身的 <see cref="KernelTopics.SpanCompleted"/> 事件。
    /// </summary>
    /// <remarks>
    /// 若主题为 <see cref="KernelTopics.SpanCompleted"/> 且因果关联 ID 为空（如单元测试合成事件）或等于当前主槽 <see cref="SpanSnapshot.SpanId"/>，
    /// 则说明该进程本身已完结，不应再对其发起冗余的软挂起调用；若来自其他后台槽位的完成事件，则仍正常冻结主槽。
    /// </remarks>
    /// <param name="evt">待判定的候选软唤醒事件。</param>
    /// <param name="activeSpan">当前主槽上的活跃进程快照。</param>
    /// <returns>若属于结束该进程自身的完成事件则返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    private static bool IsSpanCompletedForTargetSpan(FactEvent evt, SpanSnapshot activeSpan)
    {
        if (!string.Equals(evt.Topic, KernelTopics.SpanCompleted, StringComparison.Ordinal))
        {
            return false;
        }

        return evt.CausationId is null ||
               string.Equals(evt.CausationId, activeSpan.SpanId, StringComparison.Ordinal);
    }
}
