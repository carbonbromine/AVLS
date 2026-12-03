// ============================================================================
// 模块分层：A3 - 认知协调模块 (Avls.Life.Core.Cognition)
// 文件职责：在单写权威内协调入队、复核领取、主观封帧、真实观察交付、认知资源
//           申请与原子转交、迟到/异常清理及硬失能快速路径；不接入真实模型。
// ============================================================================

using System.Collections.Immutable;
using System.Text.Json;
using Avls.Kernel.Common;
using Avls.Kernel.Hosting;
using Avls.Kernel.Operations;
using Avls.Life.Core.Activities;
using Avls.Life.Core.Attention;
using Avls.Life.Core.Common;
using Avls.Life.Core.Intentions;
using Avls.Life.Core.Perception;
using static Avls.Life.Core.Cognition.CognitionCommands;

namespace Avls.Life.Core.Cognition;

/// <summary>装配于单写协调器的显式认知协调模块，配合 K3 执行组完成租约与结果重验。</summary>
public sealed class CognitionModule
{
    private const string StateKey = "a3.cognition";
    private static readonly ImmutableArray<string> DefaultActions =
    [
        nameof(CognitionActionKind.ContinuePrevious),
        nameof(CognitionActionKind.SwitchActivity),
        nameof(CognitionActionKind.TakeLeave),
        nameof(CognitionActionKind.AbandonActivity),
        nameof(CognitionActionKind.NoOp)
    ];

    private readonly LifeActivityModule _activities;
    private readonly PerceptionModule _perception;
    private readonly AttentionModule _attention;

    /// <summary>共享的可信生命协调者命名空间（与所有客观感知来源严格隔离）。</summary>
    public NamespaceId Owner { get; }
    /// <summary>冻结的认知资源与预算配置。</summary>
    public CognitionOptions Options { get; }
    /// <summary>须由宿主装配到协调器的全部命令（含 K3 结果回流命令）。</summary>
    public ImmutableArray<RuntimeCommandRegistration> Commands { get; }

    /// <summary>构造并校验 A3 认知协调模块；要求与 A1/A2 共享同一可信协调者命名空间以保证单事务原子提交。</summary>
    /// <param name="activities">已配置的活动协调模块。</param>
    /// <param name="perception">已配置的感知观察模块（其外部来源各自保持独立命名空间）。</param>
    /// <param name="attention">已配置的注意力竞争模块。</param>
    /// <param name="options">可选认知配置；默认 <see cref="CognitionOptions.Default"/>。</param>
    /// <exception cref="ArgumentException">模块协调者命名空间不一致。</exception>
    public CognitionModule(
        LifeActivityModule activities,
        PerceptionModule perception,
        AttentionModule attention,
        CognitionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(activities);
        ArgumentNullException.ThrowIfNull(perception);
        ArgumentNullException.ThrowIfNull(attention);
        if (perception.Owner != activities.Owner || attention.Owner != activities.Owner)
            throw new ArgumentException("A3 要求活动、感知观察与注意力协调者共享同一宿主绑定命名空间，以在单写事务内原子交付与转交。");

        _activities = activities;
        _perception = perception;
        _attention = attention;
        Owner = activities.Owner;
        Options = options ?? CognitionOptions.Default;

        Commands =
        [
            new(Owner, UpsertGoalName, UpsertGoal),
            new(Owner, UpdateGoalStatusName, UpdateGoalStatus),
            new(Owner, EnqueueName, Enqueue),
            new(Owner, ClaimName, Claim),
            new(Owner, ResultCommandName, DeliverResult),
            new(Owner, AbortName, AbortTurn),
            new(Owner, IncapacityName, ApplyIncapacity),
            new(Owner, RestoreName, RestoreCapability)
        ];
    }

