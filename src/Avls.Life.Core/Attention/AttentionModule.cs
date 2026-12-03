// ============================================================================
// 模块分层：A2b - 注意力动态竞争与动机模块 (Avls.Life.Core.Attention)
// 文件职责：维持个体独立 AttentionState，执行确定性 decimal Q/B/K 仲裁与归因；
//           不启动外部认知服务，不创建或中止活动/任务，也不伪造真实观察。
// ============================================================================

using System.Collections.Immutable;
using System.Text.Json;
using Avls.Kernel.Common;
using Avls.Kernel.Hosting;
using Avls.Life.Core.Activities;
using Avls.Life.Core.Common;
using Avls.Life.Core.Motivation;
using Avls.Life.Core.Perception;
using static Avls.Life.Core.Attention.AttentionCommands;

namespace Avls.Life.Core.Attention;

/// <summary>装配于单写协调器的注意力动态竞争模块；所有竞争结果均为候选与归因，不是行动承诺。</summary>
public sealed class AttentionModule
{
    private const string BaselineKey = "a2b.baseline";
    private const string ModifierKey = "a2b.modifiers";
    private const string StateKey = "a2b.state";
    private const int MaxMotivationSources = 64;
    private const int MaxFeedbackEntries = 256;

    private readonly PerceptionModule _perception;
    private readonly LifeActivityModule? _activities;
    private readonly ImmutableArray<NamespaceId> _modifierSources;
    private readonly ImmutableDictionary<(NamespaceId Source, StimulusKind Kind, string? Modality), StimulusScoringRule> _rules;

    /// <summary>可信注意力协调者命名空间。</summary>
    public NamespaceId Owner { get; }
    /// <summary>权威个体基线（含单一疲劳真值）的写入命名空间。</summary>
    public NamespaceId BodyOwner { get; }
    /// <summary>当前模块冻结的标定配置。</summary>
    public AttentionProfile Profile { get; }
    /// <summary>须由宿主装配到协调器的全部命令。</summary>
    public ImmutableArray<RuntimeCommandRegistration> Commands { get; }

    /// <summary>构造并冻结注意力竞争模块；无隐式模型依赖、无跨命名空间写入。</summary>
    /// <param name="owner">可信注意力协调者命名空间。</param>
    /// <param name="perception">提供当前活跃刺激真源的感知模块。</param>
    /// <param name="activities">可选活动模块，用于只读获取当前独占前景。</param>
    /// <param name="profile">可选可版本化标定配置；默认 <see cref="AttentionProfile.Default"/>。</param>
    /// <param name="rules">可选核心刺激评分与三层路由规则表。</param>
    /// <param name="modifierSources">可选已授权写入受控修饰器的来源命名空间（最多 64 个）。</param>
    /// <param name="bodyOwner">可选权威基线写入命名空间；为空时默认使用 <paramref name="owner"/>。</param>
    public AttentionModule(
        NamespaceId owner,
        PerceptionModule perception,
        LifeActivityModule? activities = null,
        AttentionProfile? profile = null,
        IEnumerable<StimulusScoringRule>? rules = null,
        IEnumerable<NamespaceId>? modifierSources = null,
        NamespaceId? bodyOwner = null)
    {
        ArgumentNullException.ThrowIfNull(perception);
        if (!owner.IsValid || owner.IsKernel)
            throw new ArgumentException("注意力协调者命名空间无效或为保留值。", nameof(owner));
        var resolvedBody = bodyOwner ?? owner;
        if (!resolvedBody.IsValid || resolvedBody.IsKernel)
            throw new ArgumentException("基线权威命名空间无效或为保留值。", nameof(bodyOwner));

        var modArray = modifierSources?.ToArray() ?? [];
        if (modArray.Length > 64 || modArray.Any(x => !x.IsValid || x.IsKernel) ||
            modArray.Distinct().Count() != modArray.Length)
            throw new ArgumentException("修饰器来源须合法、唯一且不超过 64 个。", nameof(modifierSources));

        var ruleBuilder = ImmutableDictionary.CreateBuilder<(NamespaceId, StimulusKind, string?), StimulusScoringRule>();
        if (rules is not null)
        {
            foreach (var rule in rules)
            {
                ArgumentNullException.ThrowIfNull(rule);
                var key = (rule.Source, rule.Kind, rule.Modality);
                if (!ruleBuilder.TryAdd(key, rule))
                    throw new ArgumentException($"存在重复的刺激评分规则：{rule.Source}/{rule.Kind}/{rule.Modality ?? "*"}。", nameof(rules));
            }
        }

        Owner = owner;
        BodyOwner = resolvedBody;
        _perception = perception;
        _activities = activities;
        Profile = profile ?? AttentionProfile.Default;
        _modifierSources = [.. modArray.OrderBy(x => x)];
        _rules = ruleBuilder.ToImmutable();

        var regs = ImmutableArray.CreateBuilder<RuntimeCommandRegistration>();
        regs.Add(new(BodyOwner, BaselineName, UpdateBaseline));
        foreach (var source in _modifierSources)
        {
            regs.Add(new(source, UpsertModifierName, UpsertModifier));
            regs.Add(new(source, RevokeModifierName, RevokeModifier));
            regs.Add(new(source, ExpireModifierName, ExpireModifier));
        }
        regs.Add(new(Owner, UpsertMotivationName, UpsertMotivation));
        regs.Add(new(Owner, WithdrawMotivationName, WithdrawMotivation));
        regs.Add(new(Owner, ExpireMotivationName, ExpireMotivation));
        regs.Add(new(Owner, RecordSwitchName, RecordSwitch));
        regs.Add(new(Owner, RecordFeedbackName, RecordFeedback));
        regs.Add(new(Owner, EvaluateName, Evaluate));
        Commands = regs.ToImmutable();
    }

