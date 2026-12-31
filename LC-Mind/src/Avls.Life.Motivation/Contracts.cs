// ============================================================================
// 模块分层：Domain / 外部动机与问题形成插件（Avls.Life.Motivation）
// 文件职责：绑定单个动机来源，声明受信输入、仅供监督的本地摘要以及可替换的问题形成规则。
// ============================================================================

using Avls.Life.Mind.Sdk;

namespace Avls.Life.Motivation;

/// <summary>一份固定装配绑定一个事实来源、实例和写入通道。授权由能力拥有者再次核验。</summary>
/// <param name="Source">已获准投递局部事实的插件主体。</param>
/// <param name="Supervisor">唯一可读取本地摘要的调试主体。</param>
/// <param name="Importance">个人对目标的重视程度，取零到一百。</param>
/// <param name="Confidence">主观把握，取零到一百。</param>
/// <param name="Friction">启动阻力，取零到一百。</param>
/// <param name="Instance">实例键，不能从投递内容指定。</param>
/// <param name="Subject">对象类别，由宿主绑定。</param>
/// <param name="Channel">获准的提问通道。</param>
/// <param name="Epoch">写入通道的正代次。</param>
/// <param name="UseCue">为真时只接受心理插件授权的复核机会，为假时直接按领域事件复核。</param>
/// <param name="CanPropose">是否声明新增能力。关闭后只在本地形成问题，不连接 Mind。</param>
/// <param name="CanUpdate">是否声明同一提案的替换能力。</param>
/// <param name="CanWithdraw">是否声明撤回本插件支持的能力。</param>
/// <param name="FirstProposalNo">正的首次提案号，后续按成功登记顺序递增。</param>
public sealed record MotiveBinding(string Source, string Supervisor, int Importance, int Confidence,
    int Friction, string Instance = "R17", string Subject = "report", string Channel = "report_due",
    long Epoch = 3, bool UseCue = true, bool CanPropose = true, bool CanUpdate = true,
    bool CanWithdraw = true, long FirstProposalNo = 41);

/// <summary>来源在独立事务中交付的事实快照，压力和内容许可不随快照传递。</summary>
/// <param name="Sequence">本来源单调递增的正投递号，允许合并未发送的中间变化。</param>
/// <param name="DueAt">权威目标的排他截止，单位为绝对模拟刻度。</param>
/// <param name="GoalVersion">授权目标事实的正修订号。</param>
/// <param name="EstimateVersion">估时依据的正修订号。无授权估时使用零。</param>
/// <param name="LowMinutes">最短预计耗时。无估时时与最长耗时均为零。</param>
/// <param name="HighMinutes">最长预计耗时，应不小于最短耗时。</param>
/// <param name="Attraction">当前活动吸引力，取零到一百。</param>
/// <param name="NoticeClock">是否在本次感知到当前时间。未看表时沿用上次观察值。</param>
/// <param name="Active">为假时只处理已完成或取消的目标，优先撤回自身支持。</param>
/// <param name="TrimmedMinutes">精简版耗时，零表示没有这样的选择。</param>
/// <param name="ScopeVersion">可选交付范围的授权事实修订号，无授权引用时为零。</param>
/// <param name="ScopeKnown">是否已有明确的范围判断，不区分已允许或已禁止。</param>
public sealed record GoalObservation(long Sequence, long DueAt, long GoalVersion, long EstimateVersion,
    int LowMinutes, int HighMinutes, int Attraction, bool NoticeClock, bool Active = true,
    int TrimmedMinutes = 0, long ScopeVersion = 0, bool ScopeKnown = false);

/// <summary>向动机插件的受限投递入口提交一份快照。</summary>
/// <param name="Observation">与当前绑定对应的事实快照。</param>
public sealed record GoalArgs(GoalObservation Observation);

/// <summary>授权监督端观察的本地状态，不能作为判断已生效或行动已开始的证明。</summary>
/// <param name="Sequence">最近接纳的来源序号。</param>
/// <param name="Drive">最近计算的切换倾向，允许负值。</param>
/// <param name="Question">最近的局部问题类型，空值表示无题。</param>
/// <param name="ProposalNo">当前登记号，无有效支持时为零。</param>
/// <param name="Version">上述登记的修订，无有效支持时为零。</param>
/// <param name="Submitted">已登记的本来源提案数。</param>
/// <param name="Updated">已登记的同题替换数。</param>
/// <param name="Withdrawn">已登记的撤回数。</param>
/// <param name="Status">最近的本地处理或写入状态。</param>
/// <param name="ReviewAt">已明确装配客观提醒时的下次复核刻度。</param>
/// <param name="Reviews">客观策略实际复核次数，不含普通心理线索。</param>
public sealed record MotiveView(long Sequence, double Drive, string Question, long ProposalNo,
    long Version, long Submitted, long Updated, long Withdrawn, string Status,
    long? ReviewAt = null, long Reviews = 0);

/// <summary>局部选择的比较结果。没有可区分的安排时只保留切换倾向。</summary>
/// <param name="Drive">局部偏好计算出的切换倾向。</param>
/// <param name="Question">候选题型，无需提问时为空字符串。</param>
/// <param name="Evidence">允许引用的事实别名与版本，最多四条。</param>
public sealed record QuestionChoice(double Drive, string Question, EvidenceRef[] Evidence);

/// <summary>可替换的纯判断边界。不能持有调用帧、派发命令或写入插件状态。</summary>
public interface IQuestionRule
{
    /// <summary>通过局部差异判断是否存在值得交给 Mind 的问题。</summary>
    /// <param name="binding">宿主固定的偏好与对象。</param>
    /// <param name="observation">当前事实快照。</param>
    /// <param name="remainingMinutes">按最近获知时间计算的剩余分钟，未知为负一。</param>
    /// <param name="currentQuestion">已登记且仍未到期的题型，适于维持未变的选择。</param>
    /// <returns>本次至多形成一个候选问题。</returns>
    QuestionChoice Evaluate(MotiveBinding binding, GoalObservation observation, long remainingMinutes,
        string currentQuestion = "");
}
