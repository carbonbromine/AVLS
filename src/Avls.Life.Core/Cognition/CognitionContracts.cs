// ============================================================================
// 模块分层：A3 - 认知协调与主观封帧契约 (Avls.Life.Core.Cognition)
// 文件职责：定义认知请求、主观 Observation 封帧、候选决策、独立目标与回合视图；
//           不含真实模型 SDK、网络 I/O 或全知世界日志。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Operations;
using Avls.Life.Core.Activities;
using Avls.Life.Core.Attention;
using Avls.Life.Core.Common;
using Avls.Life.Core.Intentions;
using Avls.Life.Core.Perception;
using Avls.Life.Core.Profiles;

namespace Avls.Life.Core.Cognition;

/// <summary>认知协调模块的不可变预算与默认认知资源需求。</summary>
public sealed record CognitionOptions
{
    /// <summary>默认单飞认知配置（Executive=50, Visual=20, Auditory=10, Verbal=40, Motor=0, 占前景）。</summary>
    public static CognitionOptions Default { get; } = new();

    /// <summary>显式认知回合申请的资源需求档位。</summary>
    public ResourceDemandProfile CognitiveDemand { get; }
    /// <summary>领域侧同时允许排队的最大待领取请求数。</summary>
    public int MaxPendingRequests { get; }
    /// <summary>单次合并请求最多携带的触发原因条数。</summary>
    public int MaxTriggersPerRequest { get; }
    /// <summary>已结束认知回合的 FIFO 审计历史容量。</summary>
    public int HistoryCapacity { get; }
    /// <summary>主观封帧中最多包含的近期已注意观察条数。</summary>
    public int RecentObservationFrameLimit { get; }
    /// <summary>同一认知会话因动作失效允许的最大重规划次数。</summary>
    public int MaxReplansPerSession { get; }
    /// <summary>是否启用默认单飞（同时仅允许一个活跃显式认知回合）；属 Life Core 策略。</summary>
    public bool RequireSingleFlight { get; }
    /// <summary>最多保有的独立目标条数。</summary>
    public int MaxGoals { get; }

    /// <summary>构造并校验认知协调配置。</summary>
    /// <param name="cognitiveDemand">认知回合资源需求；为空时使用原型默认前景档位。</param>
    /// <param name="maxPendingRequests">最大排队请求数（1..64）。</param>
    /// <param name="maxTriggersPerRequest">单请求最大合并触发数（1..16）。</param>
    /// <param name="historyCapacity">已完成回合 FIFO 历史容量（1..1024）。</param>
    /// <param name="recentObservationFrameLimit">封帧近期观察上限（1..64）。</param>
    /// <param name="maxReplansPerSession">单会话最大重规划次数（0..16）。</param>
    /// <param name="requireSingleFlight">是否限制为单飞。</param>
    /// <param name="maxGoals">最大独立目标数（1..128）。</param>
    public CognitionOptions(
        ResourceDemandProfile? cognitiveDemand = null,
        int maxPendingRequests = 8,
        int maxTriggersPerRequest = 8,
        int historyCapacity = 64,
        int recentObservationFrameLimit = 8,
        int maxReplansPerSession = 2,
        bool requireSingleFlight = true,
        int maxGoals = 64)
    {
        if (maxPendingRequests is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(maxPendingRequests));
        if (maxTriggersPerRequest is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(maxTriggersPerRequest));
        if (historyCapacity is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(historyCapacity));
        if (recentObservationFrameLimit is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(recentObservationFrameLimit));
        if (maxReplansPerSession is < 0 or > 16) throw new ArgumentOutOfRangeException(nameof(maxReplansPerSession));
        if (maxGoals is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(maxGoals));

        CognitiveDemand = cognitiveDemand ?? new ResourceDemandProfile(50, 20, 10, 40, 0, requiresForeground: true);
        MaxPendingRequests = maxPendingRequests;
        MaxTriggersPerRequest = maxTriggersPerRequest;
        HistoryCapacity = historyCapacity;
        RecentObservationFrameLimit = recentObservationFrameLimit;
        MaxReplansPerSession = maxReplansPerSession;
        RequireSingleFlight = requireSingleFlight;
        MaxGoals = maxGoals;
    }
}