    /// <summary>读取已提交快照上的独立 AttentionState 视图。</summary>
    /// <param name="snapshot">已提交的运行时快照。</param>
    /// <returns>不可变状态视图。</returns>
    public AttentionStateView Read(RuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var now = snapshot.Now;
        var baseline = ReadBaseline(snapshot, null).ToBaseline();
        var modifiers = ReadActiveModifiers(snapshot, null, now);
        var state = ReadState(snapshot, null);
        var activeMotivations = ActiveMotivations(state, now);
        var recent = PruneWindow(state.RecentCognitionAt, now, Profile.BudgetWindow);
        var remainingBudget = Math.Max(0, Profile.MaxCognitionRequestsPerWindow - recent.Length);
        var foreground = _activities?.Read(snapshot).Foreground;
        var capacities = ComputeDerivedCapacities(baseline.Fatigue, modifiers);
        return new AttentionStateView(
            snapshot.Revision,
            now,
            foreground,
            baseline,
            [.. modifiers.Select(x => x.ToModifier())],
            [.. activeMotivations.Select(x => x.ToActive())],
            state.Contending,
            state.LastSwitchAt,
            state.LastInternalOpportunityAt,
            recent.Length,
            remainingBudget,
            capacities,
            state.LastEvaluation?.ToResult());
    }

    /// <summary>无副作用地预览一次确定性注意力仲裁与完整 Q/B/K 归因。</summary>
    /// <param name="snapshot">已提交的运行时快照。</param>
    /// <returns>仲裁与归因结果。</returns>
    public AttentionEvaluationResult PreviewEvaluate(RuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return ComputeEvaluation(snapshot, null, snapshot.Now, consumeBudget: false).Result;
    }

    private bool UpdateBaseline(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<BaselineInput>(command);
        var current = ReadBaseline(tx.BaseSnapshot, tx);
        if (input.SourceRevision <= current.Watermark ||
            !InUnit(input.Fatigue) || !InUnit(input.Engagement) || !InUnit(input.Stability) ||
            !InUnit(input.BaseResponsiveness) || !InUnit(input.Boredom) || !InUnit(input.GoalPressure))
            return false;

        var next = new BaselineRow(input.Fatigue, input.Engagement, input.Stability, input.BaseResponsiveness,
            input.Boredom, input.GoalPressure, input.Sleeping, input.SourceRevision);
        tx.SetState(BaselineKey, JsonSerializer.SerializeToElement(next));
        Fact(tx, "baseline.updated", BodyOwner.Value, input.SourceRevision);
        return true;
    }

    private bool UpsertModifier(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<ModifierInput>(command);
        if (!Enum.IsDefined(input.Scope)) return false;
        var key = AttentionMath.Key(input.Key, 64, nameof(input.Key));
        var reason = AttentionMath.Key(input.Reason, 64, nameof(input.Reason));
        if (IsCapacityScope(input.Scope))
        {
            if (input.Delta != decimal.Truncate(input.Delta) || input.Delta is < -100m or > 100m)
                return false;
        }
        else if (input.Delta is < -1m or > 1m)
        {
            return false;
        }

        var bucket = ReadModifierBucket(tx);
        var existing = bucket.Items.SingleOrDefault(x => x.Key == key);
        var remaining = bucket.Items.RemoveAll(x => x.Key == key);
        var expires = input.ExpiresAt?.ToUniversalTime();
        var stamp = bucket.NextStamp + 1;
        tx.CancelTimer(ModTimer(key));

        if (expires <= tx.Now)
        {
            if (existing is not null)
                Fact(tx, "modifier.expired", key, stamp);
            tx.SetState(ModifierKey, JsonSerializer.SerializeToElement(new ModifierBucket(stamp, remaining)));
            return true;
        }

        if (remaining.Length >= Profile.MaxModifiersPerSource) return false;
        if (expires is { } expiry && !tx.TryScheduleTimer(ModTimer(key), expiry, ExpireModifierName,
                JsonSerializer.SerializeToElement(new ExpireModifierInput(key, stamp))))
            return false;

        var row = new ModifierRow(tx.Owner.Value, key, input.Scope, input.Delta, expires, reason, stamp);
        tx.SetState(ModifierKey, JsonSerializer.SerializeToElement(new ModifierBucket(stamp, remaining.Add(row))));
        Fact(tx, existing is null ? "modifier.added" : "modifier.updated", key, stamp);
        return true;
    }

    private static bool RevokeModifier(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<RevokeModifierInput>(command);
        var key = AttentionMath.Key(input.Key, 64, nameof(input.Key));
        var bucket = ReadModifierBucket(tx);
        var existing = bucket.Items.SingleOrDefault(x => x.Key == key);
        if (existing is null) return false;
        tx.CancelTimer(ModTimer(key));
        tx.SetState(ModifierKey, JsonSerializer.SerializeToElement(
            bucket with { Items = bucket.Items.Remove(existing) }));
        Fact(tx, "modifier.revoked", key, existing.Stamp);
        return true;
    }

    private static bool ExpireModifier(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<ExpireModifierInput>(command);
        var bucket = ReadModifierBucket(tx);
        var existing = bucket.Items.SingleOrDefault(x => x.Key == input.Key);
        if (existing is null || existing.Stamp != input.Stamp || existing.Expires is null || existing.Expires > tx.Now)
            return false;
        tx.CancelTimer(ModTimer(existing.Key));
        tx.SetState(ModifierKey, JsonSerializer.SerializeToElement(
            bucket with { Items = bucket.Items.Remove(existing) }));
        Fact(tx, "modifier.expired", existing.Key, existing.Stamp);
        return true;
    }

