// ============================================================================
// 模块分层：Layer 1 - 事件系统不可变契约层 (Avls.Kernel.Events.Contracts)
// 文件职责：定义内核托管的抽象持续进程槽（Span）启动请求、只读运行态快照及
//           随生命周期事件（started/pulse/suspended/resumed/completed/interrupted）
//           附带的标准载荷常量键与强类型视图，确保业务插件能精准执行全额或早退结算。
// ============================================================================

using System.Collections.Frozen;
using Avls.Kernel.Common;

namespace Avls.Kernel.Events.Contracts;

/// <summary>
/// 定义持续进程槽（Span）相关的内核级默认常量与标准载荷键名。
/// </summary>
public static class SpanDefaults
{
    /// <summary>默认的主身体/注意力互斥槽组名（同一时刻仅允许存在 1 个活跃主进程，如上班、睡觉或坐车）。</summary>
    public const string PrimaryMutexGroup = "primary";

    /// <summary>默认脉冲派发周期（每 1.0 模拟分钟派发一次 <c>kernel.span.pulse</c>）。</summary>
    public const double DefaultPulseIntervalMinutes = 1.0;

    /// <summary>持续进程自然完成时派发的 <c>kernel.span.completed</c> 默认软唤醒紧迫度。</summary>
    public const double DefaultCompletionUrgency = 0.72;

    /// <summary>内核在 <c>kernel.span.*</c> 生命周期事件的 <see cref="FactEvent.Payload"/> 中存入强类型详情对象的标准键名。</summary>
    public const string LifecycleDetailPayloadKey = "span_detail";
}

/// <summary>
/// 表示业务插件请求微内核开启并托管一段跨时间持续进程（Span）的参数描述包。
/// </summary>
public sealed record SpanStartRequest
{
    /// <summary>获取发起并拥有该持续进程的插件命名空间（如 <c>economy</c>）。</summary>
    public required NamespaceId Owner { get; init; }

    /// <summary>获取插件内部的进程类别标识（如 <c>"office_work"</c>、<c>"night_sleep"</c>）。</summary>
    public required string SpanType { get; init; }

    /// <summary>获取供 Prompt 骨架直接展示的人类可读当前活动标题（如 <c>"在公司工位写代码上班"</c>）。</summary>
    public required string DisplayTitle { get; init; }

    /// <summary>获取原计划持续总时长（单位：模拟分钟，必须严格大于 0，例如上班 4 小时为 <c>240.0</c>）。</summary>
    public required double PlannedMinutes { get; init; }

    /// <summary>
    /// 获取软中断唤醒屏障分值（区间 <c>[0.0, 1.0]</c>，默认 <c>0.55</c>）。
    /// 紧迫度低于此阈值的普通软唤醒事件不会打断当前进程，而是静默进入待阅积压队列。
    /// </summary>
    public double WakeupBarrier { get; init; } = 0.55;

    /// <summary>获取进程正常到达计划时长结束时触发 <c>kernel.span.completed</c> 唤醒的紧迫度（默认 <c>0.72</c>）。</summary>
    public double CompletionWakeupUrgency { get; init; } = SpanDefaults.DefaultCompletionUrgency;

    /// <summary>获取脉冲事件派发周期（单位：模拟分钟，默认 <c>1.0</c> 分钟）。</summary>
    public double PulseIntervalMinutes { get; init; } = SpanDefaults.DefaultPulseIntervalMinutes;

    /// <summary>获取所属互斥组名称（默认 <see cref="SpanDefaults.PrimaryMutexGroup"/>）。同组内启动新进程将自动顶替旧进程。</summary>
    public string MutexGroup { get; init; } = SpanDefaults.PrimaryMutexGroup;

    /// <summary>获取可选语义标签集合（将自动附加至该进程派发的脉冲与结束事件上，供其他插件无耦合监听副作用）。</summary>
    public IReadOnlyCollection<string>? SemanticTags { get; init; }

    /// <summary>
    /// 获取由插件附带的私有盲盒上下文（如班次编号、时薪快照）。
    /// 内核对其内容完全失明，仅以只读冻结字典形式保管并在每次脉冲及结束/中断事件中原样带回给插件。
    /// </summary>
    public IReadOnlyDictionary<string, object?>? OpaqueContext { get; init; }
}