/// <summary>触发认知请求的稳定引用（外源刺激或内部动机），保留因果链而不复制载荷。</summary>
/// <param name="IsInternal">true 表示内部动机，false 表示外源刺激。</param>
/// <param name="Stimulus">外源刺激标识（内部动机为空）。</param>
/// <param name="Motivation">内部动机标识（外源刺激为空）。</param>
/// <param name="SourceRevision">入队时对应的严格单调来源修订号。</param>
/// <param name="Intensity">触发时的局部强度档位。</param>
/// <param name="Reason">简短可解释触发原因。</param>
public sealed record CognitionTrigger(
    bool IsInternal,
    StimulusId? Stimulus,
    MotivationId? Motivation,
    long SourceRevision,
    StimulusIntensity Intensity,
    string Reason)
{
    /// <summary>规范候选键（与 <see cref="AttentionCommands"/> 一致）。</summary>
    public string CandidateKey => IsInternal
        ? AttentionCommands.MotivationKey(Motivation!.Value)
        : AttentionCommands.StimulusKey(Stimulus!.Value);

    /// <summary>构造外源刺激触发引用。</summary>
    public static CognitionTrigger FromStimulus(StimulusId stimulus, long sourceRevision,
        StimulusIntensity intensity, string reason = "stimulus")
    {
        if (!stimulus.IsValid) throw new ArgumentException("刺激标识无效。", nameof(stimulus));
        if (sourceRevision < 0) throw new ArgumentOutOfRangeException(nameof(sourceRevision));
        return new(false, stimulus, null, sourceRevision, intensity, AttentionMath.Key(reason, 64, nameof(reason)));
    }

    /// <summary>构造内部动机触发引用。</summary>
    public static CognitionTrigger FromMotivation(MotivationId motivation, long sourceRevision,
        StimulusIntensity intensity, string reason = "motivation")
    {
        if (!motivation.IsValid) throw new ArgumentException("动机标识无效。", nameof(motivation));
        if (sourceRevision < 0) throw new ArgumentOutOfRangeException(nameof(sourceRevision));
        return new(true, null, motivation, sourceRevision, intensity, AttentionMath.Key(reason, 64, nameof(reason)));
    }
}

/// <summary>领域侧认知回合生命周期状态。</summary>
public enum CognitionRequestStatus
{
    /// <summary>已入队待领取；尚未交付观察，也未占用认知资源。</summary>
    Queued,
    /// <summary>已复核领取并占用认知资源，等待外部/脚本化执行器回流结果。</summary>
    Active,
    /// <summary>候选决策经最新状态重验后原子提交完成。</summary>
    Completed,
    /// <summary>执行器返回结果，但因刺激失效或前置/资源不满足拒绝执行，认知资源已原子释放。</summary>
    ActionRejected,
    /// <summary>排队期间刺激或上下文失效，领取前已取消，未伪造观察。</summary>
    CancelledStale,
    /// <summary>因执行异常、超时或显式取消中止，认知资源已释放，未伪造确认或批量恢复。</summary>
    Aborted,
    /// <summary>因可信硬失能路径立即作废，不等待执行器返回。</summary>
    Invalidated
}

/// <summary>脚本化/模型执行器可返回的候选高层行为类别。</summary>
public enum CognitionActionKind
{
    /// <summary>决定继续此前被本次认知中断的活动（不启动新任务）。</summary>
    ContinuePrevious,
    /// <summary>从认知原子转交前景/资源给一项新活动（零瞬时恢复旧活动）。</summary>
    SwitchActivity,
    /// <summary>请假/结束在岗情境，按策略暂停或取消当前活动并保留独立工作目标。</summary>
    TakeLeave,
    /// <summary>显式放弃某项活动并释放认知资源。</summary>
    AbandonActivity,
    /// <summary>仅结束本次认知并释放资源，不自动恢复暂停活动。</summary>
    NoOp
}

/// <summary>独立于单次在岗 Context 与单次 Activity 执行的长期目标状态。</summary>
public enum LifeGoalStatus
{
    /// <summary>仍有效，等待后续继续推进。</summary>
    Active,
    /// <summary>已完成。</summary>
    Completed,
    /// <summary>已显式放弃。</summary>
    Abandoned
}

