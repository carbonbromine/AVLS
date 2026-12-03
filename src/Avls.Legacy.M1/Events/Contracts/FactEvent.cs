// ============================================================================
// 模块分层：Layer 1 - 事件系统不可变契约层 (Avls.Kernel.Events.Contracts)
// 文件职责：定义微内核盲盒事件总线中流转的唯一事实事件信封 (FactEvent) 及内核
//           内置标准事件主题常量 (KernelTopics)。严格分离“内核可读标准信封头”
//           与“内核绝对失明的只读冻结业务载荷 (Payload)”。
// ============================================================================

using System.Collections.Frozen;
using Avls.Kernel.Common;

namespace Avls.Kernel.Events.Contracts;

/// <summary>
/// 定义微内核自身派发的纯基础设施生命周期标准事件主题常量（均归属于 <c>kernel.*</c> 命名空间）。
/// </summary>
/// <remarks>
/// 注意：此处不包含任何具体生活业务词汇（如金钱、健康、睡眠），仅表达时钟推进、抽象进程槽变迁、
/// 匿名意图提交与认知回合完成等纯粹机制事实。
/// </remarks>
public static class KernelTopics
{
    /// <summary>世界时钟全局脉冲主题（用于驱动各插件后台纯算术演化，不唤醒 LLM）。</summary>
    public const string WorldTick = "kernel.world.tick";

    /// <summary>
    /// <see cref="WorldTick"/> 全局脉冲事件载荷（<see cref="FactEvent.Payload"/>）中记录本次推进模拟分钟数（<see cref="double"/>）的标准键名。
    /// </summary>
    /// <remarks>键名固定为 <c>"delta_minutes"</c>，置于契约层以便各领域插件无需引用驱动器实现即可安全读取步长。</remarks>
    public const string WorldTickDeltaMinutesPayloadKey = "delta_minutes";

    /// <summary>持续进程槽（Span）正式启动事实主题。</summary>
    public const string SpanStarted = "kernel.span.started";

    /// <summary>持续进程槽（Span）运行期间按周期触发的增量脉冲事实主题。</summary>
    public const string SpanPulse = "kernel.span.pulse";

    /// <summary>持续进程槽（Span）因软中断事件越过屏障而被临时冻结挂起的事实主题。</summary>
    public const string SpanSuspended = "kernel.span.suspended";

    /// <summary>挂起中的持续进程槽（Span）经 LLM 显式或回合末默认恢复继续运行的事实主题。</summary>
    public const string SpanResumed = "kernel.span.resumed";

    /// <summary>持续进程槽（Span）达到原定计划时长自然圆满完成的事实主题。</summary>
    public const string SpanCompleted = "kernel.span.completed";

    /// <summary>持续进程槽（Span）在完成前中途终结（含优雅早退、强退、互斥顶替、硬抢占）的事实主题。</summary>
    public const string SpanInterrupted = "kernel.span.interrupted";

    /// <summary>两阶段匿名跨插件意图提案通过全员校验并成功完成第二阶段提交后的回执广播主题。</summary>
    public const string IntentCommitted = "kernel.intent.committed";

    /// <summary>感知项有效紧迫度向上跨越施密特触发器水位带（或冷却期满再次告警）的唤醒候选主题。</summary>
    public const string UrgencyCrossed = "kernel.urgency.crossed";

    /// <summary>单轮 LLM 认知思考与工具执行结束后的反向回执广播主题（供记忆等插件无感沉淀内心独白与流水）。</summary>
    public const string TurnCompleted = "kernel.turn.completed";
}

/// <summary>
/// 表示在内核事件总线上广播的不可变事实事件信封（Blind-Box Fact Event Envelope）。
/// </summary>
/// <remarks>
/// <para>架构红线约束（语义失明原则）：</para>
/// <list type="number">
///   <item><description>内核事件系统<b>仅允许</b>读取本类的标准信封头属性（如 <see cref="Topic"/>、<see cref="WakeupLevel"/>、<see cref="Urgency"/>、<see cref="AiSummary"/>）。</description></item>
///   <item><description>内核严禁读取或解析 <see cref="Payload"/> 字典内部的任何业务键名；<see cref="Payload"/> 在构造时自动转为 <see cref="FrozenDictionary{TKey,TValue}"/>，防止任一订阅插件在内存中篡改载荷污染其他订阅者。</description></item>
/// </list>
/// </remarks>
public sealed record FactEvent
{
    /// <summary>
    /// 获取事件的全局唯一标识符（默认采用无连字符 GUID 字符串）。
    /// </summary>
    public string EventId { get; }

    /// <summary>
    /// 获取引发当前事件的直接上游事件 ID 或持续进程 ID（用于构建完整的跨插件因果溯源链，根事件可为 <see langword="null"/>）。
    /// </summary>
    public string? CausationId { get; }

    /// <summary>
    /// 获取事件产生时的模拟世界精确时间戳（带显式世界时区偏移）。
    /// </summary>
    public DateTimeOffset SimTime { get; }

    /// <summary>
    /// 获取发出该事实事件的源命名空间标识（如 <c>health</c>、<c>economy</c> 或 <c>kernel</c>）。
    /// </summary>
    public NamespaceId Source { get; }