/// <summary>
/// 表示持续进程槽（Span）在某一时刻的不可变运行态快照（供外部观测、条件门控与事件回传安全读取）。
/// </summary>
public sealed record SpanSnapshot
{
    /// <summary>获取该持续进程实例的全局唯一 ID。</summary>
    public required string SpanId { get; init; }

    /// <summary>获取拥有该进程的插件命名空间。</summary>
    public required NamespaceId Owner { get; init; }

    /// <summary>获取插件定义的进程类型标识。</summary>
    public required string SpanType { get; init; }

    /// <summary>获取人类可读的进程状态展示标题。</summary>
    public required string DisplayTitle { get; init; }

    /// <summary>获取占用的互斥组名称。</summary>
    public required string MutexGroup { get; init; }

    /// <summary>获取启动时的模拟世界时间。</summary>
    public required DateTimeOffset StartedSimAt { get; init; }

    /// <summary>获取初始预计完成的模拟世界时间（若中途曾挂起冻结，实际完成时刻将顺延）。</summary>
    public required DateTimeOffset PlannedEndSimAt { get; init; }

    /// <summary>获取原计划总持续分钟数。</summary>
    public required double PlannedMinutes { get; init; }

    /// <summary>获取截至当前快照时刻已实际有效推进的分钟数（挂起冻结期间不计入有效推进时长）。</summary>
    public required double ElapsedMinutes { get; init; }

    /// <summary>获取剩余尚需推进的分钟数（最小为 <c>0.0</c>）。</summary>
    public double RemainingMinutes => Math.Max(0.0, PlannedMinutes - ElapsedMinutes);

    /// <summary>获取完成进度比例（区间 <c>[0.0, 1.0]</c>）。</summary>
    public double ProgressRatio => PlannedMinutes <= 0 ? 1.0 : Math.Clamp(ElapsedMinutes / PlannedMinutes, 0.0, 1.0);

    /// <summary>获取脉冲派发间隔（模拟分钟）。</summary>
    public required double PulseIntervalMinutes { get; init; }

    /// <summary>获取软中断唤醒屏障阈值。</summary>
    public required double WakeupBarrier { get; init; }

    /// <summary>获取自然完成时的唤醒紧迫度。</summary>
    public required double CompletionWakeupUrgency { get; init; }

    /// <summary>获取当前所处的生命周期状态。</summary>
    public required SpanStatus Status { get; init; }

    /// <summary>获取附加的抽象语义标签只读集合。</summary>
    public required FrozenSet<string> SemanticTags { get; init; }

    /// <summary>获取插件私有只读冻结上下文盲盒。</summary>
    public required IReadOnlyDictionary<string, object?> OpaqueContext { get; init; }
}

/// <summary>
/// 封装在 <c>kernel.span.*</c> 系列生命周期事件载荷中的标准详情记录，方便所属插件直接提取精确耗时与中断原因做业务结算。
/// </summary>
/// <param name="Span">触发本次生命周期转换时的最新进程快照。</param>
/// <param name="DeltaMinutes">对于 <c>pulse</c> 事件，表示距离上一次脉冲新增推进的分钟数；其余事件为 <c>0</c>。</param>
/// <param name="InterruptMode">仅当事件为 <c>kernel.span.interrupted</c> 时非空，指明四种具体中断成因。</param>
/// <param name="ExitTag">当插件通过专属工具优雅早退（<see cref="Contracts.InterruptMode.PluginGraceful"/>）时传入的退出子标签（如 <c>"sick_leave"</c>）。</param>
/// <param name="Reason">中断、挂起或恢复的说明原因文本。</param>
/// <param name="SupersededBy">当因互斥冲突自动顶替（<see cref="Contracts.InterruptMode.MutexSuperseded"/>）时，记录新进程标识（格式 <c>"ns.type"</c>）。</param>
public sealed record SpanLifecycleEventData(
    SpanSnapshot Span,
    double DeltaMinutes = 0.0,
    InterruptMode? InterruptMode = null,
    string ExitTag = "",
    string Reason = "",
    string? SupersededBy = null);