    private bool UpsertMotivation(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<MotivationInput>(command);
        if (!Enum.IsDefined(input.Intensity) || !Enum.IsDefined(input.DecisionTier) || input.Version < 0 ||
            (input.SalienceOverride is { } so && !InUnit(so)) ||
            (input.Urgency is { } u && !InUnit(u)) ||
            (input.Relevance is { } r && !InUnit(r)) ||
            (input.Attraction is { } a && !InUnit(a)) ||
            (input.Novelty is { } n && !InUnit(n)))
            return false;

        var id = new MotivationId(input.Id);
        var source = AttentionMath.Key(input.Source, 64, nameof(input.Source));
        var kind = AttentionMath.Key(input.Kind, 64, nameof(input.Kind));
        if (input.SourceStimulus is not null) _ = new StimulusId(input.SourceStimulus);

        var state = ReadState(tx.BaseSnapshot, tx);
        var watermarkRow = state.Watermarks.SingleOrDefault(x => x.Source == source);
        if (watermarkRow is null && state.Watermarks.Length >= MaxMotivationSources) return false;
        if (input.Version <= (watermarkRow?.Watermark ?? -1)) return false;

        var previous = state.Motivations.SingleOrDefault(x => x.Id == id.Value);
        if (previous is not null && previous.Source != source) return false;

        var remaining = state.Motivations.RemoveAll(x => x.Id == id.Value);
        var expires = input.ExpiresAt?.ToUniversalTime();
        var alreadyExpired = expires <= tx.Now;
        if (!alreadyExpired && remaining.Length >= Profile.MaxActiveMotivations) return false;

        tx.CancelTimer(MotTimer(id.Value));
        var contending = state.Contending;
        if (!alreadyExpired)
        {
            var row = new MotivationRow(id.Value, source, kind, input.Version, previous?.Created ?? tx.Now, tx.Now,
                expires, input.Intensity, input.SourceStimulus, input.SalienceOverride, input.Urgency,
                input.Relevance, input.Attraction, input.Novelty, input.IsGoalRelated, input.DecisionTier);
            if (expires is { } expiry && !tx.TryScheduleTimer(MotTimer(id.Value), expiry, ExpireMotivationName,
                    JsonSerializer.SerializeToElement(new ExpireMotivationInput(id.Value, input.Version))))
                return false;
            remaining = remaining.Add(row);
            Fact(tx, previous is null ? "motivation.registered" : "motivation.updated", id.Value, input.Version);
        }
        else if (previous is not null)
        {
            contending = contending.Remove(MotivationKey(id));
            Fact(tx, "motivation.expired", id.Value, input.Version);
        }

        var nextWatermarks = watermarkRow is null
            ? state.Watermarks.Add(new(source, input.Version))
            : state.Watermarks.Replace(watermarkRow, watermarkRow with { Watermark = input.Version });

        SaveState(tx, state with { Watermarks = nextWatermarks, Motivations = remaining, Contending = contending });
        return true;
    }

    private bool WithdrawMotivation(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<WithdrawMotivationInput>(command);
        var id = new MotivationId(input.Id);
        var source = AttentionMath.Key(input.Source, 64, nameof(input.Source));
        var state = ReadState(tx.BaseSnapshot, tx);
        var watermarkRow = state.Watermarks.SingleOrDefault(x => x.Source == source);
        if (watermarkRow is null && state.Watermarks.Length >= MaxMotivationSources) return false;
        if (input.Version <= (watermarkRow?.Watermark ?? -1)) return false;

        var active = state.Motivations.SingleOrDefault(x => x.Id == id.Value);
        if (active is not null && active.Source != source) return false;

        var contending = state.Contending;
        if (active is not null)
        {
            tx.CancelTimer(MotTimer(id.Value));
            contending = contending.Remove(MotivationKey(id));
            Fact(tx, "motivation.withdrawn", id.Value, input.Version);
        }

        var nextWatermarks = watermarkRow is null
            ? state.Watermarks.Add(new(source, input.Version))
            : state.Watermarks.Replace(watermarkRow, watermarkRow with { Watermark = input.Version });

        SaveState(tx, state with
        {
            Watermarks = nextWatermarks,
            Motivations = active is null ? state.Motivations : state.Motivations.Remove(active),
            Contending = contending
        });
        return true;
    }

    private bool ExpireMotivation(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<ExpireMotivationInput>(command);
        var state = ReadState(tx.BaseSnapshot, tx);
        var active = state.Motivations.SingleOrDefault(x => x.Id == input.Id);
        if (active is null || active.Version != input.Version || active.Expires is null || active.Expires > tx.Now)
            return false;
        tx.CancelTimer(MotTimer(active.Id));
        SaveState(tx, state with
        {
            Motivations = state.Motivations.Remove(active),
            Contending = state.Contending.Remove("mot:" + active.Id)
        });
        Fact(tx, "motivation.expired", active.Id, active.Version);
        return true;
    }

    internal bool IsMotivationActive(RuntimeSnapshot snapshot, RuntimeTransaction? tx, DateTimeOffset now,
        MotivationId id, long revision, out ActiveMotivation? motivation)
    {
        var row = ActiveMotivations(ReadState(snapshot, tx), now)
            .SingleOrDefault(x => x.Id == id.Value && x.Version == revision);
        motivation = row?.ToActive();
        return row is not null;
    }

    internal bool TryRecordFocusSwitch(RuntimeTransaction tx)
    {
        if (tx.Owner != Owner) return false;
        var state = ReadState(tx.BaseSnapshot, tx);
        SaveState(tx, state with { LastSwitchAt = tx.Now });
        Fact(tx, "focus.switch-recorded", Owner.Value, tx.BaseSnapshot.Revision + 1);
        return true;
    }

    private bool RecordSwitch(RuntimeTransaction tx, RuntimeCommand command) => TryRecordFocusSwitch(tx);

    private bool RecordFeedback(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<FeedbackInput>(command);
        return TryRecordFeedback(tx, input);
    }

