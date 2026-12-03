// ============================================================================
// 模块分层：Layer 1 - 事件系统不可变契约层 (Avls.Kernel.Events.Contracts)
// 文件职责：集中定义事件唤醒级别、Maslow 紧迫度分层、持续进程槽（Span）状态、
//           双轨中断模式及匿名意图投票结果的强类型枚举定义。
// ============================================================================

namespace Avls.Kernel.Events.Contracts;

/// <summary>
/// 定义事实事件（<see cref="FactEvent"/>）对大模型认知引擎的唤醒意图级别。
/// </summary>
/// <remarks>
/// 对应定稿规范中的“内部流转 / 软中断唤醒 / 硬抢占中断”三级唤醒模型。
/// </remarks>
public enum WakeupLevel
{
    /// <summary>
    /// 仅在内核与各插件之间内部广播流转（如每分钟常规数值演化脉冲），绝不触发 LLM 认知唤醒。
    /// </summary>
    None = 0,

    /// <summary>
    /// 软唤醒候选（常规高优事件，如突发高烧、工作急信、完成一顿饭）：
    /// 需与当前活跃持续进程槽（Span）的唤醒屏障（<c>WakeupBarrier</c>）比大小；
    /// 通过屏障后仅将当前进程置为挂起待裁决态（<see cref="SpanStatus.SuspendedSoft"/>），由 LLM 自主决定去留。
    /// </summary>
    SoftWakeup = 1,

    /// <summary>
    /// 硬抢占强制唤醒（极端丧失行动能力或物理不可抗力级事件，如当场昏迷休克、场所强制停电清场）：
    /// 内核事件系统无需征求 LLM 同意，先直接强制中止当前持续进程并派发中断事件完成被动结算，
    /// 随后立即旁路防抖延迟唤醒 LLM 面对“原进程已被迫中断”的既成事实。
    /// </summary>
    HardPreempt = 2
}

/// <summary>
/// 定义环境感知项归属的马斯洛（Maslow）需求优先级层级，用于防止不同插件竞相虚报高紧迫度（紧迫度通胀）。
/// </summary>
public enum UrgencyTier
{
    /// <summary>
    /// 第 0 级：系统极端危机或强制中断级（有效紧迫度硬上限 <c>1.00</c>）。
    /// </summary>
    Critical = 0,

    /// <summary>
    /// 第 1 级：生理安全与生存刚需级，如严重饥饿、极度困倦、急性病痛（有效紧迫度硬上限 <c>0.95</c>）。
    /// </summary>
    Survival = 1,

    /// <summary>
    /// 第 2 级：社会契约与刚性职责级，如工作考勤、紧急公事、车票发车倒计时、房租到期（有效紧迫度硬上限 <c>0.85</c>）。
    /// </summary>
    Obligation = 2,

    /// <summary>
    /// 第 3 级：日常情感与人际社交级，如普通好友 IM 私聊、孤独感、情绪倾诉欲（有效紧迫度硬上限 <c>0.65</c>）。
    /// </summary>
    Affective = 3,

    /// <summary>
    /// 第 4 级：休闲娱乐与自发探索级，如无聊想刷短视频、出门逛街念头、非刚需网购欲（有效紧迫度硬上限 <c>0.45</c>）。
    /// </summary>
    Leisure = 4
}

/// <summary>
/// 表示内核托管的抽象持续进程槽（Span）所处的生命周期运行状态。
/// </summary>
public enum SpanStatus
{
    /// <summary>
    /// 正在随模拟时钟正常推进，按固定脉冲间隔接收 <c>kernel.span.pulse</c> 事件。
    /// </summary>
    Active = 0,

    /// <summary>
    /// 已被越过屏障的软中断事件临时冻结进度，正等待当前单飞认知回合中的 LLM 做出“继续或中断”裁决；
    /// 若本轮结束时 LLM 未中断且未启动互斥新进程，内核将自动将其恢复为 <see cref="Active"/>。
    /// </summary>
    SuspendedSoft = 1,

    /// <summary>
    /// 累计有效执行时长已达到计划时长（<c>ElapsedMinutes &gt;= PlannedMinutes</c>），自然圆满结束。
    /// </summary>
    Completed = 2,

    /// <summary>
    /// 在未达到原计划时长前因主动或被动原因中途终结，具体终结分类见 <see cref="InterruptMode"/>。
    /// </summary>
    Interrupted = 3
}

/// <summary>
/// 细分持续进程槽（Span）在未完成原计划时长而提前终结（<see cref="SpanStatus.Interrupted"/>）时的四种标准成因。
/// </summary>
/// <remarks>
/// 所属业务插件（如 <c>economy</c> 上班插件）可依据本枚举值实施差异化奖惩结算
/// （例如：<see cref="PluginGraceful"/> 请病假不扣信誉分，而 <see cref="LlmAbrupt"/> 直接走人按早退旷工扣罚）。
/// </remarks>
public enum InterruptMode
{
    /// <summary>
    /// 优雅语义结束：LLM 调用了所属插件提供的专属结束工具（如“向主管请病假提前下班”），由插件主动请求终结自身进程。
    /// </summary>
    PluginGraceful = 0,

    /// <summary>
    /// 通用强退中断：LLM 直接调用了内核常驻保底原语 <c>kernel__interrupt_span</c> 强行中止当前进程。
    /// </summary>
    LlmAbrupt = 1,

    /// <summary>
    /// 互斥槽自动顶替：LLM 未显式调用结束工具，而是直接启动了同一互斥组的另一个持续进程（如直接调“去急诊室”），
    /// 由内核自动先行终结旧进程以防死锁卡死。
    /// </summary>
    MutexSuperseded = 2,

    /// <summary>
    /// 不可抗力硬抢占：收到 <see cref="WakeupLevel.HardPreempt"/> 级突发事件（如急性昏迷休克），由内核在唤醒 LLM 前直接强制终止。
    /// </summary>
    HardPreempt = 3
}

/// <summary>
/// 表示匿名跨插件意图校验钩子（Intent Hook）第一阶段（Validate 只读投票阶段）的审批结论类别。
/// </summary>
public enum IntentVoteKind
{
    /// <summary>
    /// 同意放行本次匿名意图提案。
    /// </summary>
    Allow = 0,

    /// <summary>
    /// 一票否决本次匿名意图提案（将阻断后续第二阶段状态提交，并将否决原因退回发起插件与 LLM）。
    /// </summary>
    Veto = 1
}
