// ============================================================================
// 模块分层：A3 - 认知协调命令构造 (Avls.Life.Core.Cognition)
// 文件职责：提供入队、领取封帧、K3 结果回流、异常中止、硬失能与独立目标命令。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Hosting;
using Avls.Life.Core.Activities;
using Avls.Life.Core.Attention;
using Avls.Life.Core.Common;
using Avls.Life.Core.Intentions;
using Avls.Life.Core.Perception;

namespace Avls.Life.Core.Cognition;

/// <summary>构造已装配认知协调模块的不可变命令。</summary>
public static class CognitionCommands
{
    /// <summary>供 K3 <c>RuntimeExecutionQueue</c> 绑定的预注册结果回流命令名。</summary>
    public const string ResultCommandName = "a3.cognition-result";

    internal const string EnqueueName = "a3.cognition-enqueue";
    internal const string ClaimName = "a3.cognition-claim";
    internal const string AbortName = "a3.cognition-abort";
    internal const string IncapacityName = "a3.apply-incapacity";
    internal const string RestoreName = "a3.restore-capability";
    internal const string UpsertGoalName = "a3.goal-upsert";
    internal const string UpdateGoalStatusName = "a3.goal-status";

    /// <summary>登记或更新一条独立领域目标（与单次在岗 Context 生命周期解耦，T10）。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="goalKey">稳定目标键。</param>
    /// <param name="title">目标简述。</param>
    /// <param name="linkedActivity">可选关联活动标识。</param>
    /// <param name="progressNote">可选进度备注。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>可信生命协调者命令。</returns>
    public static RuntimeCommand UpsertGoal(Guid id, string goalKey, string title,
        ActivityId? linkedActivity = null, string? progressNote = null, long? revision = null) =>
        Make(id, UpsertGoalName, new GoalInput(
            AttentionMath.Key(goalKey, 64, nameof(goalKey)),
            AttentionMath.Key(title, 160, nameof(title)),
            linkedActivity?.Value,
            progressNote is null ? null : AttentionMath.Key(progressNote, 200, nameof(progressNote))), revision);

    /// <summary>更新一条独立目标的状态（完成或显式放弃）。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="goalKey">稳定目标键。</param>
    /// <param name="status">目标状态。</param>
    /// <param name="progressNote">可选进度备注。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>可信生命协调者命令。</returns>
    public static RuntimeCommand SetGoalStatus(Guid id, string goalKey, LifeGoalStatus status,
        string? progressNote = null, long? revision = null) =>
        Make(id, UpdateGoalStatusName, new GoalStatusInput(
            AttentionMath.Key(goalKey, 64, nameof(goalKey)), status,
            progressNote is null ? null : AttentionMath.Key(progressNote, 200, nameof(progressNote))), revision);

    /// <summary>入队一条认知请求（支持合并多条触发原因）；不创建观察、不占资源、不暂停活动。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="requestId">与 K3 执行组一致的非空稳定请求标识。</param>
    /// <param name="sessionId">认知会话键。</param>
    /// <param name="triggers">1..N 条触发引用。</param>
    /// <param name="requiresResponse">是否需要显式响应。</param>
    /// <param name="idempotencyKey">可选去重键。</param>
    /// <param name="deadline">可选逻辑截止时刻。</param>
    /// <param name="expectedContext">可选要求活跃的情境标识。</param>
    /// <param name="replanOf">可选因动作失效发起重规划的前序请求标识。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>可信生命协调者命令。</returns>
    public static RuntimeCommand Enqueue(Guid id, Guid requestId, string sessionId,
        IEnumerable<CognitionTrigger> triggers, bool requiresResponse = true, string? idempotencyKey = null,
        DateTimeOffset? deadline = null, ContextId? expectedContext = null, Guid? replanOf = null,
        long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(triggers);
        if (requestId == Guid.Empty) throw new ArgumentException("请求标识不能为空。", nameof(requestId));
        var rows = triggers.Select(t =>
        {
            ArgumentNullException.ThrowIfNull(t);
            return new TriggerDto(t.IsInternal, t.Stimulus?.Value, t.Motivation?.Value,
                t.SourceRevision, t.Intensity, t.Reason);
        }).ToArray();
        return Make(id, EnqueueName, new EnqueueInput(
            requestId,
            AttentionMath.Key(sessionId, 64, nameof(sessionId)),
            idempotencyKey is null ? null : AttentionMath.Key(idempotencyKey, 96, nameof(idempotencyKey)),
            requiresResponse,
            deadline?.ToUniversalTime(),
            expectedContext?.Value,
            replanOf,
            rows), revision);
    }

    /// <summary>在最新快照复核触发有效性后领取认知回合：失效则取消不造观察，有效则交付观察并占前景。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="requestId">待领取的请求标识。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>可信生命协调者命令。</returns>
    public static RuntimeCommand Claim(Guid id, Guid requestId, long? revision = null)
    {
        if (requestId == Guid.Empty) throw new ArgumentException("请求标识不能为空。", nameof(requestId));
        return Make(id, ClaimName, new RequestKeyInput(requestId), revision);
    }