    internal bool TryRecordFeedback(RuntimeTransaction tx, FeedbackInput input)
    {
        if (tx.Owner != Owner || !Enum.IsDefined(input.Intensity) || !Enum.IsDefined(input.Kind) ||
            input.Version < 0 || !InUnit(input.Salience) || input.HabituationDelta is < -1m or > 1m ||
            input.CooldownTicks < 0 || input.SuppressTicks < 0)
            return false;

        var key = AttentionMath.Key(input.Key, 180, nameof(input.Key));
        var state = ReadState(tx.BaseSnapshot, tx);
        var existing = state.Feedback.SingleOrDefault(x => x.Key == key);
        var cooldownUntil = input.CooldownTicks is { } cd && cd > 0
            ? tx.Now.AddTicks(cd)
            : (input.Kind != CandidateFeedbackKind.CognitionRequested && Profile.DefaultCooldown > TimeSpan.Zero
                ? tx.Now + Profile.DefaultCooldown
                : existing?.CooldownUntil);
        var recent = PruneWindow(state.RecentCognitionAt, tx.Now, Profile.BudgetWindow);
        var lastInternal = state.LastInternalOpportunityAt;
        var contending = state.Contending;

        FeedbackRow updated;
        if (input.Kind == CandidateFeedbackKind.CognitionRequested)
        {
            recent = recent.Add(tx.Now);
            if (input.IsInternal) lastInternal = tx.Now;
            var hab = AttentionMath.Clip((existing?.Habituation ?? 0m) + input.HabituationDelta, 0m, 1m);
            updated = existing is null
                ? new(key, input.Version, input.Intensity, input.Salience, hab, cooldownUntil, null, 0, tx.Now)
                : existing with { Habituation = hab, CooldownUntil = MaxTime(existing.CooldownUntil, cooldownUntil), UpdatedAt = tx.Now };
        }
        else
        {
            var hab = AttentionMath.Clip((existing?.Habituation ?? 0m) + input.HabituationDelta, 0m, 1m);
            var suppressUntil = input.SuppressTicks is { } st ? tx.Now.AddTicks(st) : (DateTimeOffset?)null;
            var mode = input.Kind == CandidateFeedbackKind.DismissedContinue ? 1 : 2;
            updated = new(key, input.Version, input.Intensity, input.Salience, hab, cooldownUntil, suppressUntil, mode, tx.Now);
            contending = contending.Remove(key);
        }

        var nextFeedback = existing is null ? state.Feedback.Add(updated) : state.Feedback.Replace(existing, updated);
        nextFeedback = PruneFeedback(nextFeedback, tx.BaseSnapshot, state, tx.Now);
        SaveState(tx, state with
        {
            Feedback = nextFeedback,
            RecentCognitionAt = recent,
            LastInternalOpportunityAt = lastInternal,
            Contending = contending
        });
        Fact(tx, "feedback." + input.Kind.ToString().ToLowerInvariant(), key, input.Version);
        return true;
    }

    private bool Evaluate(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<EvaluateInput>(command);
        var computed = ComputeEvaluation(tx.BaseSnapshot, tx, tx.Now, input.ConsumeBudget);
        SaveState(tx, computed.NextState);
        Fact(tx, "attention.evaluated", Profile.Version, computed.Result.Selected.Length);
        return true;
    }

