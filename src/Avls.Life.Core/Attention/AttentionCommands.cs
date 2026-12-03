// ============================================================================
// 模块分层：A2b - 注意力命令构造 (Avls.Life.Core.Attention)
// 文件职责：区分权威基线、修饰器来源与注意力协调者命令，不直接触发任务或模型。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Hosting;
using Avls.Life.Core.Common;
using Avls.Life.Core.Perception;

namespace Avls.Life.Core.Attention;

/// <summary>构造已装配注意力模块的不可变命令；候选与仲裁不产生任务或观察副作用。</summary>
public static class AttentionCommands
{
    internal const string BaselineName = "a2b.baseline-update";
    internal const string UpsertModifierName = "a2b.modifier-upsert";
    internal const string RevokeModifierName = "a2b.modifier-revoke";
    internal const string ExpireModifierName = "a2b.modifier-expire";
    internal const string UpsertMotivationName = "a2b.motivation-upsert";
    internal const string WithdrawMotivationName = "a2b.motivation-withdraw";
    internal const string ExpireMotivationName = "a2b.motivation-expire";
    internal const string RecordSwitchName = "a2b.record-focus-switch";
    internal const string RecordFeedbackName = "a2b.record-feedback";
    internal const string EvaluateName = "a2b.evaluate";

    /// <summary>生成外源刺激在注意力仲裁与反馈中的规范候选键。</summary>
    /// <param name="stimulus">有效刺激标识。</param>
    /// <returns>以 <c>stim:</c> 开头的规范键。</returns>
    public static string StimulusKey(StimulusId stimulus) =>
        stimulus.IsValid ? "stim:" + stimulus.Value : throw new ArgumentException("刺激标识无效。", nameof(stimulus));

    /// <summary>生成内部动机在注意力仲裁与反馈中的规范候选键。</summary>
    /// <param name="motivation">有效动机标识。</param>
    /// <returns>以 <c>mot:</c> 开头的规范键。</returns>
    public static string MotivationKey(MotivationId motivation) =>
        motivation.IsValid ? "mot:" + motivation.Value : throw new ArgumentException("动机标识无效。", nameof(motivation));

    /// <summary>由 Body/Mind 权威命名空间更新个体基线（含单一疲劳真值）。</summary>
    /// <param name="id">稳定命令标识。</param>
    /// <param name="baseline">带严格单调 <see cref="SubjectiveBaseline.SourceRevision"/> 的基线。</param>
    /// <param name="revision">可选运行时预期版本。</param>
    /// <returns>仅可由绑定 <c>bodyOwner</c> 提交的命令。</returns>
    public static RuntimeCommand UpdateBaseline(Guid id, SubjectiveBaseline baseline, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        return Make(id, BaselineName, new BaselineInput(baseline.Fatigue, baseline.Engagement, baseline.Stability,
            baseline.BaseResponsiveness, baseline.Boredom, baseline.GoalPressure, baseline.IsSleepingOrUnresponsive,
            baseline.SourceRevision), revision);
    }

    /// <summary>由已注册修饰器来源按 (Owner, Key) 覆盖写入一条受控修饰器。</summary>
    /// <param name="id">稳定命令标识。</param>
    /// <param name="key">来源内稳定键；重复键覆盖而非叠加。</param>
    /// <param name="scope">作用维度。</param>
    /// <param name="delta">偏移量；非容量维度位于 [-1, 1]，容量维度须为 [-100, 100] 整数。</param>
    /// <param name="reason">简短可解释原因键。</param>
    /// <param name="expiresAt">可选逻辑过期时刻。</param>
    /// <param name="revision">可选运行时预期版本。</param>
    /// <returns>仅可由已注册修饰器来源提交的命令。</returns>
    public static RuntimeCommand UpsertModifier(Guid id, string key, AttentionModifierScope scope, decimal delta,
        string reason, DateTimeOffset? expiresAt = null, long? revision = null) =>
        Make(id, UpsertModifierName, new ModifierInput(AttentionMath.Key(key, 64, nameof(key)), scope, delta,
            AttentionMath.Key(reason, 64, nameof(reason)), expiresAt?.ToUniversalTime()), revision);

    /// <summary>撤回调用来源自有键对应的修饰器。</summary>
    /// <param name="id">稳定命令标识。</param>
    /// <param name="key">待撤回的来源内稳定键。</param>
    /// <param name="revision">可选运行时预期版本。</param>
    /// <returns>仅可由已注册修饰器来源提交的命令。</returns>
    public static RuntimeCommand RevokeModifier(Guid id, string key, long? revision = null) =>
        Make(id, RevokeModifierName, new RevokeModifierInput(AttentionMath.Key(key, 64, nameof(key))), revision);

