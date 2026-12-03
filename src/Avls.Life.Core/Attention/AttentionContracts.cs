// ============================================================================
// 模块分层：A2b - 注意力状态与可解释归因契约 (Avls.Life.Core.Attention)
// 文件职责：定义个体基线输入、受控修饰器、动机候选视图、反馈与 Q/B/K 诊断记录。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Common;
using Avls.Life.Core.Activities;
using Avls.Life.Core.Common;
using Avls.Life.Core.Motivation;
using Avls.Life.Core.Perception;

namespace Avls.Life.Core.Attention;

/// <summary>由 Body/Mind 权威来源提供的个体只读基线；注意力核心不另存冲突疲劳真值。</summary>
public sealed record SubjectiveBaseline
{
    /// <summary>清醒、无疲劳、未投入时的默认基线。</summary>
    public static SubjectiveBaseline Neutral { get; } = new(0.00m, 0.50m, 0.50m, 1.00m, 0.00m, 0.00m, false, 0);

    /// <summary>单一疲劳真值 F（0..1），同时派生屏障与外源响应影响。</summary>
    public decimal Fatigue { get; }
    /// <summary>当前焦点投入度 E（0..1）。</summary>
    public decimal Engagement { get; }
    /// <summary>目标维持稳定性 G（0..1）。</summary>
    public decimal Stability { get; }
    /// <summary>未计入疲劳衰减前的基础外源响应性（0..1）。</summary>
    public decimal BaseResponsiveness { get; }
    /// <summary>无聊度（0..1），供诊断与策略评估使用。</summary>
    public decimal Boredom { get; }
    /// <summary>目标压力（0..1），供诊断与策略评估使用。</summary>
    public decimal GoalPressure { get; }
    /// <summary>是否处于睡眠或常规不可响应状态；常规候选受抑制，可信紧急通道不受普通抑制。</summary>
    public bool IsSleepingOrUnresponsive { get; }
    /// <summary>权威来源单调修订号，拒绝陈旧基线覆盖。</summary>
    public long SourceRevision { get; }

    /// <summary>构造并校验个体基线输入。</summary>
    public SubjectiveBaseline(
        decimal fatigue,
        decimal engagement,
        decimal stability,
        decimal baseResponsiveness = 1.00m,
        decimal boredom = 0.00m,
        decimal goalPressure = 0.00m,
        bool isSleepingOrUnresponsive = false,
        long sourceRevision = 0)
    {
        if (sourceRevision < 0)
            throw new ArgumentOutOfRangeException(nameof(sourceRevision));
        Fatigue = AttentionMath.Unit(fatigue, nameof(fatigue));
        Engagement = AttentionMath.Unit(engagement, nameof(engagement));
        Stability = AttentionMath.Unit(stability, nameof(stability));
        BaseResponsiveness = AttentionMath.Unit(baseResponsiveness, nameof(baseResponsiveness));
        Boredom = AttentionMath.Unit(boredom, nameof(boredom));
        GoalPressure = AttentionMath.Unit(goalPressure, nameof(goalPressure));
        IsSleepingOrUnresponsive = isSleepingOrUnresponsive;
        SourceRevision = sourceRevision;
    }
}

/// <summary>按 (Owner, Key) 唯一覆盖的受控修饰器，带明确作用域与可选逻辑过期时刻。</summary>
/// <param name="Owner">宿主绑定的修饰器来源。</param>
/// <param name="Key">来源内稳定键；重复键覆盖而不堆叠。</param>
/// <param name="Scope">修饰作用维度。</param>
/// <param name="Delta">申报偏移量（非容量维度位于 [-1, 1]，容量维度为 [-100, 100] 整数）。</param>
/// <param name="ExpiresAt">可选 UTC 过期边界。</param>
/// <param name="Reason">简短可解释原因键。</param>
public sealed record AttentionModifier(
    NamespaceId Owner,
    string Key,
    AttentionModifierScope Scope,
    decimal Delta,
    DateTimeOffset? ExpiresAt,
    string Reason);

/// <summary>当前活跃的内部候选动机视图；它只是竞争候选，不代表意图或任务。</summary>
/// <param name="Signal">复用的 A0 不可变动机信号。</param>
/// <param name="Revision">该动机单调递增修订号。</param>
/// <param name="Intensity">受控局部强度档位。</param>
/// <param name="SalienceOverride">可选核心标定显著性（0..1），用于精确测试/校准 profile。</param>
/// <param name="Urgency">可选紧迫性（0..1）。</param>
/// <param name="Relevance">可选相关性（0..1）。</param>
/// <param name="Attraction">可选吸引力（0..1）。</param>
/// <param name="Novelty">可选新颖度（0..1）。</param>
/// <param name="IsGoalRelated">是否与当前焦点目标相关。</param>
/// <param name="DecisionTier">三层执行路由层级。</param>
public sealed record ActiveMotivation(
    MotivationSignal Signal,
    long Revision,
    StimulusIntensity Intensity,
    decimal? SalienceOverride,
    decimal? Urgency,
    decimal? Relevance,
    decimal? Attraction,
    decimal? Novelty,
    bool IsGoalRelated,
    NeedDecisionTier DecisionTier);