    private (AttentionEvaluationResult Result, AttentionState NextState) ComputeEvaluation(
        RuntimeSnapshot snapshot, RuntimeTransaction? tx, DateTimeOffset now, bool consumeBudget)
    {
        var baseline = ReadBaseline(snapshot, tx).ToBaseline();
        var modifiers = ReadActiveModifiers(snapshot, tx, now);
        var state = ReadState(snapshot, tx);
        var foreground = _activities?.Read(snapshot).Foreground;
        var hasForeground = foreground is not null ||
            (_activities is not null && snapshot.GetResourceAllocations(_activities.ForegroundResource).Any(x => x.Amount.Ticks > 0));

        var barrierMod = BoundModifiers(modifiers, AttentionModifierScope.Barrier,
            Profile.MaxModifierPerSource, Profile.MaxTotalBarrierModifier);
        var extRespMod = BoundModifiers(modifiers, AttentionModifierScope.ExternalResponsiveness,
            Profile.MaxModifierPerSource, Profile.MaxTotalResponsivenessModifier);
        var intRespMod = BoundModifiers(modifiers, AttentionModifierScope.InternalResponsiveness,
            Profile.MaxModifierPerSource, Profile.MaxTotalResponsivenessModifier);

        var rExt = AttentionMath.Clip(
            baseline.BaseResponsiveness - Profile.FatigueResponsivenessSlope * baseline.Fatigue + extRespMod.Bounded,
            Profile.MinExternalResponsiveness, 1.00m);
        var rInt = AttentionMath.Clip(
            Profile.InternalResponsiveness + intRespMod.Bounded,
            Profile.MinInternalResponsiveness, 1.00m);

        BarrierBreakdown barrier;
        if (hasForeground)
        {
            var engC = Profile.EngagementWeight * baseline.Engagement;
            var stabC = Profile.StabilityWeight * baseline.Stability;
            var fatC = -Profile.FatigueBarrierWeight * baseline.Fatigue;
            var effB = AttentionMath.Clip(Profile.FocusedBaseBarrier + engC + stabC + fatC + barrierMod.Bounded,
                Profile.BarrierFloor, Profile.BarrierCeiling);
            barrier = new(true, Profile.FocusedBaseBarrier, engC, stabC, fatC,
                barrierMod.Raw, barrierMod.Bounded, effB, barrierMod.Applied);
        }
        else
        {
            var effB = AttentionMath.Clip(Profile.IdleBaseBarrier + barrierMod.Bounded,
                Profile.IdleBarrierFloor, Profile.IdleBarrierCeiling);
            barrier = new(false, Profile.IdleBaseBarrier, 0m, 0m, 0m,
                barrierMod.Raw, barrierMod.Bounded, effB, barrierMod.Applied);
        }

        var capacities = ComputeDerivedCapacities(baseline.Fatigue, modifiers);
        var contendingBefore = state.Contending.ToHashSet(StringComparer.Ordinal);
        var feedbackMap = state.Feedback.ToDictionary(x => x.Key, StringComparer.Ordinal);

        var scored = new List<ScoredCandidate>();
        foreach (var live in _perception.ReadCurrentAt(snapshot, now))
        {
            var key = StimulusKey(live.Record.Id);
            var rule = MatchRule(new NamespaceId(live.Record.Source), live.Record.Kind, live.Record.Descriptor.Modality);
            var fb = feedbackMap.GetValueOrDefault(key);
            var u = ComputeUrgency(rule?.BaseUrgency ?? Profile.DefaultUrgency, live.Deadline, now);
            var s = StimulusIntensityScale.ToDecimal(live.Intensity);
            var rel = rule?.Relevance ?? Profile.DefaultRelevance;
            var attr = rule?.Attraction ?? Profile.DefaultAttraction;
            var nov = rule?.Novelty ?? Profile.DefaultNovelty;
            var hab = AttentionMath.Clip((rule?.BaseHabituation ?? Profile.DefaultHabituation) + (fb?.Habituation ?? 0m), 0m, 1m);
            var qRaw = AttentionMath.Clip(
                Profile.UrgencyWeight * u + Profile.SalienceWeight * s + Profile.RelevanceWeight * rel +
                Profile.AttractionWeight * attr + Profile.NoveltyWeight * nov - Profile.HabituationWeight * hab,
                0m, 1m);
            var qEff = AttentionMath.Clip(rExt * qRaw, 0m, 1m);
            var isRelated = rule?.IsGoalRelated ?? false;
            var switchCost = !hasForeground
                ? Profile.IdleSwitchCost
                : (rule?.SwitchCostOverride ?? (isRelated ? Profile.RelatedSwitchCost : Profile.DefaultSwitchCost));
            var margin = qEff - barrier.EffectiveBarrier - switchCost;
            var wasContending = contendingBefore.Contains(key);
            var isContending = wasContending ? margin >= -Profile.HysteresisMargin : margin >= 0m;
            var tier = rule?.DecisionTier ?? NeedDecisionTier.ExplicitCognition;
            var bypass = rule?.TrustedUrgentBypass ?? false;
            scored.Add(new(key, false, live.Record.Id, null, live.Record.Source, live.Record.SourceRevision,
                live.Intensity, s, isRelated, tier, new(u, s, rel, attr, nov, hab, qRaw, rExt, qEff),
                switchCost, margin, wasContending, isContending, bypass, fb));
        }

        foreach (var mot in ActiveMotivations(state, now))
        {
            var motId = new MotivationId(mot.Id);
            var key = MotivationKey(motId);
            var fb = feedbackMap.GetValueOrDefault(key);
            var u = mot.Urgency ?? Profile.DefaultUrgency;
            var s = mot.SalienceOverride ?? StimulusIntensityScale.ToDecimal(mot.Intensity);
            var rel = mot.Relevance ?? Profile.DefaultRelevance;
            var attr = mot.Attraction ?? Profile.DefaultAttraction;
            var nov = mot.Novelty ?? Profile.DefaultNovelty;
            var hab = AttentionMath.Clip(Profile.DefaultHabituation + (fb?.Habituation ?? 0m), 0m, 1m);
            var qRaw = AttentionMath.Clip(
                Profile.UrgencyWeight * u + Profile.SalienceWeight * s + Profile.RelevanceWeight * rel +
                Profile.AttractionWeight * attr + Profile.NoveltyWeight * nov - Profile.HabituationWeight * hab,
                0m, 1m);
            var qEff = AttentionMath.Clip(rInt * qRaw, 0m, 1m);
            var switchCost = !hasForeground
                ? Profile.IdleSwitchCost
                : (mot.IsGoalRelated ? Profile.RelatedSwitchCost : Profile.DefaultSwitchCost);
            var margin = qEff - barrier.EffectiveBarrier - switchCost;
            var wasContending = contendingBefore.Contains(key);
            var isContending = wasContending ? margin >= -Profile.HysteresisMargin : margin >= 0m;
            scored.Add(new(key, true, null, motId, mot.Source, mot.Version, mot.Intensity, s,
                mot.IsGoalRelated, mot.DecisionTier, new(u, s, rel, attr, nov, hab, qRaw, rInt, qEff),
                switchCost, margin, wasContending, isContending, false, fb));
        }

        var ordered = scored
            .OrderByDescending(x => x.Bypass)
            .ThenByDescending(x => x.Margin)
            .ThenBy(x => x.Key, StringComparer.Ordinal)
            .ToArray();

        var recent = PruneWindow(state.RecentCognitionAt, now, Profile.BudgetWindow);
        var remainingCognition = Math.Max(0, Profile.MaxCognitionRequestsPerWindow - recent.Length);
        var lastInternal = state.LastInternalOpportunityAt;
        var selectedCount = 0;
        var cognitionHints = 0;
        var perSource = new Dictionary<string, int>(StringComparer.Ordinal);
        var nextContending = ImmutableArray.CreateBuilder<string>();
        var evaluations = ImmutableArray.CreateBuilder<CandidateEvaluation>(ordered.Length);
        var selected = ImmutableArray.CreateBuilder<CandidateEvaluation>();

        foreach (var item in ordered)
        {
            if (item.IsContending) nextContending.Add(item.Key);
            CandidateOutcome outcome;
            string reason;

            if (!item.IsContending)
            {
                outcome = CandidateOutcome.BelowThreshold;
                reason = item.WasContending ? "dropped_below_hysteresis" : "margin_negative";
            }
            else if (baseline.IsSleepingOrUnresponsive && !item.Bypass)
            {
                outcome = CandidateOutcome.SuppressedBySleep;
                reason = "sleeping_or_unresponsive";
            }
            else if (IsSuppressedByFeedback(item, now, out var suppressionReason))
            {
                outcome = CandidateOutcome.SuppressedBySatisfaction;
                reason = suppressionReason;
            }
            else if (!item.Bypass && item.Feedback?.CooldownUntil is { } cdUntil && now < cdUntil)
            {
                outcome = CandidateOutcome.SuppressedByCooldown;
                reason = "candidate_cooldown";
            }
            else if (item.IsInternal && !item.Bypass && item.Tier == NeedDecisionTier.ExplicitCognition &&
                Profile.InternalOpportunityInterval > TimeSpan.Zero && lastInternal is { } prevInt &&
                (now - prevInt) < Profile.InternalOpportunityInterval)
            {
                outcome = CandidateOutcome.SuppressedByCooldown;
                reason = "internal_opportunity_interval";
            }
            else if (hasForeground && !item.Bypass && !item.IsRelated && item.Tier != NeedDecisionTier.PreAttentive &&
                Profile.MinFocusDwell > TimeSpan.Zero && state.LastSwitchAt is { } prevSw &&
                (now - prevSw) < Profile.MinFocusDwell)
            {
                outcome = CandidateOutcome.SuppressedByDwell;
                reason = "min_focus_dwell";
            }
            else if (item.Tier == NeedDecisionTier.PreAttentive)
            {
                outcome = CandidateOutcome.PreAttentiveOnly;
                reason = "pre_attentive_tier";
            }
            else if (!item.Bypass && perSource.GetValueOrDefault(item.Source) >= Profile.MaxPerSourcePerRound)
            {
                outcome = CandidateOutcome.SuppressedBySourceCap;
                reason = "per_source_round_cap";
            }
            else if (!item.Bypass && selectedCount >= Profile.MaxCandidatesPerRound)
            {
                outcome = CandidateOutcome.ContendingDeferredByBudget;
                reason = "round_candidate_cap";
            }
            else if (item.Tier == NeedDecisionTier.ExplicitCognition && !item.Bypass && remainingCognition <= 0)
            {
                outcome = CandidateOutcome.ContendingDeferredByBudget;
                reason = "cognition_budget_exhausted";
            }
            else if (item.Tier == NeedDecisionTier.AttentionSelection)
            {
                outcome = CandidateOutcome.SelectedForAttention;
                reason = item.Bypass ? "trusted_bypass_attention" : "selected_attention";
                selectedCount++;
                perSource[item.Source] = perSource.GetValueOrDefault(item.Source) + 1;
            }
            else
            {
                outcome = CandidateOutcome.SelectedForCognition;
                reason = item.Bypass ? "trusted_bypass_cognition" : "selected_cognition";
                selectedCount++;
                perSource[item.Source] = perSource.GetValueOrDefault(item.Source) + 1;
                cognitionHints++;
                if (remainingCognition > 0) remainingCognition--;
                if (item.IsInternal) lastInternal = now;
                if (consumeBudget) recent = recent.Add(now);
            }

            var eval = new CandidateEvaluation(item.Key, item.IsInternal, item.Stimulus, item.Motivation,
                item.Source, item.Revision, item.Intensity, item.Tier, item.Quality, item.SwitchCost,
                item.Margin, item.WasContending, item.IsContending, item.Bypass, outcome, reason);
            evaluations.Add(eval);
            if (outcome is CandidateOutcome.SelectedForAttention or CandidateOutcome.SelectedForCognition)
                selected.Add(eval);
        }

        var result = new AttentionEvaluationResult(snapshot.Revision, now, foreground, baseline, barrier,
            rExt, rInt, capacities, evaluations.ToImmutable(), selected.ToImmutable(),
            cognitionHints, remainingCognition, Profile.Version);

        var nextState = state with
        {
            Contending = [.. nextContending.OrderBy(x => x, StringComparer.Ordinal)],
            RecentCognitionAt = consumeBudget ? recent : PruneWindow(state.RecentCognitionAt, now, Profile.BudgetWindow),
            LastInternalOpportunityAt = consumeBudget ? lastInternal : state.LastInternalOpportunityAt,
            LastEvaluation = EvaluationSnapshotRow.From(result)
        };
        return (result, nextState);
    }