    /// <summary>读取已提交快照上的认知协调不可变视图。</summary>
    /// <param name="snapshot">已提交的运行时快照。</param>
    /// <returns>包含失能标记、活跃/排队回合、有界历史与独立目标的只读视图。</returns>
    public CognitionView Read(RuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var state = Load(snapshot);
        return new CognitionView(
            snapshot.Revision,
            snapshot.Now,
            state.Incapacitated,
            state.IncapacityReason,
            state.ActiveTurn?.ToModel(Owner),
            [.. state.Queued.Select(x => x.ToModel(Owner))],
            [.. state.History.Select(x => x.ToModel(Owner))],
            [.. state.Goals.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.ToModel())],
            state.TotalEnqueued,
            state.TotalClaimed,
            state.TotalCompleted,
            state.TotalRejectedActions,
            state.TotalCancelledStale,
            state.TotalAborted);
    }

    private bool UpsertGoal(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<GoalInput>(command);
        var key = AttentionMath.Key(input.Key, 64, nameof(input.Key));
        var title = AttentionMath.Key(input.Title, 160, nameof(input.Title));
        if (input.LinkedActivity is not null) _ = new ActivityId(input.LinkedActivity);
        var note = input.ProgressNote is null ? null : AttentionMath.Key(input.ProgressNote, 200, nameof(input.ProgressNote));
        var state = Load(tx);
        var existing = state.Goals.SingleOrDefault(x => x.Key == key);
        if (existing is null && state.Goals.Length >= Options.MaxGoals) return false;
        var row = existing is null
            ? new GoalRow(key, title, LifeGoalStatus.Active, input.LinkedActivity, note, tx.Now, tx.Now)
            : existing with { Title = title, LinkedActivity = input.LinkedActivity ?? existing.LinkedActivity, ProgressNote = note ?? existing.ProgressNote, UpdatedAt = tx.Now };
        var nextGoals = existing is null ? state.Goals.Add(row) : state.Goals.Replace(existing, row);
        Save(tx, state with { Goals = nextGoals });
        Fact(tx, existing is null ? "goal.created" : "goal.updated", key, "active");
        return true;
    }

    private bool UpdateGoalStatus(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<GoalStatusInput>(command);
        if (!Enum.IsDefined(input.Status)) return false;
        var state = Load(tx);
        var existing = state.Goals.SingleOrDefault(x => x.Key == input.Key);
        if (existing is null) return false;
        var note = input.ProgressNote is null ? existing.ProgressNote : AttentionMath.Key(input.ProgressNote, 200, nameof(input.ProgressNote));
        var updated = existing with { Status = input.Status, ProgressNote = note, UpdatedAt = tx.Now };
        Save(tx, state with { Goals = state.Goals.Replace(existing, updated) });
        Fact(tx, "goal.status-changed", existing.Key, input.Status.ToString().ToLowerInvariant());
        return true;
    }

    private bool Enqueue(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<EnqueueInput>(command);
        if (input.RequestId == Guid.Empty || input.Triggers is null || input.Triggers.Length == 0 ||
            input.Triggers.Length > Options.MaxTriggersPerRequest ||
            (input.Deadline is { } due && due <= tx.Now))
            return false;

        var sessionId = AttentionMath.Key(input.SessionId, 64, nameof(input.SessionId));
        var idemKey = input.IdempotencyKey is null ? null : AttentionMath.Key(input.IdempotencyKey, 96, nameof(input.IdempotencyKey));
        if (input.ExpectedContext is not null) _ = new ContextId(input.ExpectedContext);

        var triggerKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in input.Triggers)
        {
            if (t.Version < 0 || !Enum.IsDefined(t.Intensity)) return false;
            if (t.IsInternal)
            {
                if (t.Motivation is null || t.Stimulus is not null) return false;
                _ = new MotivationId(t.Motivation);
            }
            else
            {
                if (t.Stimulus is null || t.Motivation is not null) return false;
                _ = new StimulusId(t.Stimulus);
            }
            _ = AttentionMath.Key(t.Reason, 64, nameof(t.Reason));
            if (!triggerKeys.Add(t.CandidateKey)) return false;
        }

        var state = Load(tx);
        if (state.Incapacitated || state.Queued.Length >= Options.MaxPendingRequests)
            return false;
        if (state.ActiveTurn?.RequestId == input.RequestId ||
            state.Queued.Any(x => x.RequestId == input.RequestId) ||
            state.History.Any(x => x.RequestId == input.RequestId))
            return false;
        if (idemKey is not null && (state.ActiveTurn?.IdempotencyKey == idemKey ||
            state.Queued.Any(x => x.IdempotencyKey == idemKey)))
            return false;

        var replanCount = 0;
        if (input.ReplanOf is { } priorId)
        {
            var prior = state.History.SingleOrDefault(x => x.RequestId == priorId);
            if (prior is null || prior.Status != CognitionRequestStatus.ActionRejected ||
                prior.ReplanCount >= Options.MaxReplansPerSession)
                return false;
            replanCount = prior.ReplanCount + 1;
        }
        else
        {
            // 防止同一持久刺激的相同版本在活跃/排队期间被重复堆叠入队。
            var covered = new HashSet<(string Key, long Version)>();
            if (state.ActiveTurn is { } act)
                foreach (var t in act.Triggers) covered.Add((t.CandidateKey, t.Version));
            foreach (var q in state.Queued)
                foreach (var t in q.Triggers) covered.Add((t.CandidateKey, t.Version));
            if (input.Triggers.All(t => covered.Contains((t.CandidateKey, t.Version))))
                return false;
        }

        var row = new TurnRow(
            input.RequestId, sessionId, idemKey, CognitionRequestStatus.Queued, input.RequiresResponse,
            tx.Now, tx.BaseSnapshot.Revision + 1, input.Deadline?.ToUniversalTime(), input.ExpectedContext,
            null, null, null, null, [.. input.Triggers], [], null, null, null, null, null, null, null, replanCount);

        Save(tx, state with { Queued = state.Queued.Add(row), TotalEnqueued = state.TotalEnqueued + 1 });
        Fact(tx, "cognition.enqueued", input.RequestId.ToString("N"), sessionId);
        return true;
    }

    private bool Claim(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<RequestKeyInput>(command);
        var state = Load(tx);
        var queued = state.Queued.SingleOrDefault(x => x.RequestId == input.RequestId);
        if (queued is null) return false;
        var remainingQueue = state.Queued.Remove(queued);

        if (state.Incapacitated)
        {
            var invalidated = queued with
            {
                Status = CognitionRequestStatus.Invalidated,
                FinishedAt = tx.Now,
                FinishedRevision = tx.BaseSnapshot.Revision + 1,
                OutcomeCode = "incapacitated"
            };
            Save(tx, AppendHistory(state with { Queued = remainingQueue }, invalidated));
            Fact(tx, "cognition.invalidated", queued.RequestId.ToString("N"), "incapacitated");
            return true;
        }

        if (queued.Deadline is { } due && due <= tx.Now)
        {
            var expired = queued with
            {
                Status = CognitionRequestStatus.CancelledStale,
                FinishedAt = tx.Now,
                FinishedRevision = tx.BaseSnapshot.Revision + 1,
                OutcomeCode = "deadline_passed"
            };
            Save(tx, AppendHistory(state with { Queued = remainingQueue, TotalCancelledStale = state.TotalCancelledStale + 1 }, expired));
            Fact(tx, "cognition.cancelled-stale", queued.RequestId.ToString("N"), "deadline_passed");
            return true;
        }

        if (queued.ExpectedContext is { } ctxKey &&
            !_activities.HasActiveContext(tx.BaseSnapshot, new ContextId(ctxKey), tx.Now))
        {
            var staleCtx = queued with
            {
                Status = CognitionRequestStatus.CancelledStale,
                FinishedAt = tx.Now,
                FinishedRevision = tx.BaseSnapshot.Revision + 1,
                OutcomeCode = "context_inactive"
            };
            Save(tx, AppendHistory(state with { Queued = remainingQueue, TotalCancelledStale = state.TotalCancelledStale + 1 }, staleCtx));
            Fact(tx, "cognition.cancelled-stale", queued.RequestId.ToString("N"), "context_inactive");
            return true;
        }

        var validTriggers = ImmutableArray.CreateBuilder<TriggerDto>();
        var validMotivations = ImmutableArray.CreateBuilder<ActiveMotivation>();
        foreach (var t in queued.Triggers)
        {
            if (t.IsInternal)
            {
                if (_attention.IsMotivationActive(tx.BaseSnapshot, tx, tx.Now, new MotivationId(t.Motivation!), t.Version, out var mot) && mot is not null)
                {
                    validTriggers.Add(t);
                    validMotivations.Add(mot);
                }
            }
            else
            {
                if (_perception.IsActiveAt(tx.BaseSnapshot, tx.Now, new StimulusId(t.Stimulus!), t.Version))
                    validTriggers.Add(t);
            }
        }

        if (validTriggers.Count == 0)
        {
            // T11：排队期间全部刺激已消失/过期/换版，直接取消请求，绝不伪造 Observation 或暂停当前活动。
            var stale = queued with
            {
                Status = CognitionRequestStatus.CancelledStale,
                FinishedAt = tx.Now,
                FinishedRevision = tx.BaseSnapshot.Revision + 1,
                OutcomeCode = "triggers_stale"
            };
            Save(tx, AppendHistory(state with { Queued = remainingQueue, TotalCancelledStale = state.TotalCancelledStale + 1 }, stale));
            Fact(tx, "cognition.cancelled-stale", queued.RequestId.ToString("N"), "triggers_stale");
            return true;
        }

        if (Options.RequireSingleFlight && state.ActiveTurn is not null)
            return false;

        var cogOpKey = "a3-cog:" + queued.RequestId.ToString("N");
        var cogOpId = new OperationId(Owner, cogOpKey);
        if (!_activities.TryAcquireCognition(tx, cogOpId, Options.CognitiveDemand, out var interrupted, out var interruptedMode))
            return false;

        // 仅在真正领取并获得认知资源后交付主观 Observation。
        var deliveredObs = ImmutableArray.CreateBuilder<ObservationDto>();
        var priorHistory = _perception.ReadHistory(tx.BaseSnapshot);
        foreach (var t in validTriggers)
        {
            if (t.IsInternal) continue;
            var stimId = new StimulusId(t.Stimulus!);
            if (_perception.TryObserve(tx, stimId, t.Version, out var obs) && obs is not null)
                deliveredObs.Add(ObservationDto.From(obs));
            else if (_perception.FindObservation(tx, stimId, t.Version) is { } existingObs)
                deliveredObs.Add(ObservationDto.From(existingObs));
        }

        // 记录认知预算消费（内部动机同时更新内部自主机会间隔）。
        var primary = validTriggers[0];
        var anyInternal = validTriggers.Any(x => x.IsInternal);
        _attention.TryRecordFeedback(tx, new AttentionCommands.FeedbackInput(
            primary.CandidateKey, primary.Version, primary.Intensity, CandidateFeedbackKind.CognitionRequested,
            anyInternal, StimulusIntensityScale.ToDecimal(primary.Intensity), 0m, null, null));

        var actView = _activities.Read(tx.BaseSnapshot);
        var recentSlice = priorHistory.Length <= Options.RecentObservationFrameLimit
            ? priorHistory
            : [.. priorHistory.Skip(priorHistory.Length - Options.RecentObservationFrameLimit)];
        var frame = new FrameDto(
            queued.RequestId,
            queued.SessionId,
            tx.Now,
            tx.BaseSnapshot.Revision,
            actView.Place,
            interrupted?.Value,
            deliveredObs.ToImmutable(),
            [.. validMotivations.Select(MotivationSummaryDto.From)],
            [.. recentSlice.Select(ObservationDto.From)],
            [.. actView.Recoveries.Select(RecoveryDto.From)],
            [.. state.Goals.Where(g => g.Status == LifeGoalStatus.Active).OrderBy(g => g.Key, StringComparer.Ordinal)],
            DefaultActions);

        var claimed = queued with
        {
            Status = CognitionRequestStatus.Active,
            ClaimedAt = tx.Now,
            ClaimedRevision = tx.BaseSnapshot.Revision + 1,
            DeliveredTriggers = validTriggers.ToImmutable(),
            InterruptedActivity = interrupted?.Value,
            InterruptedMode = interruptedMode,
            OperationKey = cogOpKey,
            Frame = frame
        };

        Save(tx, state with { ActiveTurn = claimed, Queued = remainingQueue, TotalClaimed = state.TotalClaimed + 1 });
        Fact(tx, "cognition.claimed", queued.RequestId.ToString("N"), interrupted?.Value ?? "idle");
        return true;
    }

    private bool DeliverResult(RuntimeTransaction tx, RuntimeCommand command)
    {
        if (command.Payload is not { ValueKind: JsonValueKind.Object } envelope ||
            !envelope.TryGetProperty("requestId", out var idProp) ||
            !idProp.TryGetGuid(out var requestId) ||
            !envelope.TryGetProperty("result", out var resultProp) ||
            resultProp.ValueKind != JsonValueKind.Object)
            return false;

        var decision = resultProp.Deserialize<DecisionDto>();
        if (decision is null || !Enum.IsDefined(decision.Kind) ||
            string.IsNullOrWhiteSpace(decision.IntentionId) || string.IsNullOrWhiteSpace(decision.ActionKey))
            return false;

        var state = Load(tx);
        // 若回合已被硬失能作废或中止，拒绝迟到回流且不改写快照（T14）。
        if (state.Incapacitated || state.ActiveTurn is not { } active || active.RequestId != requestId || active.OperationKey is null)
            return false;

        var cogOpId = new OperationId(Owner, active.OperationKey);
        var primaryStim = active.DeliveredTriggers.FirstOrDefault(x => !x.IsInternal)?.Stimulus;
        var intentionId = new IntentionId(decision.IntentionId);
        var actionKey = AttentionMath.Key(decision.ActionKey, 64, nameof(decision.ActionKey));
        var targetAct = decision.TargetActivity is null ? (ActivityId?)null : new ActivityId(decision.TargetActivity);
        var interrupted = active.InterruptedActivity is null ? (ActivityId?)null : new ActivityId(active.InterruptedActivity);

        // 最新状态重验：触发刺激/动机有效性、可选逻辑截止时间与期望情境（A16）。
        string? staleReason = null;
        if (active.Deadline is { } due && due <= tx.Now)
            staleReason = "deadline_passed";
        else if (decision.ExpectedContext is { } expCtx &&
                 !_activities.HasActiveContext(tx.BaseSnapshot, new ContextId(expCtx), tx.Now))
            staleReason = "context_inactive";
        else if (decision.RequireTriggersStillActive)
        {
            foreach (var t in active.DeliveredTriggers)
            {
                var stillLive = t.IsInternal
                    ? _attention.IsMotivationActive(tx.BaseSnapshot, tx, tx.Now, new MotivationId(t.Motivation!), t.Version, out _)
                    : _perception.IsActiveAt(tx.BaseSnapshot, tx.Now, new StimulusId(t.Stimulus!), t.Version);
                if (!stillLive)
                {
                    staleReason = t.IsInternal ? "motivation_no_longer_active" : "stimulus_no_longer_active";
                    break;
                }
            }
        }

        if (staleReason is not null)
            return RejectActionAndRelease(tx, state, active, cogOpId, decision, intentionId, actionKey, primaryStim, targetAct, staleReason);

        var applied = decision.Kind switch
        {
            CognitionActionKind.SwitchActivity => ApplySwitch(tx, cogOpId, decision, interrupted),
            CognitionActionKind.ContinuePrevious => _activities.TryCompleteCognitionAndContinue(
                tx, cogOpId, interrupted, decision.TargetMode ?? active.InterruptedMode),
            CognitionActionKind.TakeLeave => decision.LeaveContext is { } leaveCtx &&
                _activities.TryCompleteCognitionForLeave(tx, cogOpId, new ContextId(leaveCtx),
                    targetAct ?? interrupted, decision.KeepActivityPausedOnLeave),
            CognitionActionKind.AbandonActivity => targetAct is { } abandonId &&
                _activities.TryCompleteCognitionAndAbandon(tx, cogOpId, abandonId, decision.Reason ?? "cognition-abandon"),
            CognitionActionKind.NoOp => _activities.TryReleaseCognition(tx, cogOpId, decision.Reason ?? "cognition-noop", complete: true),
            _ => false
        };

        if (!applied)
        {
            // 若底层 OperationPlan 尚未失败，则同事务释放认知资源并记录 ActionRejected；若已标记计划拒绝则返回 false 整体回滚。
            return RejectActionAndRelease(tx, state, active, cogOpId, decision, intentionId, actionKey, primaryStim, targetAct,
                "action_precondition_or_resource_rejected");
        }

        var goals = state.Goals;
        if (decision.PreservedGoalKey is { } gk && decision.GoalProgressNote is { } gNote)
        {
            var g = goals.SingleOrDefault(x => x.Key == gk);
            if (g is not null)
                goals = goals.Replace(g, g with { ProgressNote = AttentionMath.Key(gNote, 200, nameof(decision.GoalProgressNote)), UpdatedAt = tx.Now });
        }

        if (decision.AcknowledgeObservations)
        {
            foreach (var t in active.DeliveredTriggers.Where(x => !x.IsInternal))
                _perception.TryAcknowledge(tx, new StimulusId(t.Stimulus!), t.Version);
        }

        if (decision.Kind == CognitionActionKind.SwitchActivity)
            _attention.TryRecordFocusSwitch(tx);

        if (decision.Kind == CognitionActionKind.ContinuePrevious && decision.RecordDismissFeedback)
        {
            foreach (var t in active.DeliveredTriggers)
            {
                _attention.TryRecordFeedback(tx, new AttentionCommands.FeedbackInput(
                    t.CandidateKey, t.Version, t.Intensity, CandidateFeedbackKind.DismissedContinue,
                    t.IsInternal, StimulusIntensityScale.ToDecimal(t.Intensity),
                    decision.HabituationDelta, decision.CooldownTicks, null));
            }
        }

        var status = decision.Kind is CognitionActionKind.SwitchActivity or CognitionActionKind.TakeLeave
            ? BehaviorIntentionStatus.Committed
            : BehaviorIntentionStatus.Resolved;
        var intentionRow = new IntentionDto(intentionId.Value, actionKey, status, tx.Now, primaryStim, targetAct?.Value);
        var finished = active with
        {
            Status = CognitionRequestStatus.Completed,
            FinishedAt = tx.Now,
            FinishedRevision = tx.BaseSnapshot.Revision + 1,
            Intention = intentionRow,
            ActionKind = decision.Kind,
            OutcomeCode = "committed"
        };

        Save(tx, AppendHistory(state with { ActiveTurn = null, Goals = goals, TotalCompleted = state.TotalCompleted + 1 }, finished));
        Fact(tx, "cognition.completed", active.RequestId.ToString("N"), decision.Kind.ToString());
        return true;
    }

    private bool ApplySwitch(RuntimeTransaction tx, OperationId cogOpId, DecisionDto decision, ActivityId? interrupted)
    {
        if (decision.TargetActivity is null || decision.TargetDefinition is null || decision.TargetMode is null)
            return false;
        return _activities.TryHandoffCognitionToActivity(
            tx,
            cogOpId,
            new ActivityId(decision.TargetActivity),
            decision.TargetDefinition,
            decision.TargetMode.Value,
            decision.TargetContext is null ? null : new ContextId(decision.TargetContext),
            interrupted,
            decision.Displacement,
            decision.Recovery,
            decision.RecoveryTrigger is null ? null : new IntentionId(decision.RecoveryTrigger),
            decision.RecoveryValidUntil);
    }

    private bool RejectActionAndRelease(
        RuntimeTransaction tx,
        CognitionState state,
        TurnRow active,
        OperationId cogOpId,
        DecisionDto decision,
        IntentionId intentionId,
        string actionKey,
        string? primaryStim,
        ActivityId? targetAct,
        string reason)
    {
        if (!_activities.TryReleaseCognition(tx, cogOpId, "cognition-rejected", complete: false))
            return false;
        var rejected = active with
        {
            Status = CognitionRequestStatus.ActionRejected,
            FinishedAt = tx.Now,
            FinishedRevision = tx.BaseSnapshot.Revision + 1,
            Intention = new IntentionDto(intentionId.Value, actionKey, BehaviorIntentionStatus.Resolved, tx.Now, primaryStim, targetAct?.Value),
            ActionKind = decision.Kind,
            OutcomeCode = reason
        };
        Save(tx, AppendHistory(state with
        {
            ActiveTurn = null,
            TotalRejectedActions = state.TotalRejectedActions + 1
        }, rejected));
        Fact(tx, "cognition.action-rejected", active.RequestId.ToString("N"), reason);
        return true;
    }

    private bool AbortTurn(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<AbortInput>(command);
        var reason = AttentionMath.Key(input.Reason, 64, nameof(input.Reason));
        var state = Load(tx);

        if (state.ActiveTurn is { } active && active.RequestId == input.RequestId)
        {
            if (active.OperationKey is { } opKey)
            {
                var cogOp = new OperationId(Owner, opKey);
                if (tx.BaseSnapshot.FindOperation(cogOp) is { Status: OperationStatus.Running } &&
                    !_activities.TryReleaseCognition(tx, cogOp, reason, complete: false))
                    return false;
            }
            var aborted = active with
            {
                Status = CognitionRequestStatus.Aborted,
                FinishedAt = tx.Now,
                FinishedRevision = tx.BaseSnapshot.Revision + 1,
                OutcomeCode = reason
            };
            // A17：绝不伪造观察确认，绝不修改业务未读，绝不自动恢复所有已暂停活动。
            Save(tx, AppendHistory(state with { ActiveTurn = null, TotalAborted = state.TotalAborted + 1 }, aborted));
            Fact(tx, "cognition.aborted", active.RequestId.ToString("N"), reason);
            return true;
        }

        var queued = state.Queued.SingleOrDefault(x => x.RequestId == input.RequestId);
        if (queued is not null)
        {
            var aborted = queued with
            {
                Status = CognitionRequestStatus.Aborted,
                FinishedAt = tx.Now,
                FinishedRevision = tx.BaseSnapshot.Revision + 1,
                OutcomeCode = reason
            };
            Save(tx, AppendHistory(state with { Queued = state.Queued.Remove(queued), TotalAborted = state.TotalAborted + 1 }, aborted));
            Fact(tx, "cognition.aborted", queued.RequestId.ToString("N"), reason);
            return true;
        }

        return false;
    }

    private bool ApplyIncapacity(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<IncapacityInput>(command);
        var reason = AttentionMath.Key(input.Reason, 64, nameof(input.Reason));
        var affected = input.AffectedKeys.Select(k => new ActivityId(k)).ToArray();
        var state = Load(tx);
        var activeCog = state.ActiveTurn?.OperationKey is { } key ? new OperationId(Owner, key) : (OperationId?)null;

        if (!_activities.TryInvalidateForIncapacity(tx, affected, activeCog, reason))
            return false;

        var next = state with { Incapacitated = true, IncapacityReason = reason, ActiveTurn = null, Queued = [] };
        if (state.ActiveTurn is { } active)
        {
            next = AppendHistory(next, active with
            {
                Status = CognitionRequestStatus.Invalidated,
                FinishedAt = tx.Now,
                FinishedRevision = tx.BaseSnapshot.Revision + 1,
                OutcomeCode = reason
            });
            Fact(tx, "cognition.invalidated", active.RequestId.ToString("N"), reason);
        }
        foreach (var q in state.Queued)
        {
            next = AppendHistory(next, q with
            {
                Status = CognitionRequestStatus.Invalidated,
                FinishedAt = tx.Now,
                FinishedRevision = tx.BaseSnapshot.Revision + 1,
                OutcomeCode = reason
            });
            Fact(tx, "cognition.invalidated", q.RequestId.ToString("N"), reason);
        }

        Save(tx, next);
        Fact(tx, "capability.incapacitated", Owner.Value, reason);
        return true;
    }

    private bool RestoreCapability(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<ReasonOnlyInput>(command);
        var reason = AttentionMath.Key(input.Reason, 64, nameof(input.Reason));
        var state = Load(tx);
        if (!state.Incapacitated) return false;
        Save(tx, state with { Incapacitated = false, IncapacityReason = null });
        Fact(tx, "capability.restored", Owner.Value, reason);
        return true;
    }

    private CognitionState AppendHistory(CognitionState state, TurnRow terminal)
    {
        var history = state.History.Add(terminal);
        if (history.Length > Options.HistoryCapacity)
            history = history.RemoveAt(0);
        return state with { History = history };
    }

    private CognitionState Load(RuntimeSnapshot snapshot) =>
        snapshot.TryReadState(Owner, StateKey, out var value) ? Decode<CognitionState>(value!.Value) : CognitionState.Empty;
    private static CognitionState Load(RuntimeTransaction tx) =>
        tx.ReadState(StateKey) is { } value ? Decode<CognitionState>(value.Value) : CognitionState.Empty;
    private static void Save(RuntimeTransaction tx, CognitionState state) =>
        tx.SetState(StateKey, JsonSerializer.SerializeToElement(state));
    private static T Input<T>(RuntimeCommand command) where T : class =>
        Decode<T>(command.Payload ?? throw new ArgumentException("缺少认知命令载荷。"));
    private static T Decode<T>(JsonElement element) where T : class =>
        element.Deserialize<T>() ?? throw new ArgumentException("认知数据无法反序列化。");
    private static void Fact(RuntimeTransaction tx, string topic, string key, string detail) =>
        tx.PublishFact(tx.Owner.Value + "." + topic, payload: JsonSerializer.SerializeToElement(new { key, detail }));

    private sealed record GoalRow(string Key, string Title, LifeGoalStatus Status, string? LinkedActivity,
        string? ProgressNote, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
    {
        internal LifeGoalRecord ToModel() => new(Key, Title, Status,
            LinkedActivity is null ? null : new ActivityId(LinkedActivity), ProgressNote, CreatedAt, UpdatedAt);
    }

    private sealed record ObservationDto(string Stimulus, long Version, DateTimeOffset At,
        string Modality, string? Content, bool Ack)
    {
        internal static ObservationDto From(PerceptionObservation o) =>
            new(o.Stimulus.Value, o.SourceRevision, o.NoticedAt, o.Descriptor.Modality, o.Descriptor.ContentReference, o.Acknowledged);
        internal PerceptionObservation ToModel() =>
            new(new StimulusId(Stimulus), Version, At, new StimulusDescriptor(Modality, Content), Ack);
    }

    private sealed record MotivationSummaryDto(string Id, string Source, string Kind, DateTimeOffset Created,
        string? SourceStimulus, DateTimeOffset? Expires, long Version, StimulusIntensity Intensity,
        decimal? SalienceOverride, decimal? Urgency, decimal? Relevance, decimal? Attraction, decimal? Novelty,
        bool IsGoalRelated, NeedDecisionTier Tier)
    {
        internal static MotivationSummaryDto From(ActiveMotivation m) => new(
            m.Signal.Id.Value, m.Signal.Source, m.Signal.Kind, m.Signal.CreatedAt, m.Signal.SourceStimulus?.Value,
            m.Signal.ExpiresAt, m.Revision, m.Intensity, m.SalienceOverride, m.Urgency, m.Relevance,
            m.Attraction, m.Novelty, m.IsGoalRelated, m.DecisionTier);
        internal ActiveMotivation ToModel() => new(
            new Motivation.MotivationSignal(new MotivationId(Id), Source, Kind, Created,
                SourceStimulus is null ? null : new StimulusId(SourceStimulus), Expires),
            Version, Intensity, SalienceOverride, Urgency, Relevance, Attraction, Novelty, IsGoalRelated, Tier);
    }

    private sealed record RecoveryDto(string Activity, ResumePolicy Policy, DateTimeOffset Suspended,
        string? Trigger, DateTimeOffset? Expires, string? Context, string? ProgressRef)
    {
        internal static RecoveryDto From(ResumeIntention r) => new(
            r.Activity.Value, r.Policy, r.SuspendedAt, r.TriggeringIntention?.Value, r.ValidUntil,
            r.Context?.Value, r.ProgressReference);
        internal ResumeIntention ToModel() => new(
            new ActivityId(Activity), Policy, Suspended,
            Trigger is null ? null : new IntentionId(Trigger), Expires,
            Context is null ? null : new ContextId(Context), ProgressRef);
    }

    private sealed record FrameDto(Guid RequestId, string SessionId, DateTimeOffset FramedAt, long FramedRevision,
        string? Place, string? Interrupted, ImmutableArray<ObservationDto> Delivered,
        ImmutableArray<MotivationSummaryDto> Motivations, ImmutableArray<ObservationDto> Recent,
        ImmutableArray<RecoveryDto> Recoveries, ImmutableArray<GoalRow> Goals, ImmutableArray<string> Actions)
    {
        internal CognitionFrame ToModel() => new(
            RequestId, SessionId, FramedAt, FramedRevision, Place,
            Interrupted is null ? null : new ActivityId(Interrupted),
            [.. Delivered.Select(x => x.ToModel())],
            [.. Motivations.Select(x => x.ToModel())],
            [.. Recent.Select(x => x.ToModel())],
            [.. Recoveries.Select(x => x.ToModel())],
            [.. Goals.Select(x => x.ToModel())],
            Actions);
    }

    private sealed record IntentionDto(string Id, string ActionKey, BehaviorIntentionStatus Status,
        DateTimeOffset CreatedAt, string? SourceStimulus, string? TargetActivity)
    {
        internal BehaviorIntention ToModel() => new(
            new IntentionId(Id), ActionKey, Status, CreatedAt,
            SourceStimulus is null ? null : new StimulusId(SourceStimulus),
            TargetActivity is null ? null : new ActivityId(TargetActivity));
    }

    private sealed record TurnRow(
        Guid RequestId, string SessionId, string? IdempotencyKey, CognitionRequestStatus Status, bool RequiresResponse,
        DateTimeOffset EnqueuedAt, long EnqueuedRevision, DateTimeOffset? Deadline, string? ExpectedContext,
        DateTimeOffset? ClaimedAt, long? ClaimedRevision, DateTimeOffset? FinishedAt, long? FinishedRevision,
        ImmutableArray<TriggerDto> Triggers, ImmutableArray<TriggerDto> DeliveredTriggers,
        string? InterruptedActivity, ExecutionMode? InterruptedMode, string? OperationKey,
        FrameDto? Frame, IntentionDto? Intention, CognitionActionKind? ActionKind, string? OutcomeCode, int ReplanCount)
    {
        internal CognitionTurnRecord ToModel(NamespaceId owner) => new(
            RequestId, SessionId, IdempotencyKey, Status, RequiresResponse,
            EnqueuedAt, EnqueuedRevision, Deadline,
            ExpectedContext is null ? null : new ContextId(ExpectedContext),
            ClaimedAt, ClaimedRevision, FinishedAt, FinishedRevision,
            [.. Triggers.Select(x => x.ToModel())],
            [.. DeliveredTriggers.Select(x => x.ToModel())],
            InterruptedActivity is null ? null : new ActivityId(InterruptedActivity),
            InterruptedMode,
            OperationKey is null ? null : new OperationId(owner, OperationKey),
            Frame?.ToModel(),
            Intention?.ToModel(),
            ActionKind, OutcomeCode, ReplanCount);
    }

    private sealed record CognitionState(
        bool Incapacitated,
        string? IncapacityReason,
        TurnRow? ActiveTurn,
        ImmutableArray<TurnRow> Queued,
        ImmutableArray<TurnRow> History,
        ImmutableArray<GoalRow> Goals,
        int TotalEnqueued,
        int TotalClaimed,
        int TotalCompleted,
        int TotalRejectedActions,
        int TotalCancelledStale,
        int TotalAborted)
    {
        internal static CognitionState Empty { get; } = new(false, null, null, [], [], [], 0, 0, 0, 0, 0, 0);
    }
}
