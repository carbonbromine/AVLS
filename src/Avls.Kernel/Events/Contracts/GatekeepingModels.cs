// ============================================================================
// 模块分层：Layer 1 - 事件系统不可变契约层 (Avls.Kernel.Events.Contracts)
// 文件职责：定义感知采样输入、待阅积压通知、防抖合并后的认知唤醒批次 (WakeupBatch)
//           及认知回合回执摘要模型，衔接事件门控层与上层 LLM 认知拼装循环。
// ============================================================================

using Avls.Kernel.Common;

namespace Avls.Kernel.Events.Contracts;

/// <summary>
/// 表示插件向紧迫度监测器上报的一次环境感知采样数据点，用于计算 Maslow 校准值及检测跨水位带越界。
/// </summary>
/// <param name="Source">上报该感知变量的插件命名空间（如 <c>health</c>）。</param>
/// <param name="MetricKey">感知指标完整键名（如 <c>"health.hunger"</c>，必须以 <paramref name="Source"/> 为前缀）。</param>
/// <param name="Tier">所属马斯洛需求优先级层级（决定有效紧迫度封顶上限）。</param>
/// <param name="RawUrgency">插件自评原始紧迫度（区间 <c>[0.0, 1.0]</c>）。</param>
/// <param name="SomaticCue">高紧迫度时呈现给 AI 的第一人称主观强烈体感文案（如 <c>"胃里空落落地发酸，急需进食"</c>）。</param>
/// <param name="AmbientSummary">中低紧迫度背景区展示的简短状态提示（如 <c>"肚子稍微有点饿"</c>）。</param>
public sealed record PerceptionSample(
    NamespaceId Source,
    string MetricKey,
    UrgencyTier Tier,
    double RawUrgency,
    string SomaticCue,
    string AmbientSummary = "");

/// <summary>
/// 表示在持续进程高屏障期间（如深度睡眠或专注工作中）因紧迫度不足被拦截暂存的待阅通知条目。
/// 当 AI 随后因睡醒或其他高优事件苏醒时，积压通知将一并随唤醒批次清空呈现。
/// </summary>
/// <param name="OriginalEvent">当时被屏障静默拦截的原始事实事件。</param>
/// <param name="BufferedSimAt">进入积压缓冲区的模拟世界时刻。</param>
/// <param name="BlockedBySpanId">当时拦截它的活跃持续进程 ID。</param>
public sealed record DeferredNotice(
    FactEvent OriginalEvent,
    DateTimeOffset BufferedSimAt,
    string BlockedBySpanId);

/// <summary>
/// 表示经单飞防抖合并邮箱（CognitiveInbox）聚合成帧、正式交付给单轮 LLM 认知循环的唤醒上下文包。
/// </summary>
/// <param name="BatchId">本次唤醒帧的全局唯一批次号。</param>
/// <param name="WakeupSimTime">本批次最终封帧交付认知引擎时的模拟世界时刻。</param>
/// <param name="ContainsHardPreempt">指示本批次中是否包含已强制中止原持续进程的硬抢占（<see cref="WakeupLevel.HardPreempt"/>）事件。</param>
/// <param name="MaxUrgency">本批次所有直接触发事件中的最高紧迫度分值。</param>
/// <param name="TriggerEvents">防抖时间窗内合并收集到的所有直接唤醒事件列表（按时间先后排列，至少含 1 条）。</param>
/// <param name="DrainedDeferredNotices">顺带一次性取出的此前睡眠/忙碌期间积压的未读通知列表。</param>
/// <param name="ActiveOrSuspendedSpan">封帧时刻主互斥槽上的当前进程快照（例如刚被软中断冻结挂起的“上班”进程，供 Prompt 展示进度）。</param>
public sealed record WakeupBatch(
    string BatchId,
    DateTimeOffset WakeupSimTime,
    bool ContainsHardPreempt,
    double MaxUrgency,
    IReadOnlyList<FactEvent> TriggerEvents,
    IReadOnlyList<DeferredNotice> DrainedDeferredNotices,
    SpanSnapshot? ActiveOrSuspendedSpan);

/// <summary>
/// 表示单轮 LLM 认知推理与工具执行完毕后向内核回交的回合结果摘要（将自动封装为 <c>kernel.turn.completed</c> 事实广播）。
/// </summary>
/// <param name="TurnId">认知回合唯一 ID（通常对应 <see cref="WakeupBatch.BatchId"/>）。</param>
/// <param name="InnerMonologue">AI 本轮产出的第一人称内心独白。</param>
/// <param name="MoodTag">AI 本轮的情绪色调标签（如 <c>"疲惫但踏实"</c>、<c>"焦急"</c>）。</param>
/// <param name="ExecutedActions">本轮实际调用的工具及简短执行结果摘要列表。</param>
/// <param name="TriggerEventIds">触发本轮思考的源事件 ID 列表。</param>
public sealed record CognitiveTurnReport(
    string TurnId,
    string InnerMonologue,
    string MoodTag,
    IReadOnlyList<string> ExecutedActions,
    IReadOnlyList<string> TriggerEventIds);