    private static bool IsSuppressedByFeedback(ScoredCandidate item, DateTimeOffset now, out string reason)
    {
        reason = string.Empty;
        if (item.Bypass || item.Feedback is not { } fb || fb.SuppressMode == 0) return false;
        if (fb.SuppressUntil is { } until && now >= until) return false;
        if (fb.SuppressMode == 1 && item.Revision <= fb.Version)
        {
            reason = "dismissed_unchanged";
            return true;
        }
        if (fb.SuppressMode == 2 &&
            (item.Revision <= fb.Version || (item.Intensity <= fb.Intensity && item.Salience <= fb.Salience)))
        {
            reason = "satisfied_no_reintensification";
            return true;
        }
        return false;
    }

    private decimal ComputeUrgency(decimal baseUrgency, DateTimeOffset? deadline, DateTimeOffset now)
    {
        if (deadline is not { } due || Profile.UrgencyHorizon <= TimeSpan.Zero) return baseUrgency;
        var remaining = due - now;
        if (remaining <= TimeSpan.Zero) return 1.00m;
        var ratio = AttentionMath.Clip(1.00m - (decimal)remaining.Ticks / Profile.UrgencyHorizon.Ticks, 0.00m, 1.00m);
        return ratio > baseUrgency ? ratio : baseUrgency;
    }

    private StimulusScoringRule? MatchRule(NamespaceId source, StimulusKind kind, string modality) =>
        _rules.GetValueOrDefault((source, kind, modality)) ?? _rules.GetValueOrDefault((source, kind, null));

    private ImmutableDictionary<LifeAttentionDimension, int> ComputeDerivedCapacities(
        decimal fatigue, ImmutableArray<ModifierRow> modifiers)
    {
        var builder = ImmutableDictionary.CreateBuilder<LifeAttentionDimension, int>();
        foreach (var dim in Enum.GetValues<LifeAttentionDimension>())
        {
            var drop = (int)decimal.Round(fatigue * Profile.FatigueCapacityDrop[dim], 0, MidpointRounding.ToZero);
            var scope = CapacityScopeFor(dim);
            var mod = (int)BoundModifiers(modifiers, scope,
                Profile.MaxCapacityModifierPerSource, Profile.MaxTotalCapacityModifier).Bounded;
            builder[dim] = Math.Clamp(100 - drop + mod, 0, 100);
        }
        return builder.ToImmutable();
    }

    private static (decimal Raw, decimal Bounded, ImmutableArray<AppliedModifier> Applied) BoundModifiers(
        ImmutableArray<ModifierRow> modifiers, AttentionModifierScope scope, decimal maxPerSource, decimal maxTotal)
    {
        var relevant = modifiers.Where(x => x.Scope == scope).ToArray();
        if (relevant.Length == 0) return (0m, 0m, []);
        var raw = 0m;
        var byOwner = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var applied = ImmutableArray.CreateBuilder<AppliedModifier>(relevant.Length);
        foreach (var m in relevant)
        {
            raw += m.Delta;
            byOwner[m.Owner] = byOwner.GetValueOrDefault(m.Owner) + m.Delta;
            applied.Add(new(new NamespaceId(m.Owner), m.Key, m.Scope, m.Delta, m.Reason, m.Expires));
        }
        var sumClampedSources = byOwner.Values.Sum(v => AttentionMath.Clip(v, -maxPerSource, maxPerSource));
        var bounded = AttentionMath.Clip(sumClampedSources, -maxTotal, maxTotal);
        return (raw, bounded, applied.ToImmutable());
    }

    private ImmutableArray<ModifierRow> ReadActiveModifiers(RuntimeSnapshot snapshot, RuntimeTransaction? tx, DateTimeOffset now)
    {
        var list = ImmutableArray.CreateBuilder<ModifierRow>();
        foreach (var source in _modifierSources)
        {
            var json = ReadNamespaceKey(snapshot, tx, source, ModifierKey);
            if (json is not { } value) continue;
            foreach (var row in Decode<ModifierBucket>(value).Items)
            {
                if (row.Expires is null || row.Expires > now)
                    list.Add(row);
            }
        }
        return [.. list.OrderBy(x => x.Owner, StringComparer.Ordinal).ThenBy(x => x.Key, StringComparer.Ordinal)];
    }