    /// <summary>因执行器异常、租约超时或显式取消中止回合；释放认知资源但不伪造观察/确认或批量恢复。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="requestId">活跃或排队中的请求标识。</param>
    /// <param name="reason">非空可审计原因键。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>可信生命协调者命令。</returns>
    public static RuntimeCommand AbortTurn(Guid id, Guid requestId, string reason, long? revision = null)
    {
        if (requestId == Guid.Empty) throw new ArgumentException("请求标识不能为空。", nameof(requestId));
        return Make(id, AbortName, new AbortInput(requestId, AttentionMath.Key(reason, 64, nameof(reason))), revision);
    }

    /// <summary>可信硬失能通道：不等待模型结束，立即作废受影响活动与认知回合，保留无关客观设备（T09/T14）。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="affectedActivities">明确受失能影响的活动集合（允许为空，仅终止认知与置失能）。</param>
    /// <param name="reason">非空失能原因键。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>可信生命协调者命令。</returns>
    public static RuntimeCommand ApplyIncapacity(Guid id, IEnumerable<ActivityId> affectedActivities, string reason,
        long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(affectedActivities);
        var keys = affectedActivities.Select(a => a.IsValid ? a.Value : throw new ArgumentException("活动标识无效。")).ToArray();
        return Make(id, IncapacityName, new IncapacityInput(keys, AttentionMath.Key(reason, 64, nameof(reason))), revision);
    }

    /// <summary>解除硬失能标记；绝不自动批量恢复所有已暂停活动。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="reason">恢复原因键。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>可信生命协调者命令。</returns>
    public static RuntimeCommand RestoreCapability(Guid id, string reason = "recovered", long? revision = null) =>
        Make(id, RestoreName, new ReasonOnlyInput(AttentionMath.Key(reason, 64, nameof(reason))), revision);

    /// <summary>将候选决策序列化为 K3 <c>RuntimeExecutionLease.CompleteAsync</c> 所需的不可变 JSON。</summary>
    /// <param name="decision">候选高层决策。</param>
    /// <returns>深克隆就绪的 JSON 元素。</returns>
    public static JsonElement SerializeDecision(CognitionDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (!decision.IntentionId.IsValid) throw new ArgumentException("意图标识无效。", nameof(decision));
        var dto = new DecisionDto(
            decision.IntentionId.Value,
            decision.Kind,
            AttentionMath.Key(decision.ActionKey, 64, nameof(decision.ActionKey)),
            decision.RequireTriggersStillActive,
            decision.ExpectedContext?.Value,
            decision.TargetActivity?.Value,
            decision.TargetDefinition,
            decision.TargetMode,
            decision.TargetContext?.Value,
            decision.Displacement,
            decision.Recovery,
            decision.RecoveryTrigger?.Value,
            decision.RecoveryValidUntil?.ToUniversalTime(),
            decision.LeaveContext?.Value,
            decision.KeepActivityPausedOnLeave,
            decision.PreservedGoalKey,
            decision.GoalProgressNote,
            decision.RecordDismissFeedback,
            decision.HabituationDelta,
            decision.CooldownTicks,
            decision.AcknowledgeObservations,
            decision.Reason);
        return JsonSerializer.SerializeToElement(dto);
    }

    private static RuntimeCommand Make<T>(Guid id, string name, T input, long? revision) =>
        new(id, name, revision, JsonSerializer.SerializeToElement(input));

    internal sealed record TriggerDto(bool IsInternal, string? Stimulus, string? Motivation,
        long Version, StimulusIntensity Intensity, string Reason)
    {
        internal CognitionTrigger ToModel() => new(
            IsInternal,
            Stimulus is null ? null : new StimulusId(Stimulus),
            Motivation is null ? null : new MotivationId(Motivation),
            Version, Intensity, Reason);
        internal string CandidateKey => IsInternal ? "mot:" + Motivation : "stim:" + Stimulus;
    }

    internal sealed record EnqueueInput(Guid RequestId, string SessionId, string? IdempotencyKey,
        bool RequiresResponse, DateTimeOffset? Deadline, string? ExpectedContext, Guid? ReplanOf, TriggerDto[] Triggers);
    internal sealed record RequestKeyInput(Guid RequestId);
    internal sealed record AbortInput(Guid RequestId, string Reason);
    internal sealed record IncapacityInput(string[] AffectedKeys, string Reason);
    internal sealed record ReasonOnlyInput(string Reason);
    internal sealed record GoalInput(string Key, string Title, string? LinkedActivity, string? ProgressNote);
    internal sealed record GoalStatusInput(string Key, LifeGoalStatus Status, string? ProgressNote);

    internal sealed record DecisionDto(
        string IntentionId,
        CognitionActionKind Kind,
        string ActionKey,
        bool RequireTriggersStillActive,
        string? ExpectedContext,
        string? TargetActivity,
        string? TargetDefinition,
        ExecutionMode? TargetMode,
        string? TargetContext,
        ActivityDisplacement Displacement,
        ResumePolicy Recovery,
        string? RecoveryTrigger,
        DateTimeOffset? RecoveryValidUntil,
        string? LeaveContext,
        bool KeepActivityPausedOnLeave,
        string? PreservedGoalKey,
        string? GoalProgressNote,
        bool RecordDismissFeedback,
        decimal HabituationDelta,
        long? CooldownTicks,
        bool AcknowledgeObservations,
        string? Reason);
}