    /// <summary>登记或更新一条内部候选动机信号；不创建行为意图、活动或内核任务。</summary>
    /// <param name="id">稳定命令标识。</param>
    /// <param name="motivation">动机稳定标识。</param>
    /// <param name="source">内部来源键（例如 <c>mind</c>、<c>body</c>），按来源保持修订号单调递增。</param>
    /// <param name="kind">稳定动机类别键（例如 <c>desire_for_break</c>、<c>boredom</c>）。</param>
    /// <param name="sourceRevision">该来源严格单调递增的非负修订号。</param>
    /// <param name="intensity">受控局部强度档位。</param>
    /// <param name="sourceStimulus">可选关联刺激引用。</param>
    /// <param name="expiresAt">可选逻辑过期时刻。</param>
    /// <param name="salienceOverride">可选核心标定显著性（0..1）。</param>
    /// <param name="urgency">可选紧迫性（0..1）。</param>
    /// <param name="relevance">可选相关性（0..1）。</param>
    /// <param name="attraction">可选吸引力（0..1）。</param>
    /// <param name="novelty">可选新颖度（0..1）。</param>
    /// <param name="isGoalRelated">是否与当前焦点目标相关。</param>
    /// <param name="decisionTier">三层执行路由层级。</param>
    /// <param name="revision">可选运行时预期版本。</param>
    /// <returns>仅可由注意力协调者提交的命令。</returns>
    public static RuntimeCommand UpsertMotivation(
        Guid id,
        MotivationId motivation,
        string source,
        string kind,
        long sourceRevision,
        StimulusIntensity intensity,
        StimulusId? sourceStimulus = null,
        DateTimeOffset? expiresAt = null,
        decimal? salienceOverride = null,
        decimal? urgency = null,
        decimal? relevance = null,
        decimal? attraction = null,
        decimal? novelty = null,
        bool isGoalRelated = false,
        NeedDecisionTier decisionTier = NeedDecisionTier.ExplicitCognition,
        long? revision = null)
    {
        if (!motivation.IsValid) throw new ArgumentException("动机标识无效。", nameof(motivation));
        if (sourceStimulus is { IsValid: false }) throw new ArgumentException("来源刺激标识无效。", nameof(sourceStimulus));
        if (sourceRevision < 0) throw new ArgumentOutOfRangeException(nameof(sourceRevision));
        return Make(id, UpsertMotivationName, new MotivationInput(
            motivation.Value,
            AttentionMath.Key(source, 64, nameof(source)),
            AttentionMath.Key(kind, 64, nameof(kind)),
            sourceRevision,
            intensity,
            sourceStimulus?.Value,
            expiresAt?.ToUniversalTime(),
            salienceOverride is { } s ? AttentionMath.Unit(s, nameof(salienceOverride)) : null,
            urgency is { } u ? AttentionMath.Unit(u, nameof(urgency)) : null,
            relevance is { } r ? AttentionMath.Unit(r, nameof(relevance)) : null,
            attraction is { } a ? AttentionMath.Unit(a, nameof(attraction)) : null,
            novelty is { } n ? AttentionMath.Unit(n, nameof(novelty)) : null,
            isGoalRelated,
            decisionTier), revision);
    }

    /// <summary>撤回一条内部候选动机并推进该内部来源水位。</summary>
    /// <param name="id">稳定命令标识。</param>
    /// <param name="motivation">动机稳定标识。</param>
    /// <param name="source">对应的内部来源键。</param>
    /// <param name="sourceRevision">高于该来源最后接受版本的修订号。</param>
    /// <param name="revision">可选运行时预期版本。</param>
    /// <returns>仅可由注意力协调者提交的命令。</returns>
    public static RuntimeCommand WithdrawMotivation(Guid id, MotivationId motivation, string source, long sourceRevision,
        long? revision = null)
    {
        if (!motivation.IsValid) throw new ArgumentException("动机标识无效。", nameof(motivation));
        return Make(id, WithdrawMotivationName, new WithdrawMotivationInput(
            motivation.Value, AttentionMath.Key(source, 64, nameof(source)), sourceRevision), revision);
    }

    /// <summary>记录一次已发生的焦点切换时刻，用于最短焦点驻留防抖。</summary>
    /// <param name="id">稳定命令标识。</param>
    /// <param name="revision">可选运行时预期版本。</param>
    /// <returns>仅可由注意力协调者提交的命令。</returns>
    public static RuntimeCommand RecordFocusSwitch(Guid id, long? revision = null) =>
        Make(id, RecordSwitchName, new EmptyInput(), revision);