/// <summary>反馈类型，用于防止已处理或已满足的旧候选在下一帧无限重触发。</summary>
public enum CandidateFeedbackKind
{
    /// <summary>个体已注意但选择继续当前活动：保留原活动并抑制未变化旧版本。</summary>
    DismissedContinue,
    /// <summary>相关需求在行动或休息后已满足：抑制同级别旧需求，直到真实重新增强或期满。</summary>
    Satisfied,
    /// <summary>登记一次已消耗的显式认知请求，计入滑动预算与内部机会间隔。</summary>
    CognitionRequested
}

/// <summary>单条修饰器在限幅前后的审计记录。</summary>
/// <param name="Owner">修饰器来源。</param>
/// <param name="Key">修饰器键。</param>
/// <param name="Scope">作用维度。</param>
/// <param name="RequestedDelta">原始申报偏移。</param>
/// <param name="Reason">原因键。</param>
/// <param name="ExpiresAt">可选过期边界。</param>
public sealed record AppliedModifier(
    NamespaceId Owner,
    string Key,
    AttentionModifierScope Scope,
    decimal RequestedDelta,
    string Reason,
    DateTimeOffset? ExpiresAt);

/// <summary>单条候选的竞争分数 Q 与响应增益分解。</summary>
/// <param name="Urgency">时间紧迫性 U。</param>
/// <param name="Salience">感知显著性 S。</param>
/// <param name="Relevance">目标相关性 Rel。</param>
/// <param name="Attraction">个体吸引力 Attr。</param>
/// <param name="Novelty">新颖度 N。</param>
/// <param name="Habituation">习惯化抑制 H。</param>
/// <param name="RawQuality">增益前原始分数 Q。</param>
/// <param name="ResponseGain">生效响应增益 R。</param>
/// <param name="EffectiveQuality">增益后有效分数 Q'。</param>
public sealed record QualityBreakdown(
    decimal Urgency,
    decimal Salience,
    decimal Relevance,
    decimal Attraction,
    decimal Novelty,
    decimal Habituation,
    decimal RawQuality,
    decimal ResponseGain,
    decimal EffectiveQuality);

/// <summary>当前焦点维持屏障 B 的可解释分解。</summary>
/// <param name="HasForeground">当前是否存在独占前景活动。</param>
/// <param name="BaseBarrier">基础屏障 b0 或空闲基础屏障。</param>
/// <param name="EngagementContribution">投入度贡献 bE*E。</param>
/// <param name="StabilityContribution">稳定性贡献 bG*G。</param>
/// <param name="FatigueContribution">疲劳削弱项 -bF*F。</param>
/// <param name="RawModifierSum">限幅前屏障修饰器原始之和。</param>
/// <param name="BoundedModifierSum">按源与全局限幅后的屏障修饰净值。</param>
/// <param name="EffectiveBarrier">最终有效屏障 B。</param>
/// <param name="Modifiers">参与本次计算的活跃屏障修饰器明细。</param>
public sealed record BarrierBreakdown(
    bool HasForeground,
    decimal BaseBarrier,
    decimal EngagementContribution,
    decimal StabilityContribution,
    decimal FatigueContribution,
    decimal RawModifierSum,
    decimal BoundedModifierSum,
    decimal EffectiveBarrier,
    ImmutableArray<AppliedModifier> Modifiers);

/// <summary>单轮注意力仲裁对某条候选的裁决。</summary>
public enum CandidateOutcome
{
    /// <summary>获选并建议发起显式认知请求（仍不直接调用模型）。</summary>
    SelectedForCognition,
    /// <summary>获选交由低成本注意策略处理，不消耗认知预算。</summary>
    SelectedForAttention,
    /// <summary>仅前注意感知刷新，不触发切换或认知。</summary>
    PreAttentiveOnly,
    /// <summary>达到竞争门槛，但因单轮名额或认知预算不足暂缓。</summary>
    ContendingDeferredByBudget,
    /// <summary>达到竞争门槛，但受最短焦点驻留抑制。</summary>
    SuppressedByDwell,
    /// <summary>达到竞争门槛，但处于候选冷却或内部认知最小间隔内。</summary>
    SuppressedByCooldown,
    /// <summary>已注意忽略或已满足且未出现真实增强，避免重复打断。</summary>
    SuppressedBySatisfaction,
    /// <summary>睡眠或常规不可响应状态抑制常规候选。</summary>
    SuppressedBySleep,
    /// <summary>超出单来源每轮入选上限（防低分通知靠条数刷屏）。</summary>
    SuppressedBySourceCap,
    /// <summary>相对余量 D 未跨越进入或迟滞维持门槛。</summary>
    BelowThreshold
}

