// ============================================================================
// 模块分层：Layer 2 - 唤醒仲裁与单飞邮箱接口层 (Avls.Kernel.Events.Gatekeeping)
// 文件职责：定义事实事件进入认知引擎前的三级唤醒路由裁决枚举 (WakeupRoutingAction)、
//           裁决结果值对象 (WakeupRoutingDecision) 与唤醒仲裁器契约 (IWakeupArbiter)。
//
// 仲裁机制说明：
//   唤醒仲裁器衔接盲盒事件总线（IFactEventBus）的唤醒出口、持续进程管理器（ISpanManager）
//   与单飞防抖认知邮箱（ICognitiveInbox），统一协调普通内部事件忽略、持续态屏障拦截暂存、
//   软唤醒冻结待决及不可抗力硬抢占直通四大核心分流路径。
// ============================================================================

using Avls.Kernel.Events.Contracts;

namespace Avls.Kernel.Events.Gatekeeping;

/// <summary>
/// 定义唤醒仲裁器对单条候选事实事件做出的最终门控路由动作类别。
/// </summary>
public enum WakeupRoutingAction
{
    /// <summary>
    /// 忽略唤醒：事件的 <see cref="FactEvent.WakeupLevel"/> 为 <see cref="WakeupLevel.None"/>，仅在插件间内部流转，不触碰认知层。
    /// </summary>
    Ignored = 0,

    /// <summary>
    /// 屏障拦截暂存：软唤醒事件的紧迫度低于主互斥槽当前活跃持续进程的唤醒屏障（<c>WakeupBarrier</c>），
    /// 被静默挡下（若对 AI 可见则转入待阅积压通知栏，待日后苏醒时一并合并呈现）。
    /// </summary>
    DeferredByBarrier = 1,

    /// <summary>
    /// 获准软唤醒入队：主槽空闲或紧迫度成功越过唤醒屏障，已将运行中的主槽进程临时冻结为待裁决态（<see cref="SpanStatus.SuspendedSoft"/>），
    /// 并将事件投入认知邮箱防抖合并窗口。
    /// </summary>
    EnqueuedSoftWakeup = 2,

    /// <summary>
    /// 硬抢占立即直通：收到 <see cref="WakeupLevel.HardPreempt"/> 不可抗力事件，内核已先行强制终结所有活跃持续进程完成被动结算，
    /// 并旁路防抖窗口立即唤醒认知引擎面对既成事实。
    /// </summary>
    PreemptedHard = 3
}

/// <summary>
/// 表示唤醒仲裁器完成一次事件门控评估与路由动作后的结构化裁决回执。
/// </summary>
/// <param name="Action">本次最终执行的唤醒门控路由动作。</param>
/// <param name="AffectedSpanId">受本次仲裁关联或影响的持续进程 ID（如拦截该事件的进程、被软中断冻结的主槽进程或首个被硬抢占终结的进程；无关联进程时为 <see langword="null"/>）。</param>
public readonly record struct WakeupRoutingDecision(
    WakeupRoutingAction Action,
    string? AffectedSpanId = null);

/// <summary>
/// 定义微内核认知唤醒门控仲裁器契约：负责比对事件紧迫度与持续进程屏障，协调进程挂起/硬抢占与认知邮箱投递。
/// </summary>
public interface IWakeupArbiter
{
    /// <summary>
    /// 评估一条候选事实事件的唤醒级别与紧迫度，联动持续进程槽执行屏障过滤、软挂起或硬抢占，并向认知邮箱执行对应投递。
    /// </summary>
    /// <param name="candidateEvent">待仲裁的不可变事实事件。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>描述最终路由动作及关联进程 ID 的 <see cref="WakeupRoutingDecision"/>。</returns>
    Task<WakeupRoutingDecision> EvaluateAndRouteAsync(
        FactEvent candidateEvent,
        CancellationToken cancellationToken = default);
}