    private BaselineRow ReadBaseline(RuntimeSnapshot snapshot, RuntimeTransaction? tx) =>
        ReadNamespaceKey(snapshot, tx, BodyOwner, BaselineKey) is { } value
            ? Decode<BaselineRow>(value) : BaselineRow.Empty;

    private AttentionState ReadState(RuntimeSnapshot snapshot, RuntimeTransaction? tx) =>
        ReadNamespaceKey(snapshot, tx, Owner, StateKey) is { } value
            ? Decode<AttentionState>(value) : AttentionState.Empty;

    private static void SaveState(RuntimeTransaction tx, AttentionState state) =>
        tx.SetState(StateKey, JsonSerializer.SerializeToElement(state));

    private static ModifierBucket ReadModifierBucket(RuntimeTransaction tx) =>
        tx.ReadState(ModifierKey) is { } value ? Decode<ModifierBucket>(value.Value) : ModifierBucket.Empty;

    private static JsonElement? ReadNamespaceKey(RuntimeSnapshot snapshot, RuntimeTransaction? tx, NamespaceId ns, string key) =>
        tx is not null && tx.Owner == ns
            ? tx.ReadState(key)?.Value
            : (snapshot.TryReadState(ns, key, out var value) ? value!.Value : null);

    private static ImmutableArray<MotivationRow> ActiveMotivations(AttentionState state, DateTimeOffset now) =>
        [.. state.Motivations.Where(x => x.Expires is null || x.Expires > now).OrderBy(x => x.Id, StringComparer.Ordinal)];

    private static ImmutableArray<DateTimeOffset> PruneWindow(ImmutableArray<DateTimeOffset> stamps, DateTimeOffset now, TimeSpan window)
    {
        if (stamps.Length == 0 || window <= TimeSpan.Zero) return [];
        var cutoff = now - window;
        return [.. stamps.Where(t => t > cutoff && t <= now)];
    }

    private ImmutableArray<FeedbackRow> PruneFeedback(
        ImmutableArray<FeedbackRow> feedback, RuntimeSnapshot snapshot, AttentionState state, DateTimeOffset now)
    {
        if (feedback.Length <= MaxFeedbackEntries) return feedback;
        var active = _perception.ReadCurrentAt(snapshot, now).Select(x => StimulusKey(x.Record.Id))
            .Concat(ActiveMotivations(state, now).Select(x => "mot:" + x.Id))
            .ToHashSet(StringComparer.Ordinal);
        return [.. feedback
            .OrderByDescending(x => active.Contains(x.Key))
            .ThenByDescending(x => (x.CooldownUntil is { } cd && cd > now) || (x.SuppressUntil is { } su && su > now))
            .ThenByDescending(x => x.UpdatedAt)
            .ThenBy(x => x.Key, StringComparer.Ordinal)
            .Take(MaxFeedbackEntries)];
    }