/// <summary>单条外源刺激或内部动机的完整仲裁轨迹。</summary>
/// <param name="CandidateKey">规范候选键（stim:* 或 mot:*）。</param>
/// <param name="IsInternal">是否为内部动机候选。</param>
/// <param name="Stimulus">外源刺激标识（内部动机为空）。</param>
/// <param name="Motivation">内部动机标识（外源刺激为空）。</param>
/// <param name="Source">权威来源键。</param>
/// <param name="Revision">候选当前修订号。</param>
/// <param name="Intensity">局部强度档位。</param>
/// <param name="DecisionTier">三层执行路由层级。</param>
/// <param name="Quality">Q 与增益分解。</param>
/// <param name="SwitchCost">切换成本 K。</param>
/// <param name="Margin">相对竞争余量 D = Q' - B - K。</param>
/// <param name="WasContending">上一轮是否已处于竞争状态。</param>
/// <param name="IsContending">本轮应用迟滞后是否处于竞争状态。</param>
/// <param name="TrustedBypass">是否走核心授权可信紧急通道。</param>
/// <param name="Outcome">最终裁决结果。</param>
/// <param name="Reason">简短可解释原因码。</param>
public sealed record CandidateEvaluation(
    string CandidateKey,
    bool IsInternal,
    StimulusId? Stimulus,
    MotivationId? Motivation,
    string Source,
    long Revision,
    StimulusIntensity Intensity,
    NeedDecisionTier DecisionTier,
    QualityBreakdown Quality,
    decimal SwitchCost,
    decimal Margin,
    bool WasContending,
    bool IsContending,
    bool TrustedBypass,
    CandidateOutcome Outcome,
    string Reason);

/// <summary>一次确定性注意力仲裁的完整不可变结果与归因快照。</summary>
/// <param name="SnapshotRevision">评估所基于的运行时快照版本。</param>
/// <param name="EvaluatedAt">评估逻辑时刻（UTC）。</param>
/// <param name="Foreground">当前独占前景活动（空闲为空）。</param>
/// <param name="Baseline">本次评估使用的权威个体基线。</param>
/// <param name="Barrier">屏障 B 分解。</param>
/// <param name="ExternalResponsiveness">生效外源响应增益 R_ext。</param>
/// <param name="InternalResponsiveness">生效内源响应增益 R_int。</param>
/// <param name="DerivedCapacities">由单一疲劳真值与容量修饰器派生的目标容量表。</param>
/// <param name="Evaluations">全部活跃候选的排序后归因列表。</param>
/// <param name="Selected">本轮获选候选（注意选择与显式认知提示）。</param>
/// <param name="CognitionHintCount">本轮建议发起显式认知的候选条数。</param>
/// <param name="RemainingCognitionBudget">本轮之后的滑动窗口剩余认知预算。</param>
/// <param name="ProfileVersion">使用的注意力配置版本。</param>
public sealed record AttentionEvaluationResult(
    long SnapshotRevision,
    DateTimeOffset EvaluatedAt,
    ActivityId? Foreground,
    SubjectiveBaseline Baseline,
    BarrierBreakdown Barrier,
    decimal ExternalResponsiveness,
    decimal InternalResponsiveness,
    ImmutableDictionary<LifeAttentionDimension, int> DerivedCapacities,
    ImmutableArray<CandidateEvaluation> Evaluations,
    ImmutableArray<CandidateEvaluation> Selected,
    int CognitionHintCount,
    int RemainingCognitionBudget,
    string ProfileVersion);

/// <summary>已提交的个体独立 AttentionState 只读视图。</summary>
/// <param name="Revision">运行时快照版本。</param>
/// <param name="Now">快照逻辑时刻（UTC）。</param>
/// <param name="Foreground">当前独占前景活动。</param>
/// <param name="Baseline">当前权威个体基线。</param>
/// <param name="Modifiers">当前仍有效的全部修饰器。</param>
/// <param name="Motivations">当前仍有效的全部内部候选动机。</param>
/// <param name="ContendingKeys">当前处于迟滞竞争集合中的候选键。</param>
/// <param name="LastSwitchAt">最近一次焦点切换逻辑时刻。</param>
/// <param name="LastInternalOpportunityAt">最近一次内部自主认知机会逻辑时刻。</param>
/// <param name="RecentCognitionCount">滑动窗口内已记录的显式认知次数。</param>
/// <param name="RemainingCognitionBudget">滑动窗口内剩余显式认知预算。</param>
/// <param name="DerivedCapacities">派生目标容量表。</param>
/// <param name="LastEvaluation">最近一次已提交仲裁的诊断结果。</param>
public sealed record AttentionStateView(
    long Revision,
    DateTimeOffset Now,
    ActivityId? Foreground,
    SubjectiveBaseline Baseline,
    ImmutableArray<AttentionModifier> Modifiers,
    ImmutableArray<ActiveMotivation> Motivations,
    ImmutableArray<string> ContendingKeys,
    DateTimeOffset? LastSwitchAt,
    DateTimeOffset? LastInternalOpportunityAt,
    int RecentCognitionCount,
    int RemainingCognitionBudget,
    ImmutableDictionary<LifeAttentionDimension, int> DerivedCapacities,
    AttentionEvaluationResult? LastEvaluation);