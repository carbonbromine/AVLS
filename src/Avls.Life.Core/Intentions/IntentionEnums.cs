// ============================================================================
// 模块分层：A0 生活领域纯数据契约层 - 意图枚举 (Avls.Life.Core.Intentions)
// 文件职责：定义行为意图状态（BehaviorIntentionStatus）与恢复策略（ResumePolicy），
//           为独立的行为意图和恢复意图提供有限、稳定的领域取值。
// ============================================================================

namespace Avls.Life.Core.Intentions;

/// <summary>
/// 定义行为意图（<see cref="BehaviorIntention"/>）的领域状态，回答“意图是否已成为承诺”。
/// </summary>
/// <remarks>
/// 该状态不映射内核 Operation 生命周期；<see cref="Candidate"/> 不会隐式创建 Pending Operation，
/// <see cref="Committed"/> 也不代表资源已分配或动作已执行。A0 不实现状态转换。
/// </remarks>
public enum BehaviorIntentionStatus
{
    /// <summary>
    /// 候选意图：仅供后续仲裁与决策参考，尚未形成承诺，不产生执行副作用。
    /// </summary>
    Candidate = 0,

    /// <summary>
    /// 已承诺意图：表示领域决策已选择该行为；仍不自动分配资源或创建内核任务。
    /// </summary>
    Committed = 1,

    /// <summary>
    /// 已解决意图：表示该意图已由后续流程处理完毕；具体成功/失败原因不在 A0 定义。
    /// </summary>
    Resolved = 2
}

/// <summary>
/// 定义活动挂起后的恢复策略，仅表达“是否以及如何重新考虑恢复”，不执行恢复。
/// </summary>
/// <remarks>
/// A0 只保存策略值；A1 才根据最新情境、资源与关联对象决定是否恢复。
/// 本枚举不表示自动恢复已经发生，也不允许租约结束等事件绕过策略统一恢复全部活动。
/// </remarks>
public enum ResumePolicy
{
    /// <summary>
    /// 短暂、预期中断后，在条件仍满足且没有更高优先决策时自动恢复。
    /// </summary>
    AutoResume = 0,

    /// <summary>
    /// 作为恢复候选优先考虑，适合较长中断；仍需后续条件验证。
    /// </summary>
    PreferResume = 1,

    /// <summary>
    /// 需要重新判断（如时间已晚、目标变化或资源不足），不自动恢复。
    /// </summary>
    Reconsider = 2,

    /// <summary>
    /// 不自动恢复；必须由明确的新决策重新发起。
    /// </summary>
    NeverResume = 3
}