/// <summary>独立领域目标记录；请假结束当日 WorkShift 或暂停/取消单次 Code 时可完整保留（T10）。</summary>
/// <param name="Key">稳定目标键。</param>
/// <param name="Title">目标简述。</param>
/// <param name="Status">目标当前状态。</param>
/// <param name="LinkedActivity">可选关联活动标识。</param>
/// <param name="ProgressNote">可选进度备注。</param>
/// <param name="CreatedAt">创建逻辑时刻（UTC）。</param>
/// <param name="UpdatedAt">最近更新逻辑时刻（UTC）。</param>
public sealed record LifeGoalRecord(
    string Key,
    string Title,
    LifeGoalStatus Status,
    ActivityId? LinkedActivity,
    string? ProgressNote,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>领取时组装的主观观察封帧；仅含当前真实可感知内容与近期已注意历史，绝不含全知世界日志。</summary>
/// <param name="RequestId">本次认知请求标识。</param>
/// <param name="SessionId">认知会话键。</param>
/// <param name="FramedAt">封帧逻辑时刻（UTC）。</param>
/// <param name="FramedRevision">封帧所基于的运行时快照版本。</param>
/// <param name="Place">当前所在地点（主观已知）。</param>
/// <param name="InterruptedActivity">本次认知直接暂停的前景活动（若有）。</param>
/// <param name="DeliveredObservations">本次真实交付进入意识的外源观察。</param>
/// <param name="TriggerMotivations">本次仍有效的触发内部动机摘要。</param>
/// <param name="RecentNoticedHistory">有界近期真实已注意历史切片。</param>
/// <param name="ResumableCandidates">当前可恢复活动候选列表。</param>
/// <param name="ActiveGoals">当前仍有效的独立目标列表。</param>
/// <param name="AvailableActions">当前允许返回的候选行为类别名。</param>
public sealed record CognitionFrame(
    Guid RequestId,
    string SessionId,
    DateTimeOffset FramedAt,
    long FramedRevision,
    string? Place,
    ActivityId? InterruptedActivity,
    ImmutableArray<PerceptionObservation> DeliveredObservations,
    ImmutableArray<ActiveMotivation> TriggerMotivations,
    ImmutableArray<PerceptionObservation> RecentNoticedHistory,
    ImmutableArray<ResumeIntention> ResumableCandidates,
    ImmutableArray<LifeGoalRecord> ActiveGoals,
    ImmutableArray<string> AvailableActions);

/// <summary>执行器返回的候选行为决策；必须经过单写者在最新快照重验后才能提交。</summary>
/// <param name="IntentionId">候选行为意图稳定标识。</param>
/// <param name="Kind">行为类别。</param>
/// <param name="ActionKey">语义动作键（写入 <see cref="BehaviorIntention"/>）。</param>
/// <param name="RequireTriggersStillActive">提交时是否要求原有效触发刺激/动机仍处于活跃且未换版。</param>
/// <param name="ExpectedContext">可选要求仍活跃的情境标识。</param>
/// <param name="TargetActivity">目标活动标识（切换或放弃时使用）。</param>
/// <param name="TargetDefinition">新活动定义键（切换时必填）。</param>
/// <param name="TargetMode">目标执行模式（切换或继续时使用）。</param>
/// <param name="TargetContext">新活动关联情境（可选）。</param>
/// <param name="Displacement">切换时对被中断活动的处置方式。</param>
/// <param name="Recovery">挂起时登记的条件恢复策略。</param>
/// <param name="RecoveryTrigger">条件恢复关联意图标识（<see cref="ResumePolicy.AutoResume"/> 必填）。</param>
/// <param name="RecoveryValidUntil">条件恢复有效期（<see cref="ResumePolicy.AutoResume"/> 必填）。</param>
/// <param name="LeaveContext">请假时要结算结束的情境标识。</param>
/// <param name="KeepActivityPausedOnLeave">请假时是否将主活动保持暂停而非取消。</param>
/// <param name="PreservedGoalKey">请假或决策时关联保留/更新备注的目标键。</param>
/// <param name="GoalProgressNote">可选更新到目标的进度备注。</param>
/// <param name="RecordDismissFeedback">继续工作时是否向注意力模块登记忽略反馈（T04）。</param>
/// <param name="HabituationDelta">忽略反馈的习惯化增量。</param>
/// <param name="CooldownTicks">可选反馈冷却 tick。</param>
/// <param name="AcknowledgeObservations">动作成功提交后是否确认已交付感知（绝不修改业务未读）。</param>
/// <param name="Reason">可选审计理由键。</param>
public sealed record CognitionDecision(
    IntentionId IntentionId,
    CognitionActionKind Kind,
    string ActionKey,
    bool RequireTriggersStillActive = true,
    ContextId? ExpectedContext = null,
    ActivityId? TargetActivity = null,
    string? TargetDefinition = null,
    ExecutionMode? TargetMode = null,
    ContextId? TargetContext = null,
    ActivityDisplacement Displacement = ActivityDisplacement.Suspend,
    ResumePolicy Recovery = ResumePolicy.PreferResume,
    IntentionId? RecoveryTrigger = null,
    DateTimeOffset? RecoveryValidUntil = null,
    ContextId? LeaveContext = null,
    bool KeepActivityPausedOnLeave = true,
    string? PreservedGoalKey = null,
    string? GoalProgressNote = null,
    bool RecordDismissFeedback = false,
    decimal HabituationDelta = 0.00m,
    long? CooldownTicks = null,
    bool AcknowledgeObservations = true,
    string? Reason = null);

/// <summary>单次认知请求的不可变审计记录。</summary>
/// <param name="RequestId">稳定请求标识（与 K3 请求 ID 一致）。</param>
/// <param name="SessionId">认知会话键。</param>
/// <param name="IdempotencyKey">可选去重键。</param>
/// <param name="Status">当前状态。</param>
/// <param name="RequiresResponse">是否预期产生显式响应。</param>
/// <param name="EnqueuedAt">入队逻辑时刻（UTC）。</param>
/// <param name="EnqueuedRevision">入队时快照版本。</param>
/// <param name="Deadline">可选逻辑截止时刻。</param>
/// <param name="ExpectedContext">可选入队期望情境。</param>
/// <param name="ClaimedAt">领取逻辑时刻（UTC）。</param>
/// <param name="ClaimedRevision">领取时快照版本。</param>
/// <param name="FinishedAt">终结逻辑时刻（UTC）。</param>
/// <param name="FinishedRevision">终结时快照版本。</param>
/// <param name="Triggers">入队合并的原始触发列表。</param>
/// <param name="DeliveredTriggers">领取时实际仍有效并交付的触发列表。</param>
/// <param name="InterruptedActivity">本次认知暂停的特定前景活动。</param>
/// <param name="InterruptedMode">被暂停活动原先的执行模式。</param>
/// <param name="OperationId">认知回合对应的临时内核任务标识。</param>
/// <param name="Frame">领取时组装的主观观察封帧。</param>
/// <param name="Intention">决策提交或拒绝后记录的 A0 行为意图。</param>
/// <param name="ActionKind">执行器申报的行为类别。</param>
/// <param name="OutcomeCode">可解释结果或拒绝原因码。</param>
/// <param name="ReplanCount">当前会话累计重规划次数。</param>
public sealed record CognitionTurnRecord(
    Guid RequestId,
    string SessionId,
    string? IdempotencyKey,
    CognitionRequestStatus Status,
    bool RequiresResponse,
    DateTimeOffset EnqueuedAt,
    long EnqueuedRevision,
    DateTimeOffset? Deadline,
    ContextId? ExpectedContext,
    DateTimeOffset? ClaimedAt,
    long? ClaimedRevision,
    DateTimeOffset? FinishedAt,
    long? FinishedRevision,
    ImmutableArray<CognitionTrigger> Triggers,
    ImmutableArray<CognitionTrigger> DeliveredTriggers,
    ActivityId? InterruptedActivity,
    ExecutionMode? InterruptedMode,
    OperationId? OperationId,
    CognitionFrame? Frame,
    BehaviorIntention? Intention,
    CognitionActionKind? ActionKind,
    string? OutcomeCode,
    int ReplanCount);

/// <summary>已提交快照上的认知协调只读视图。</summary>
/// <param name="Revision">快照版本。</param>
/// <param name="Now">快照逻辑时刻（UTC）。</param>
/// <param name="Incapacitated">是否处于硬失能状态。</param>
/// <param name="IncapacityReason">当前硬失能原因键。</param>
/// <param name="ActiveTurn">当前活跃认知回合（单飞时至多一条）。</param>
/// <param name="QueuedTurns">当前排队待领取请求列表。</param>
/// <param name="History">已结束认知回合的有界 FIFO 历史。</param>
/// <param name="Goals">独立保留的领域目标列表。</param>
/// <param name="TotalEnqueued">累计入队请求数。</param>
/// <param name="TotalClaimed">累计实际领取数。</param>
/// <param name="TotalCompleted">累计成功提交决策数。</param>
/// <param name="TotalRejectedActions">累计被最新状态拒绝的过时/冲突决策数。</param>
/// <param name="TotalCancelledStale">累计领取前因刺激失效取消的请求数。</param>
/// <param name="TotalAborted">累计因异常/超时/取消中止的回合数。</param>
public sealed record CognitionView(
    long Revision,
    DateTimeOffset Now,
    bool Incapacitated,
    string? IncapacityReason,
    CognitionTurnRecord? ActiveTurn,
    ImmutableArray<CognitionTurnRecord> QueuedTurns,
    ImmutableArray<CognitionTurnRecord> History,
    ImmutableArray<LifeGoalRecord> Goals,
    int TotalEnqueued,
    int TotalClaimed,
    int TotalCompleted,
    int TotalRejectedActions,
    int TotalCancelledStale,
    int TotalAborted);