    private static DateTimeOffset? MaxTime(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : (b is null ? a : (a > b ? a : b));

    private static bool InUnit(decimal value) => value is >= 0m and <= 1m;
    private static bool IsCapacityScope(AttentionModifierScope scope) => scope >= AttentionModifierScope.CapacityExecutive;
    private static AttentionModifierScope CapacityScopeFor(LifeAttentionDimension dim) => dim switch
    {
        LifeAttentionDimension.Executive => AttentionModifierScope.CapacityExecutive,
        LifeAttentionDimension.Visual => AttentionModifierScope.CapacityVisual,
        LifeAttentionDimension.Auditory => AttentionModifierScope.CapacityAuditory,
        LifeAttentionDimension.Verbal => AttentionModifierScope.CapacityVerbal,
        LifeAttentionDimension.Motor => AttentionModifierScope.CapacityMotor,
        _ => throw new ArgumentOutOfRangeException(nameof(dim))
    };

    private static string ModTimer(string key) => "a2b-mod-expire:" + key;
    private static string MotTimer(string id) => "a2b-mot-expire:" + id;
    private static T Input<T>(RuntimeCommand command) where T : class =>
        Decode<T>(command.Payload ?? throw new ArgumentException("缺少注意力命令载荷。"));
    private static T Decode<T>(JsonElement element) where T : class =>
        element.Deserialize<T>() ?? throw new ArgumentException("注意力数据无法反序列化。");
    private static void Fact(RuntimeTransaction tx, string topic, string key, long detail) =>
        tx.PublishFact(tx.Owner.Value + "." + topic, payload: JsonSerializer.SerializeToElement(new { key, detail }));

    private sealed record ScoredCandidate(
        string Key, bool IsInternal, StimulusId? Stimulus, MotivationId? Motivation, string Source, long Revision,
        StimulusIntensity Intensity, decimal Salience, bool IsRelated, NeedDecisionTier Tier, QualityBreakdown Quality,
        decimal SwitchCost, decimal Margin, bool WasContending, bool IsContending, bool Bypass, FeedbackRow? Feedback);

    private sealed record BaselineRow(decimal Fatigue, decimal Engagement, decimal Stability, decimal BaseResponsiveness,
        decimal Boredom, decimal GoalPressure, bool Sleeping, long Watermark)
    {
        internal static BaselineRow Empty { get; } = new(0.00m, 0.50m, 0.50m, 1.00m, 0.00m, 0.00m, false, -1);
        internal SubjectiveBaseline ToBaseline() => new(Fatigue, Engagement, Stability, BaseResponsiveness,
            Boredom, GoalPressure, Sleeping, Math.Max(0, Watermark));
    }

    private sealed record ModifierBucket(long NextStamp, ImmutableArray<ModifierRow> Items)
    {
        internal static ModifierBucket Empty { get; } = new(0, []);
    }

    private sealed record ModifierRow(string Owner, string Key, AttentionModifierScope Scope, decimal Delta,
        DateTimeOffset? Expires, string Reason, long Stamp)
    {
        internal AttentionModifier ToModifier() => new(new NamespaceId(Owner), Key, Scope, Delta, Expires, Reason);
    }

    private sealed record SourceWatermarkRow(string Source, long Watermark);

    private sealed record MotivationRow(string Id, string Source, string Kind, long Version, DateTimeOffset Created,
        DateTimeOffset Updated, DateTimeOffset? Expires, StimulusIntensity Intensity, string? SourceStimulus,
        decimal? SalienceOverride, decimal? Urgency, decimal? Relevance, decimal? Attraction, decimal? Novelty,
        bool IsGoalRelated, NeedDecisionTier DecisionTier)
    {
        internal ActiveMotivation ToActive() => new(
            new MotivationSignal(new MotivationId(Id), Source, Kind, Created,
                SourceStimulus is null ? null : new StimulusId(SourceStimulus), Expires),
            Version, Intensity, SalienceOverride, Urgency, Relevance, Attraction, Novelty, IsGoalRelated, DecisionTier);
    }

    private sealed record FeedbackRow(string Key, long Version, StimulusIntensity Intensity, decimal Salience,
        decimal Habituation, DateTimeOffset? CooldownUntil, DateTimeOffset? SuppressUntil, int SuppressMode,
        DateTimeOffset UpdatedAt);

    private sealed record AppliedModifierRow(string Owner, string Key, AttentionModifierScope Scope,
        decimal RequestedDelta, string Reason, DateTimeOffset? ExpiresAt)
    {
        internal static AppliedModifierRow From(AppliedModifier m) =>
            new(m.Owner.Value, m.Key, m.Scope, m.RequestedDelta, m.Reason, m.ExpiresAt);
        internal AppliedModifier ToModel() =>
            new(new NamespaceId(Owner), Key, Scope, RequestedDelta, Reason, ExpiresAt);
    }

    private sealed record CandidateEvaluationRow(string Key, bool IsInternal, string? Stimulus, string? Motivation,
        string Source, long Revision, StimulusIntensity Intensity, NeedDecisionTier Tier, QualityBreakdown Quality,
        decimal SwitchCost, decimal Margin, bool WasContending, bool IsContending, bool Bypass,
        CandidateOutcome Outcome, string Reason)
    {
        internal static CandidateEvaluationRow From(CandidateEvaluation e) => new(
            e.CandidateKey, e.IsInternal, e.Stimulus?.Value, e.Motivation?.Value, e.Source, e.Revision,
            e.Intensity, e.DecisionTier, e.Quality, e.SwitchCost, e.Margin, e.WasContending, e.IsContending,
            e.TrustedBypass, e.Outcome, e.Reason);
        internal CandidateEvaluation ToModel() => new(
            Key, IsInternal, Stimulus is null ? null : new StimulusId(Stimulus),
            Motivation is null ? null : new MotivationId(Motivation), Source, Revision, Intensity, Tier, Quality,
            SwitchCost, Margin, WasContending, IsContending, Bypass, Outcome, Reason);
    }

    private sealed record CapacityRow(LifeAttentionDimension Dimension, int Capacity);

    private sealed record EvaluationSnapshotRow(
        long SnapshotRevision, DateTimeOffset EvaluatedAt, string? Foreground,
        BaselineRow Baseline, bool HasForeground, decimal BaseBarrier, decimal EngagementContribution,
        decimal StabilityContribution, decimal FatigueContribution, decimal RawModifierSum,
        decimal BoundedModifierSum, decimal EffectiveBarrier, ImmutableArray<AppliedModifierRow> BarrierModifiers,
        decimal ExternalResponsiveness, decimal InternalResponsiveness, ImmutableArray<CapacityRow> Capacities,
        ImmutableArray<CandidateEvaluationRow> Evaluations, int CognitionHintCount, int RemainingCognitionBudget,
        string ProfileVersion)
    {
        internal static EvaluationSnapshotRow From(AttentionEvaluationResult r) => new(
            r.SnapshotRevision, r.EvaluatedAt, r.Foreground?.Value,
            new(r.Baseline.Fatigue, r.Baseline.Engagement, r.Baseline.Stability, r.Baseline.BaseResponsiveness,
                r.Baseline.Boredom, r.Baseline.GoalPressure, r.Baseline.IsSleepingOrUnresponsive, r.Baseline.SourceRevision),
            r.Barrier.HasForeground, r.Barrier.BaseBarrier, r.Barrier.EngagementContribution,
            r.Barrier.StabilityContribution, r.Barrier.FatigueContribution, r.Barrier.RawModifierSum,
            r.Barrier.BoundedModifierSum, r.Barrier.EffectiveBarrier,
            [.. r.Barrier.Modifiers.Select(AppliedModifierRow.From)],
            r.ExternalResponsiveness, r.InternalResponsiveness,
            [.. r.DerivedCapacities.OrderBy(x => x.Key).Select(x => new CapacityRow(x.Key, x.Value))],
            [.. r.Evaluations.Select(CandidateEvaluationRow.From)],
            r.CognitionHintCount, r.RemainingCognitionBudget, r.ProfileVersion);

        internal AttentionEvaluationResult ToResult()
        {
            var evals = Evaluations.Select(x => x.ToModel()).ToImmutableArray();
            var selected = evals.Where(x => x.Outcome is CandidateOutcome.SelectedForAttention or CandidateOutcome.SelectedForCognition).ToImmutableArray();
            return new(SnapshotRevision, EvaluatedAt, Foreground is null ? null : new ActivityId(Foreground),
                Baseline.ToBaseline(),
                new(HasForeground, BaseBarrier, EngagementContribution, StabilityContribution, FatigueContribution,
                    RawModifierSum, BoundedModifierSum, EffectiveBarrier, [.. BarrierModifiers.Select(x => x.ToModel())]),
                ExternalResponsiveness, InternalResponsiveness,
                Capacities.ToImmutableDictionary(x => x.Dimension, x => x.Capacity),
                evals, selected, CognitionHintCount, RemainingCognitionBudget, ProfileVersion);
        }
    }

    private sealed record AttentionState(
        ImmutableArray<SourceWatermarkRow> Watermarks,
        ImmutableArray<MotivationRow> Motivations,
        ImmutableArray<string> Contending,
        ImmutableArray<FeedbackRow> Feedback,
        DateTimeOffset? LastSwitchAt,
        DateTimeOffset? LastInternalOpportunityAt,
        ImmutableArray<DateTimeOffset> RecentCognitionAt,
        EvaluationSnapshotRow? LastEvaluation)
    {
        internal static AttentionState Empty { get; } = new([], [], [], [], null, null, [], null);
    }
}
