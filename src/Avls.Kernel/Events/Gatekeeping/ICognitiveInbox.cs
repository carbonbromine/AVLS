// ============================================================================
// 模块分层：Layer 2 - 唤醒仲裁与单飞邮箱接口层 (Avls.Kernel.Events.Gatekeeping)
// 文件职责：定义单飞认知租约 (ICognitiveTurnLease) 与事件防抖合并邮箱 (ICognitiveInbox)，
//           保证同一时刻绝对只有一个 LLM 决策回合在运行，并在回合收尾时执行挂起进程自动恢复。
// ============================================================================

using Avls.Kernel.Events.Contracts;

namespace Avls.Kernel.Events.Gatekeeping;

/// <summary>
/// 表示单飞认知循环（Single-Flight Cognitive Loop）独占持有的单轮决策租约句柄。
/// </summary>
/// <remarks>
/// 在当前租约调用 <see cref="CompleteTurnAsync"/> 或被释放（<see cref="IAsyncDisposable.DisposeAsync"/>）之前，
/// 新到达的唤醒事件只会在邮箱缓冲区内排队合并，绝不会并发启动第二个 LLM 推理回合。
/// </remarks>
public interface ICognitiveTurnLease : IAsyncDisposable
{
    /// <summary>获取当前认知回合待处理的合并唤醒批次数据包。</summary>
    WakeupBatch Batch { get; }

    /// <summary>
    /// 正常提交本轮 LLM 思考独白与动作结果：
    /// <list type="number">
    ///   <item><description>检查是否存在仍处于 <see cref="SpanStatus.SuspendedSoft"/> 的挂起进程（即 LLM 本轮未中断也未替换原进程），若有则自动将其恢复为 <see cref="SpanStatus.Active"/>；</description></item>
    ///   <item><description>在事实总线上广播 <see cref="KernelTopics.TurnCompleted"/> 反向回执事件；</description></item>
    ///   <item><description>释放单飞锁，允许下一批排队唤醒帧进入认知引擎。</description></item>
    /// </list>
    /// </summary>
    /// <param name="report">本轮认知产出报告。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    Task CompleteTurnAsync(CognitiveTurnReport report, CancellationToken cancellationToken = default);
}

/// <summary>
/// 定义防抖合并与单飞门控认知邮箱契约。
/// </summary>
public interface ICognitiveInbox
{
    /// <summary>获取当前待阅积压通知缓冲区（被高屏障进程静默挡下的低优通知）中的未读条数。</summary>
    int DeferredNoticeCount { get; }

    /// <summary>获取当前已在唤醒合并窗口排队、尚未封帧提取的获批直接唤醒事件条数。</summary>
    int PendingWakeupCount { get; }

    /// <summary>指示当前是否已有正在执行中的单飞认知回合租约。</summary>
    bool IsTurnInFlight { get; }

    /// <summary>
    /// 将一条已通过唤醒屏障仲裁的事件投入唤醒合并窗口。
    /// </summary>
    /// <param name="approvedWakeupEvent">获准唤醒认知的事实事件。</param>
    /// <param name="bypassDebounce">若为 <see langword="true"/>（如硬抢占事件），则立即截断防抖等待窗口尽早封帧。</param>
    void EnqueueApprovedWakeup(FactEvent approvedWakeupEvent, bool bypassDebounce = false);

    /// <summary>
    /// 将一条未达到当前持续进程唤醒屏障的低紧迫度可见事件暂存至待阅积压缓冲区。
    /// </summary>
    /// <param name="deferredEvent">被屏障静默拦截的事实事件。</param>
    /// <param name="blockedBySpanId">拦截该事件的活跃持续进程 ID。</param>
    void AddDeferredNotice(FactEvent deferredEvent, string blockedBySpanId);

    /// <summary>
    /// 异步等待下一个防抖合并封帧完成且单飞锁空闲的认知唤醒租约。
    /// </summary>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>独占持有的单轮认知租约 <see cref="ICognitiveTurnLease"/>。</returns>
    Task<ICognitiveTurnLease> AcquireNextTurnAsync(CancellationToken cancellationToken = default);
}