    /// <summary>
    /// 获取点分结构的路由主题字符串（如 <c>"health.acute_fever"</c>，必须以 <see cref="Source"/> 为前缀）。
    /// </summary>
    public string Topic { get; }

    /// <summary>
    /// 获取本事件对认知引擎的唤醒意图级别（内部流转 / 软唤醒评估 / 硬抢占中断）。
    /// </summary>
    public WakeupLevel WakeupLevel { get; }

    /// <summary>
    /// 获取无量纲事件紧迫度分值，严格收敛在区间 <c>[0.0, 1.0]</c> 内，供内核唤醒仲裁器与持续态屏障做纯数值比对。
    /// </summary>
    public double Urgency { get; }

    /// <summary>
    /// 指示本事件是否对 AI 主观意识可见（若为 <see langword="true"/>，唤醒帧拼装器与记忆插件可读取 <see cref="AiSummary"/>）。
    /// </summary>
    public bool IsVisibleToAi { get; }

    /// <summary>
    /// 获取面向 AI 第一人称视角的自然语言事件简述（例如 <c>"你突然感到胃部一阵剧痛，冷汗直流"</c>）。
    /// 内核将其视为不透明纯文本，仅在唤醒尾帧或待阅通知栏中原样嵌入。
    /// </summary>
    public string AiSummary { get; }

    /// <summary>
    /// 获取跨插件松散联动用的抽象语义标签集合（如 <c>"late_night"</c>、<c>"screen_time"</c>），实现发布方与订阅方零点名解耦。
    /// </summary>
    public FrozenSet<string> SemanticTags { get; }

    /// <summary>
    /// 获取只读冻结的业务黑盒载荷字典（内核绝对不解析其内容，原样投递给匹配的订阅插件）。
    /// </summary>
    public IReadOnlyDictionary<string, object?> Payload { get; }

    /// <summary>
    /// 构造并完整校验一条不可变 <see cref="FactEvent"/> 实例。
    /// </summary>
    /// <param name="source">发送方命名空间标识（必须有效且拥有 <paramref name="topic"/> 前缀所有权）。</param>
    /// <param name="topic">事件路由主题（格式如 <c>"&lt;source&gt;.&lt;event_name&gt;"</c>）。</param>
    /// <param name="simTime">发生时的模拟世界时间。</param>
    /// <param name="wakeupLevel">认知唤醒级别，默认 <see cref="WakeupLevel.None"/>。</param>
    /// <param name="urgency">紧迫度分值（超出 <c>[0.0, 1.0]</c> 将自动钳制，NaN 抛异常），默认 <c>0.0</c>。</param>
    /// <param name="isVisibleToAi">是否对 AI 意识与记忆流可见，默认当 <paramref name="wakeupLevel"/> 非 <see cref="WakeupLevel.None"/> 时应设为 <see langword="true"/>。</param>
    /// <param name="aiSummary">面向 AI 的自然语言摘要文本。</param>
    /// <param name="payload">可选业务黑盒载荷字典（内部将复制为不可变冻结字典）。</param>
    /// <param name="semanticTags">可选抽象语义标签集合。</param>
    /// <param name="causationId">可选上游因果事件或进程 ID。</param>
    /// <param name="eventId">可选显式事件 ID；为空时自动生成唯一 GUID。</param>
    public FactEvent(
        NamespaceId source,
        string topic,
        DateTimeOffset simTime,
        WakeupLevel wakeupLevel = WakeupLevel.None,
        double urgency = 0.0,
        bool isVisibleToAi = false,
        string aiSummary = "",
        IReadOnlyDictionary<string, object?>? payload = null,
        IEnumerable<string>? semanticTags = null,
        string? causationId = null,
        string? eventId = null)
    {
        if (!source.IsValid)
        {
            throw new ArgumentException("事件发送方 Source 命名空间未有效初始化。", nameof(source));
        }

        if (!source.OwnsTopic(topic))
        {
            throw new ArgumentException(
                $"命名空间越权：源命名空间 '{source}' 无权发布主题为 '{topic}' 的事实事件（主题必须以 '{source}.' 开头）。",
                nameof(topic));
        }

        if (double.IsNaN(urgency) || double.IsInfinity(urgency))
        {
            throw new ArgumentOutOfRangeException(nameof(urgency), "事件紧迫度不能为 NaN 或无穷大。");
        }

        EventId = string.IsNullOrWhiteSpace(eventId) ? Guid.NewGuid().ToString("N") : eventId.Trim();
        CausationId = string.IsNullOrWhiteSpace(causationId) ? null : causationId.Trim();
        SimTime = simTime;
        Source = source;
        Topic = topic.Trim();
        WakeupLevel = wakeupLevel;
        Urgency = Math.Clamp(urgency, 0.0, 1.0);
        IsVisibleToAi = isVisibleToAi;
        AiSummary = aiSummary ?? string.Empty;
        SemanticTags = semanticTags is null
            ? FrozenSet<string>.Empty
            : semanticTags.Where(static t => !string.IsNullOrWhiteSpace(t))
                          .Select(static t => t.Trim())
                          .ToFrozenSet(StringComparer.Ordinal);
        Payload = payload is null || payload.Count == 0
            ? FrozenDictionary<string, object?>.Empty
            : payload.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
