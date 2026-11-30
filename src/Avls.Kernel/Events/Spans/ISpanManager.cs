// ============================================================================
// 模块分层：Layer 2 - 持续进程槽控制接口层 (Avls.Kernel.Events.Spans)
// 文件职责：定义微内核托管跨时间持续进程（Span，如上班、睡眠、旅途）的状态机接口，
//           涵盖启动、互斥自动顶替、周期脉冲推进、软中断冻结恢复、优雅早退、
//           通用强退与不可抗力硬抢占全套控制原语。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;

namespace Avls.Kernel.Events.Spans;

/// <summary>
/// 定义微内核持续进程槽（Span）生命周期管理器契约。
/// </summary>
public interface ISpanManager
{
    /// <summary>
    /// 获取指定互斥槽组（默认为主槽 <see cref="SpanDefaults.PrimaryMutexGroup"/>）上当前活跃或挂起中的进程快照；若空闲则返回 <see langword="null"/>。
    /// </summary>
    /// <param name="mutexGroup">互斥槽组名称。</param>
    /// <returns>当前只读 <see cref="SpanSnapshot"/> 或 <see langword="null"/>。</returns>
    SpanSnapshot? GetActiveSpan(string mutexGroup = SpanDefaults.PrimaryMutexGroup);

    /// <summary>
    /// 获取所有互斥槽组中当前未终结（处于 <see cref="SpanStatus.Active"/> 或 <see cref="SpanStatus.SuspendedSoft"/>）的全部进程快照列表。
    /// </summary>
    /// <returns>只读进程快照集合。</returns>
    IReadOnlyList<SpanSnapshot> GetAllActiveSpans();

    /// <summary>
    /// 启动一段新的持续进程：若同一 <see cref="SpanStartRequest.MutexGroup"/> 上已存在未结束的旧进程，
    /// 内核将<b>自动先行以 <see cref="InterruptMode.MutexSuperseded"/> 模式终结旧进程并同步广播中断结算事件</b>，
    /// 然后再正式激活新进程并广播 <see cref="KernelTopics.SpanStarted"/>。
    /// </summary>
    /// <param name="request">持续进程启动参数包。</param>
    /// <param name="causationEventId">可选触发本次启动的上游事件 ID。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>新建并处于 <see cref="SpanStatus.Active"/> 状态的进程快照。</returns>
    Task<SpanSnapshot> StartSpanAsync(
        SpanStartRequest request,
        string? causationEventId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 随模拟时钟向前推进所有处于 <see cref="SpanStatus.Active"/> 状态的持续进程（处于 <see cref="SpanStatus.SuspendedSoft"/> 冻结态的进程不累加时长）：
    /// 按周期派发 <see cref="KernelTopics.SpanPulse"/>，并在达到计划总时长时自动转为 <see cref="SpanStatus.Completed"/> 并派发 <see cref="KernelTopics.SpanCompleted"/> 唤醒事件。
    /// </summary>
    /// <param name="deltaMinutes">本次推进的正向模拟分钟数。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    Task AdvanceTimeAsync(double deltaMinutes, CancellationToken cancellationToken = default);

    /// <summary>
    /// 将指定互斥槽上正在运行的 <see cref="SpanStatus.Active"/> 进程临时冻结为 <see cref="SpanStatus.SuspendedSoft"/> 待裁决状态，
    /// 并广播 <see cref="KernelTopics.SpanSuspended"/> 内部事件（通常在软中断唤醒 LLM 时由唤醒仲裁器自动调用）。
    /// </summary>
    /// <param name="mutexGroup">目标互斥槽组名。</param>
    /// <param name="triggeringEvent">引发本次冻结评估的外部软唤醒事件。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>冻结后的进程快照；若该槽原本无运行中进程则返回 <see langword="null"/>。</returns>
    Task<SpanSnapshot?> SuspendForDecisionAsync(
        string mutexGroup,
        FactEvent triggeringEvent,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 将处于 <see cref="SpanStatus.SuspendedSoft"/> 挂起态的持续进程恢复为 <see cref="SpanStatus.Active"/> 继续计时，
    /// 并广播 <see cref="KernelTopics.SpanResumed"/>（既可由 LLM 显式调用 <c>kernel__resume_span</c> 触发，也会在回合结束未中断时由内核自动兜底调用）。
    /// </summary>
    /// <param name="mutexGroup">目标互斥槽组名。</param>
    /// <param name="note">恢复备注说明。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>恢复后的进程快照；若该槽不处于挂起态则返回 <see langword="null"/>。</returns>
    Task<SpanSnapshot?> ResumeSpanAsync(
        string mutexGroup = SpanDefaults.PrimaryMutexGroup,
        string? note = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 供所属业务插件在专属语义结束工具（如“请病假早退”）内部调用的优雅终结接口：
    /// 校验调用方命名空间与进程所有者一致后，以 <see cref="InterruptMode.PluginGraceful"/> 模式终结进程并广播 <see cref="KernelTopics.SpanInterrupted"/>。
    /// </summary>
    /// <param name="callerNamespace">发起结束请求的插件命名空间（必须等于进程的 <c>Owner</c>，否则抛越权异常）。</param>
    /// <param name="spanId">要优雅终结的目标进程 ID。</param>
    /// <param name="exitTag">插件自定义语义子标签（如 <c>"sick_leave"</c>），将原样回传给结算监听器。</param>
    /// <param name="reason">结束原因描述。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>终结后的进程快照；若指定进程已不存在则返回 <see langword="null"/>。</returns>
    Task<SpanSnapshot?> TerminateGracefullyAsync(
        NamespaceId callerNamespace,
        string spanId,
        string exitTag,
        string reason,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 对应内核通用保底原语 <c>kernel__interrupt_span</c>：当 LLM 不走插件专属工具而直接强行打断当前进程时，
    /// 以 <see cref="InterruptMode.LlmAbrupt"/> 模式终结进程并广播 <see cref="KernelTopics.SpanInterrupted"/>。
    /// </summary>
    /// <param name="mutexGroup">要打断的互斥槽组名（默认主槽）。</param>
    /// <param name="reason">LLM 给出的强行中断原因。</param>
    /// <param name="causationEventId">可选上游因果事件 ID。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>终结后的进程快照；若当前槽位空闲则返回 <see langword="null"/>。</returns>
    Task<SpanSnapshot?> InterruptAbruptlyAsync(
        string mutexGroup = SpanDefaults.PrimaryMutexGroup,
        string reason = "",
        string? causationEventId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 对应硬中断通道（<see cref="WakeupLevel.HardPreempt"/>，如突发昏迷休克）：
    /// 内核无需询问 LLM，立即以 <see cref="InterruptMode.HardPreempt"/> 模式强制终结目标互斥组（或全部互斥组）上的活跃进程，
    /// 并同步完成 <see cref="KernelTopics.SpanInterrupted"/> 广播结算。
    /// </summary>
    /// <param name="hardPreemptEvent">触发本次强制抢占的不可抗力事件。</param>
    /// <param name="targetMutexGroup">指定抢占的互斥槽组；若为 <see langword="null"/> 则强制终结所有活跃槽位。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>本次被强制终结的所有进程快照列表。</returns>
    Task<IReadOnlyList<SpanSnapshot>> PreemptHardAsync(
        FactEvent hardPreemptEvent,
        string? targetMutexGroup = null,
        CancellationToken cancellationToken = default);
}
