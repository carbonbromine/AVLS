// ============================================================================
// 模块分层：A0 生活领域纯数据契约层 - 活动状态枚举 (Avls.Life.Core.Activities)
// 文件职责：定义活动生命周期（ActivityLifecycle）与领域执行模式（ExecutionMode）
//           两套正交枚举，明确表示“活动是否存在/终止”不等于“当前如何执行”。
// ============================================================================

namespace Avls.Life.Core.Activities;

/// <summary>
/// 定义活动（<see cref="ActivityState"/>）的领域生命周期阶段。
/// </summary>
/// <remarks>
/// <para>与 <see cref="ExecutionMode"/> 正交：阶段回答“活动处于创建、进行还是终结”，
/// 执行模式回答“进行中的活动当前如何参与资源与注意力”；不得由一者推断另一者。</para>
/// <para>本枚举只描述数据状态，不包含任何状态转换方法；A0 不实现行为状态机。</para>
/// </remarks>
public enum ActivityLifecycle
{
    /// <summary>
    /// 已创建但尚未开始执行；允许尚无启动时间。
    /// </summary>
    Created = 0,

    /// <summary>
    /// 正在参与生活演化；可处于任一 <see cref="ExecutionMode"/>，包括暂停模式。
    /// </summary>
    Ongoing = 1,

    /// <summary>
    /// 正常完成并保留历史；不代表资源仍被占用。
    /// </summary>
    Completed = 2,

    /// <summary>
    /// 被主动放弃并保留历史；与失败不同，不表示执行错误。
    /// </summary>
    Abandoned = 3,

    /// <summary>
    /// 因执行错误或不可满足条件而失败；不自动等同于取消其他活动。
    /// </summary>
    Failed = 4
}

/// <summary>
/// 定义活动在领域层的执行模式，用于表达前景、背景、降级与暂停，而非内核任务状态。
/// </summary>
/// <remarks>
/// <para>该枚举是 Life Core 领域状态，不是 Kernel Operation 生命周期；A0 不保存任何内核状态副本。</para>
/// <para>进行中的活动可携带任一已定义模式，非进行中没有当前模式；
/// A0 不做分配或模式切换。</para>
/// </remarks>
public enum ExecutionMode
{
    /// <summary>
    /// 前景模式：通常占用主要意识焦点；是否真正获得资源仍由后续分配计划决定。
    /// </summary>
    Foreground = 0,

    /// <summary>
    /// 背景模式：可在不主动聚焦的情况下并行推进；不默认夺取前景焦点。
    /// </summary>
    Background = 1,

    /// <summary>
    /// 降级模式：资源不足时以受限产出继续；具体产出率属于领域契约，不在 A0 定义。
    /// </summary>
    Degraded = 2,

    /// <summary>
    /// 暂停模式：保留活动身份与恢复资料，但无当前有效执行；不代表活动终结。
    /// </summary>
    Paused = 3
}
