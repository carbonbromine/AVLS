// ============================================================================
// 模块分层：A0 生活领域纯数据契约层 - 刺激枚举 (Avls.Life.Core.Perception)
// 文件职责：定义刺激种类、刺激有效性（Availability）与意识状态（AwarenessStatus）
//           三组正交枚举，明确“外界是否存在”不等于“个体是否已经意识到”。
// ============================================================================

namespace Avls.Life.Core.Perception;

/// <summary>
/// 定义刺激的生命周期种类，用于约束来源方申报的生命周期语义。
/// </summary>
/// <remarks>
/// 本枚举只描述数据类别，不包含注册、更新、撤销或过期处理；这些属于 A2。
/// </remarks>
public enum StimulusKind
{
    /// <summary>
    /// 短时瞬态刺激，例如一声响、一次闪光；过期后不得由历史记录重建。
    /// </summary>
    Transient = 0,

    /// <summary>
    /// 持续刺激，例如疼痛、饥饿、疲劳；按稳定身份更新，消失时撤销。
    /// </summary>
    Persistent = 1,

    /// <summary>
    /// 通知类刺激，例如来信或未读消息提示；通知消退不代表业务未读对象消失。
    /// </summary>
    Notification = 2,

    /// <summary>
    /// 义务类刺激，例如约会或截止时间；是否已错过由领域业务状态决定。
    /// </summary>
    Obligation = 3,

    /// <summary>
    /// 内部刺激，例如灵感、回忆或无聊；可作为候选信号参与后续注意力竞争。
    /// </summary>
    Internal = 4
}

/// <summary>
/// 定义刺激记录当前的有效性状态，回答“该刺激是否仍然有效”，与意识状态正交。
/// </summary>
/// <remarks>
/// 有效性不自动改写意识状态；刺激被撤销或过期后，个体既可能早已注意，也可能从未注意。
/// A0 不实现撤销、过期或旧版本复活策略。
/// </remarks>
public enum StimulusAvailability
{
    /// <summary>
    /// 当前有效；是否参与后续竞争仍由 A2 的活跃集合与策略决定。
    /// </summary>
    Active = 0,

    /// <summary>
    /// 已按有效期自然过期；不得仅凭历史日志伪造当前感知。
    /// </summary>
    Expired = 1,

    /// <summary>
    /// 已被来源方显式撤销；撤销后的记录不得由旧版本自动复活。
    /// </summary>
    Withdrawn = 2
}

/// <summary>
/// 定义个体对刺激的意识状态，回答“是否已经注意/处理”，与刺激有效性正交。
/// </summary>
/// <remarks>
/// “被注意”不等于“已采取行动”；“已确认”也不自动把业务对象标记为已读。
/// A0 只保存状态值，不实现注意选择或认知请求。
/// </remarks>
public enum AwarenessStatus
{
    /// <summary>
    /// 尚未注意；刺激可能仍然客观有效并等待后续竞争。
    /// </summary>
    Unnoticed = 0,

    /// <summary>
    /// 已经注意，但尚未确认或处理；不产生动作副作用。
    /// </summary>
    Noticed = 1,

    /// <summary>
    /// 已确认感知到该刺激；仍不等同于业务消息已读或任务已完成。
    /// </summary>
    Acknowledged = 2
}