    /// <summary>登记候选的继续工作忽略、满足反馈或显式认知请求记账。</summary>
    /// <param name="id">稳定命令标识。</param>
    /// <param name="candidateKey">规范候选键（使用 <see cref="StimulusKey"/> 或 <see cref="MotivationKey"/>）。</param>
    /// <param name="candidateRevision">对应的候选修订号。</param>
    /// <param name="intensity">反馈时的强度档位。</param>
    /// <param name="kind">反馈类型。</param>
    /// <param name="isInternal">是否为内部动机候选（用于内部认知最小间隔记账）。</param>
    /// <param name="salience">可选反馈时的显著性基线（0..1）；为空时取强度档位映射。</param>
    /// <param name="habituationDelta">习惯化增量（-1..1，最终限幅到 0..1）。</param>
    /// <param name="cooldown">可选冷却时长。</param>
    /// <param name="suppressDuration">可选抑制持续时长；为空时持续到出现更高版本或更高需求。</param>
    /// <param name="revision">可选运行时预期版本。</param>
    /// <returns>仅可由注意力协调者提交的命令。</returns>
    public static RuntimeCommand RecordFeedback(
        Guid id,
        string candidateKey,
        long candidateRevision,
        StimulusIntensity intensity,
        CandidateFeedbackKind kind,
        bool isInternal = false,
        decimal? salience = null,
        decimal habituationDelta = 0.00m,
        TimeSpan? cooldown = null,
        TimeSpan? suppressDuration = null,
        long? revision = null)
    {
        if (candidateRevision < 0) throw new ArgumentOutOfRangeException(nameof(candidateRevision));
        return Make(id, RecordFeedbackName, new FeedbackInput(
            AttentionMath.Key(candidateKey, 180, nameof(candidateKey)),
            candidateRevision,
            intensity,
            kind,
            isInternal,
            salience is { } s ? AttentionMath.Unit(s, nameof(salience)) : StimulusIntensityScale.ToDecimal(intensity),
            AttentionMath.Range(habituationDelta, -1.00m, 1.00m, nameof(habituationDelta)),
            cooldown is { } cd ? AttentionMath.NonNegative(cd, nameof(cooldown)).Ticks : null,
            suppressDuration is { } sd ? AttentionMath.NonNegative(sd, nameof(suppressDuration)).Ticks : null), revision);
    }

    /// <summary>执行一次确定性注意力仲裁并提交迟滞集合与归因快照；绝不启动任务或伪造观察。</summary>
    /// <param name="id">稳定命令标识。</param>
    /// <param name="consumeCognitionBudget">为 true 时同时将本轮 <see cref="CandidateOutcome.SelectedForCognition"/> 计入滑动预算与内部机会间隔。</param>
    /// <param name="revision">可选运行时预期版本。</param>
    /// <returns>仅可由注意力协调者提交的命令。</returns>
    public static RuntimeCommand Evaluate(Guid id, bool consumeCognitionBudget = false, long? revision = null) =>
        Make(id, EvaluateName, new EvaluateInput(consumeCognitionBudget), revision);

    private static RuntimeCommand Make<T>(Guid id, string name, T input, long? revision) =>
        new(id, name, revision, JsonSerializer.SerializeToElement(input));

    internal sealed record BaselineInput(decimal Fatigue, decimal Engagement, decimal Stability, decimal BaseResponsiveness,
        decimal Boredom, decimal GoalPressure, bool Sleeping, long SourceRevision);
    internal sealed record ModifierInput(string Key, AttentionModifierScope Scope, decimal Delta, string Reason, DateTimeOffset? ExpiresAt);
    internal sealed record RevokeModifierInput(string Key);
    internal sealed record ExpireModifierInput(string Key, long Stamp);
    internal sealed record MotivationInput(string Id, string Source, string Kind, long Version, StimulusIntensity Intensity,
        string? SourceStimulus, DateTimeOffset? ExpiresAt, decimal? SalienceOverride, decimal? Urgency,
        decimal? Relevance, decimal? Attraction, decimal? Novelty, bool IsGoalRelated, NeedDecisionTier DecisionTier);
    internal sealed record WithdrawMotivationInput(string Id, string Source, long Version);
    internal sealed record ExpireMotivationInput(string Id, long Version);
    internal sealed record FeedbackInput(string Key, long Version, StimulusIntensity Intensity, CandidateFeedbackKind Kind,
        bool IsInternal, decimal Salience, decimal HabituationDelta, long? CooldownTicks, long? SuppressTicks);
    internal sealed record EvaluateInput(bool ConsumeBudget);
    internal sealed record EmptyInput();
}
