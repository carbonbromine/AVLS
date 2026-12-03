// ============================================================================
// 模块分层：A2b - 注意力动态竞争与动机验收 (Avls.Life.Core.Tests)
// 文件职责：验证独立 AttentionState、decimal Q/B/K、单源疲劳、修饰器限幅、
//           迟滞/驻留/冷却/预算、三层执行路由及 T01/T04/T07/A09/A12–A15。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Hosting;
using Avls.Life.Core.Activities;
using Avls.Life.Core.Attention;
using Avls.Life.Core.Common;
using Avls.Life.Core.Perception;
using static Avls.Life.Core.Attention.AttentionCommands;

namespace Avls.Life.Core.Tests;

/// <summary>通过宿主真实装配验收 A2b 动态注意力竞争与候选动机边界。</summary>
public sealed class AttentionModuleTests
{
    private static readonly NamespaceId Life = new("life");
    private static readonly NamespaceId PerceptionNs = new("perception");
    private static readonly NamespaceId AttentionNs = new("attention");
    private static readonly NamespaceId BodyNs = new("body");
    private static readonly NamespaceId MailNs = new("mail");
    private static readonly NamespaceId CalendarNs = new("calendar");
    private static readonly NamespaceId AlarmNs = new("alarm");
    private static readonly NamespaceId MoodNs = new("mood");
    private static readonly DateTimeOffset Origin = DateTimeOffset.UnixEpoch;
    private static readonly ActivityId Work = new("work");

    /// <summary>配置与规则构造期拒绝权重和不为 1、非法范围或重复规则。</summary>
    [Fact]
    public void ProfileAndModule_RejectInvalidWeightsBoundsAndDuplicates()
    {
        Assert.Throws<ArgumentException>(() => new AttentionProfile(urgencyWeight: 0.40m));
        Assert.Throws<ArgumentException>(() => new AttentionProfile(barrierFloor: 0.80m, barrierCeiling: 0.50m));
        Assert.Throws<ArgumentException>(() => new AttentionProfile(idleBarrierFloor: 0.50m, idleBarrierCeiling: 0.20m));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AttentionProfile(hysteresisMargin: 0.60m));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StimulusScoringRule(MailNs, StimulusKind.Internal));

        var perception = new PerceptionModule(PerceptionNs, [new(MailNs, [StimulusKind.Notification])]);
        var rule = new StimulusScoringRule(MailNs, StimulusKind.Notification, "visual");
        Assert.Throws<ArgumentException>(() => new AttentionModule(AttentionNs, perception, rules: [rule, rule]));
        Assert.Throws<ArgumentException>(() => new AttentionModule(AttentionNs, perception, modifierSources: [MoodNs, MoodNs]));
    }

    /// <summary>A09 + A12：Q 不变而屏障 B 下降同样跨界；迟滞维持至 D &lt; -h 防抖；驻留抑制普通候选而可信紧急绕行。</summary>
    [Fact]
    public async Task DynamicBarrierDrop_TriggersUnreadNotification_WithHysteresisAndDwell()
    {
        var profile = new AttentionProfile(
            hysteresisMargin: 0.05m,
            defaultSwitchCost: 0.06m,
            minFocusDwell: TimeSpan.FromMinutes(2));
        var activities = CreateActivities();
        var perception = new PerceptionModule(PerceptionNs, [
            new(MailNs, [StimulusKind.Notification]),
            new(AlarmNs, [StimulusKind.Transient])
        ]);
        var attention = new AttentionModule(AttentionNs, perception, activities, profile, rules: [
            // Q = 0.30*0.20 + 0.25*0.80 + 0.20*0.60 + 0.15*0.60 + 0.10*0.50 = 0.52
            new(MailNs, StimulusKind.Notification, "visual",
                baseUrgency: 0.20m, relevance: 0.60m, attraction: 0.60m, novelty: 0.50m),
            new(AlarmNs, StimulusKind.Transient, "auditory",
                baseUrgency: 1.00m, relevance: 1.00m, attraction: 0.00m, novelty: 1.00m,
                trustedUrgentBypass: true)
        ], bodyOwner: BodyNs);

        await using var runtime = CreateRuntime(activities, perception, attention);
        var life = runtime.Bind(Life);
        var body = runtime.Bind(BodyNs);
        var mail = runtime.Bind(MailNs);
        var alarm = runtime.Bind(AlarmNs);
        var att = runtime.Bind(AttentionNs);

        await Ok(life, LifeActivityCommands.Initialize(Id(), "office"));
        await Ok(life, LifeActivityCommands.Start(Id(), Work, "coding", ExecutionMode.Foreground));
        await Ok(att, RecordFocusSwitch(Id()));
        // 高投入高稳定：B = 0.10 + 0.35*0.80 + 0.25*0.80 = 0.58；D = 0.52 - 0.58 - 0.06 = -0.12 < 0
        await Ok(body, UpdateBaseline(Id(), new(0.00m, 0.80m, 0.80m, sourceRevision: 1)));
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "msg-1", 1, StimulusIntensity.High, "visual"));

        await Ok(att, Evaluate(Id()));
        var r1 = attention.Read(runtime.GetSnapshot()).LastEvaluation!;
        var e1 = Assert.Single(r1.Evaluations);
        Assert.Equal(0.52m, e1.Quality.EffectiveQuality);
        Assert.Equal(0.58m, r1.Barrier.EffectiveBarrier);
        Assert.Equal(-0.12m, e1.Margin);
        Assert.False(e1.IsContending);
        Assert.Equal(CandidateOutcome.BelowThreshold, e1.Outcome);
        Assert.Empty(perception.ReadHistory(runtime.GetSnapshot()));

        // Q 完全不变，投入与稳定下降使 B = 0.10 + 0.35*0.40 + 0.25*0.80 = 0.44；D = 0.52 - 0.44 - 0.06 = +0.02 >= 0
        // 但此时仍在 2 分钟最短焦点驻留内：普通通知受驻留抑制，而可信紧急警报绕过驻留立即获选
        await runtime.AdvanceToAsync(Min(1));
        await Ok(body, UpdateBaseline(Id(), new(0.00m, 0.40m, 0.80m, sourceRevision: 2)));
        await Ok(alarm, PerceptionCommands.Report(Id(), StimulusKind.Transient, "fire", 1, StimulusIntensity.Severe, "auditory", expires: Min(2)));
        await Ok(att, Evaluate(Id()));
        var r2 = attention.Read(runtime.GetSnapshot()).LastEvaluation!;
        var mailE2 = r2.Evaluations.Single(x => x.Source == "mail");
        var alarmE2 = r2.Evaluations.Single(x => x.Source == "alarm");
        Assert.True(mailE2.IsContending);
        Assert.Equal(CandidateOutcome.SuppressedByDwell, mailE2.Outcome);
        Assert.Equal(CandidateOutcome.SelectedForCognition, alarmE2.Outcome);

        // 驻留期满（警报到期消失）：同一未读通知直接获选
        await runtime.AdvanceToAsync(Min(2));
        await Ok(att, Evaluate(Id()));
        var mailE3 = Assert.Single(attention.Read(runtime.GetSnapshot()).LastEvaluation!.Evaluations);
        Assert.Equal(CandidateOutcome.SelectedForCognition, mailE3.Outcome);

        // B 轻微回升到 0.50 -> D = 0.52 - 0.50 - 0.06 = -0.04 >= -0.05：迟滞保持竞争不抖动
        await Ok(body, UpdateBaseline(Id(), new(0.00m, 0.40m, 0.80m + 0.20m, sourceRevision: 3)));
        await Ok(body, UpdateBaseline(Id(), new(0.00m, 0.40m + 0.171m, 0.80m, sourceRevision: 4)));
        var previewStay = attention.PreviewEvaluate(runtime.GetSnapshot());
        Assert.InRange(previewStay.Evaluations[0].Margin, -0.05m, -0.001m);
        Assert.True(previewStay.Evaluations[0].WasContending);
        Assert.True(previewStay.Evaluations[0].IsContending);

        // B 再升到 0.52 -> D = -0.06 < -0.05：退出迟滞竞争集合
        await Ok(body, UpdateBaseline(Id(), new(0.00m, 0.60m, 0.84m, sourceRevision: 5)));
        await Ok(att, Evaluate(Id()));
        var mailE5 = Assert.Single(attention.Read(runtime.GetSnapshot()).LastEvaluation!.Evaluations);
        Assert.True(mailE5.Margin < -0.05m);
        Assert.False(mailE5.IsContending);
        Assert.Equal("dropped_below_hysteresis", mailE5.Reason);
        Assert.Empty(attention.Read(runtime.GetSnapshot()).ContendingKeys);

        // 整个仲裁过程未伪造观察、未停止工作
        Assert.Empty(perception.ReadHistory(runtime.GetSnapshot()));
        Assert.Equal(Work, activities.Read(runtime.GetSnapshot()).Foreground);
    }

    /// <summary>A13：空闲时低紧迫高吸引刺激（Q 远低于 0.65）可直接获选，无固定 .65 前置死区，也不对缺失维度重归一。</summary>
    [Fact]
    public async Task IdleLowUrgencyHighAttraction_WinsWithoutFixedPointSixFiveDeadzone()
    {
        var activities = CreateActivities();
        var perception = new PerceptionModule(PerceptionNs, [new(MailNs, [StimulusKind.Notification])]);
        var attention = new AttentionModule(AttentionNs, perception, activities, rules: [
            // U=0, S=0.50, Rel=0, Attr=0.90, N=0.80 -> Q = 0.25*0.50 + 0.15*0.90 + 0.10*0.80 = 0.340 < 0.65
            new(MailNs, StimulusKind.Notification, "visual",
                baseUrgency: 0.00m, relevance: 0.00m, attraction: 0.90m, novelty: 0.80m)
        ]);
        await using var runtime = CreateRuntime(activities, perception, attention);
        await Ok(runtime.Bind(Life), LifeActivityCommands.Initialize(Id(), "home"));
        await Ok(runtime.Bind(MailNs), PerceptionCommands.Report(Id(), StimulusKind.Notification, "hobby", 1, StimulusIntensity.Medium, "visual"));

        var result = attention.PreviewEvaluate(runtime.GetSnapshot());
        Assert.Null(result.Foreground);
        Assert.False(result.Barrier.HasForeground);
        Assert.Equal(0.05m, result.Barrier.EffectiveBarrier);
        var eval = Assert.Single(result.Evaluations);
        Assert.Equal(0.340m, eval.Quality.RawQuality);
        Assert.True(eval.Quality.EffectiveQuality < 0.65m);
        Assert.Equal(0.290m, eval.Margin);
        Assert.Equal(CandidateOutcome.SelectedForCognition, eval.Outcome);

        // 未注册规则的刺激使用显式默认值 0，不做权重重归一通胀
        var barePerception = new PerceptionModule(PerceptionNs, [new(MailNs, [StimulusKind.Notification])]);
        var bareAttention = new AttentionModule(AttentionNs, barePerception, activities);
        await using var bareRuntime = CreateRuntime(activities, barePerception, bareAttention);
        await Ok(bareRuntime.Bind(MailNs), PerceptionCommands.Report(Id(), StimulusKind.Notification, "bare", 1, StimulusIntensity.Medium, "visual"));
        var bareEval = Assert.Single(bareAttention.PreviewEvaluate(bareRuntime.GetSnapshot()).Evaluations);
        Assert.Equal(0.125m, bareEval.Quality.RawQuality); // 仅 0.25 * 0.50，未通胀为 0.50
    }

    /// <summary>A14：单一疲劳真值同时削弱屏障、外源响应增益与派生容量；内源增益独立；睡眠抑制常规候选；硬约束不等待仲裁。</summary>
    [Fact]
    public async Task SevereFatigue_DampsExternalResponsiveness_KeepsInternalSeparate_AndHardConstraintBypasses()
    {
        var activities = CreateActivities();
        var perception = new PerceptionModule(PerceptionNs, [
            new(MailNs, [StimulusKind.Notification]),
            new(AlarmNs, [StimulusKind.Transient])
        ]);
        var attention = new AttentionModule(AttentionNs, perception, activities, rules: [
            // Q_ext = 0.30*0.40 + 0.25*0.80 + 0.20*0.60 + 0.15*0.60 + 0.10*0.50 = 0.58
            new(MailNs, StimulusKind.Notification, "visual",
                baseUrgency: 0.40m, relevance: 0.60m, attraction: 0.60m, novelty: 0.50m),
            new(AlarmNs, StimulusKind.Transient, "auditory",
                baseUrgency: 1.00m, relevance: 1.00m, attraction: 0.80m, novelty: 1.00m,
                trustedUrgentBypass: true)
        ], bodyOwner: BodyNs);

        await using var runtime = CreateRuntime(activities, perception, attention);
        var life = runtime.Bind(Life);
        var body = runtime.Bind(BodyNs);
        var mail = runtime.Bind(MailNs);
        var att = runtime.Bind(AttentionNs);

        await Ok(life, LifeActivityCommands.Initialize(Id(), "office"));
        await Ok(life, LifeActivityCommands.Start(Id(), Work, "coding", ExecutionMode.Foreground));
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "chat", 1, StimulusIntensity.High, "visual"));
        await Ok(att, UpsertMotivation(Id(), new MotivationId("rest"), "mind", "sleep_urge", 1,
            StimulusIntensity.High, urgency: 0.50m, relevance: 0.50m, attraction: 0.60m, novelty: 0.20m));

        // 轻疲劳 F=0.10: R_ext=0.93, Q'_ext=0.5394, B=0.10+0.21+0.15-0.02=0.44, K=0.06 -> D=+0.0394 (获选)
        await Ok(body, UpdateBaseline(Id(), new(0.10m, 0.60m, 0.60m, sourceRevision: 1)));
        var alertRes = attention.PreviewEvaluate(runtime.GetSnapshot());
        Assert.Equal(0.93m, alertRes.ExternalResponsiveness);
        Assert.Equal(CandidateOutcome.SelectedForCognition, alertRes.Evaluations.Single(x => x.Source == "mail").Outcome);

        // 严重困倦 F=0.90: R_ext=1.00-0.70*0.90=0.37, Q'_ext=0.2146, B=0.10+0.21+0.15-0.18=0.28, K=0.06 -> D=-0.1254 (外源被抑制)
        // 内源增益仍为 R_int=1.00，不被外源困倦误杀
        await Ok(body, UpdateBaseline(Id(), new(0.90m, 0.60m, 0.60m, sourceRevision: 2)));
        var drowsyRes = attention.PreviewEvaluate(runtime.GetSnapshot());
        Assert.Equal(0.37m, drowsyRes.ExternalResponsiveness);
        Assert.Equal(1.00m, drowsyRes.InternalResponsiveness);
        Assert.Equal(55, drowsyRes.DerivedCapacities[LifeAttentionDimension.Executive]); // 100 - 0.90*50
        Assert.Equal(CandidateOutcome.BelowThreshold, drowsyRes.Evaluations.Single(x => x.Source == "mail").Outcome);
        Assert.Equal(CandidateOutcome.SelectedForCognition, drowsyRes.Evaluations.Single(x => x.IsInternal).Outcome);

        // 派生目标容量可直接交由 A1 原子 SetCapacity（80->55 触发 coding 降级到 35）
        await Ok(life, LifeActivityCommands.SetCapacity(Id(), LifeAttentionDimension.Executive,
            drowsyRes.DerivedCapacities[LifeAttentionDimension.Executive]));
        Assert.Equal(ExecutionMode.Degraded, activities.Read(runtime.GetSnapshot()).Activities.Single().Activity.Mode);

        // 睡眠/不可响应时抑制常规内部与外部候选
        await Ok(body, UpdateBaseline(Id(), new(0.90m, 0.00m, 0.00m, isSleepingOrUnresponsive: true, sourceRevision: 3)));
        var sleepRes = attention.PreviewEvaluate(runtime.GetSnapshot());
        Assert.Equal(CandidateOutcome.SuppressedBySleep, sleepRes.Evaluations.Single(x => x.IsInternal).Outcome);

        // 可信硬约束（A1 Invalidate）绕过普通仲裁立即生效
        await Ok(life, LifeActivityCommands.Invalidate(Id(), [Work], "collapse"));
        Assert.Equal(ActivityLifecycle.Failed, activities.Read(runtime.GetSnapshot()).Activities.Single().Activity.Lifecycle);
    }

    /// <summary>A15：无任何外部事件时，内部动机可触发自主认知，并受最小间隔与滑动窗口预算约束。</summary>
    [Fact]
    public async Task InternalOpportunity_TriggersWithoutExternalStimuli_UnderIntervalAndBudgetCaps()
    {
        var profile = new AttentionProfile(
            internalOpportunityInterval: TimeSpan.FromMinutes(10),
            budgetWindow: TimeSpan.FromMinutes(30),
            maxCognitionRequestsPerWindow: 2);
        var perception = new PerceptionModule(PerceptionNs, [new(MailNs, [StimulusKind.Notification])]);
        var attention = new AttentionModule(AttentionNs, perception, profile: profile);
        await using var runtime = new RuntimeCoordinator(Origin, [.. perception.Commands, .. attention.Commands]);
        var att = runtime.Bind(AttentionNs);

        await Ok(att, UpsertMotivation(Id(), new MotivationId("m1"), "mind", "boredom", 1,
            StimulusIntensity.High, urgency: 0.20m, relevance: 0.30m, attraction: 0.60m, novelty: 0.40m));
        await Ok(att, UpsertMotivation(Id(), new MotivationId("m2"), "mind", "goal_pressure", 2,
            StimulusIntensity.High, urgency: 0.30m, relevance: 0.30m, attraction: 0.50m, novelty: 0.40m));

        // 同一轮只允许 1 次内部机会，另一条被 internal_opportunity_interval 抑制
        await Ok(att, Evaluate(Id(), consumeCognitionBudget: true));
        var r1 = attention.Read(runtime.GetSnapshot()).LastEvaluation!;
        Assert.Equal(1, r1.CognitionHintCount);
        Assert.Equal(1, r1.RemainingCognitionBudget);
        Assert.Contains(r1.Evaluations, e => e.Outcome == CandidateOutcome.SuppressedByCooldown && e.Reason == "internal_opportunity_interval");

        // 5 分钟后仍在 10 分钟最小间隔内
        await runtime.AdvanceToAsync(Min(5));
        await Ok(att, Evaluate(Id(), consumeCognitionBudget: true));
        Assert.Equal(0, attention.Read(runtime.GetSnapshot()).LastEvaluation!.CognitionHintCount);

        // 10 分钟后触发第 2 次，窗口预算耗尽
        await runtime.AdvanceToAsync(Min(10));
        await Ok(att, Evaluate(Id(), consumeCognitionBudget: true));
        var r3 = attention.Read(runtime.GetSnapshot()).LastEvaluation!;
        Assert.Equal(1, r3.CognitionHintCount);
        Assert.Equal(0, r3.RemainingCognitionBudget);

        // 20 分钟后间隔已满，但 30 分钟滑动窗口仍满（0 与 10 两次）
        await runtime.AdvanceToAsync(Min(20));
        await Ok(att, Evaluate(Id(), consumeCognitionBudget: true));
        var r4 = attention.Read(runtime.GetSnapshot()).LastEvaluation!;
        Assert.Equal(0, r4.CognitionHintCount);
        Assert.All(r4.Evaluations, e => Assert.Equal(CandidateOutcome.ContendingDeferredByBudget, e.Outcome));

        // 30 分钟边界：0 分钟那次滑出窗口，预算恢复 1 个名额
        await runtime.AdvanceToAsync(Min(30));
        await Ok(att, Evaluate(Id(), consumeCognitionBudget: true));
        Assert.Equal(1, attention.Read(runtime.GetSnapshot()).LastEvaluation!.CognitionHintCount);
    }

    /// <summary>T01：80 分钟独立测试 profile（B=.80-.003t, Q=.22+.005t, K=.06）在 79 分未跨界、80 分精确 D=0，全程无 Pending 任务。</summary>
    [Fact]
    public async Task EightyMinuteTestProfile_CrossesExactlyAtMinuteEighty_WithNoTaskSideEffects()
    {
        var profile = new AttentionProfile(
            version: "test-80m-v1",
            urgencyWeight: 0.00m,
            salienceWeight: 1.00m,
            relevanceWeight: 0.00m,
            attractionWeight: 0.00m,
            noveltyWeight: 0.00m,
            habituationWeight: 0.00m,
            focusedBaseBarrier: 0.80m,
            engagementWeight: 0.00m,
            stabilityWeight: 0.00m,
            fatigueBarrierWeight: 0.36m, // F = t / 120 -> 0.36 * t / 120 = 0.003 * t
            defaultSwitchCost: 0.06m,
            hysteresisMargin: 0.00m);

        var activities = CreateActivities();
        var perception = new PerceptionModule(PerceptionNs, [new(MailNs, [StimulusKind.Notification])]);
        var attention = new AttentionModule(AttentionNs, perception, activities, profile, bodyOwner: BodyNs);
        await using var runtime = CreateRuntime(activities, perception, attention);
        var life = runtime.Bind(Life);
        var body = runtime.Bind(BodyNs);
        var att = runtime.Bind(AttentionNs);
        var breakId = new MotivationId("mind:desire_for_break");

        await Ok(life, LifeActivityCommands.Initialize(Id(), "office"));
        await Ok(life, LifeActivityCommands.Start(Id(), Work, "coding", ExecutionMode.Foreground));

        // t = 79: F=79/120, B=0.563, Q=0.615, K=0.06 -> D = -0.008 < 0
        await runtime.AdvanceToAsync(Min(79));
        await Ok(body, UpdateBaseline(Id(), new(79m / 120m, 0m, 0m, sourceRevision: 1)));
        await Ok(att, UpsertMotivation(Id(), breakId, "mind", "desire_for_break", 1,
            StimulusIntensity.Medium, salienceOverride: 0.22m + 0.005m * 79m));
        await Ok(att, Evaluate(Id()));
        var at79 = Assert.Single(attention.Read(runtime.GetSnapshot()).LastEvaluation!.Evaluations);
        Assert.Equal(-0.008m, decimal.Round(at79.Margin, 6));
        Assert.False(at79.IsContending);
        Assert.Single(activities.Read(runtime.GetSnapshot()).Activities);

        // t = 80: F=80/120, B=0.560, Q=0.620, K=0.06 -> D = 0.000 >= 0
        await runtime.AdvanceToAsync(Min(80));
        await Ok(body, UpdateBaseline(Id(), new(80m / 120m, 0m, 0m, sourceRevision: 2)));
        await Ok(att, UpsertMotivation(Id(), breakId, "mind", "desire_for_break", 2,
            StimulusIntensity.Medium, salienceOverride: 0.22m + 0.005m * 80m));
        await Ok(att, Evaluate(Id()));
        var at80 = Assert.Single(attention.Read(runtime.GetSnapshot()).LastEvaluation!.Evaluations);
        Assert.Equal(0.000m, decimal.Round(at80.Margin, 6));
        Assert.True(at80.IsContending);
        Assert.Equal(CandidateOutcome.SelectedForCognition, at80.Outcome);

        // 即使跨界，也绝不自动启动摸鱼任务或伪造观察
        Assert.Equal(Work, activities.Read(runtime.GetSnapshot()).Foreground);
        Assert.Single(activities.Read(runtime.GetSnapshot()).Activities);
        Assert.Empty(perception.ReadHistory(runtime.GetSnapshot()));
    }

    /// <summary>T04 + T07：继续工作忽略与休息后满足均抑制未变化旧动机；真实更强需求仍可重新竞争。</summary>
    [Fact]
    public async Task Feedback_DismissedContinueAndSatisfied_StopSpamUntilGenuineReintensification()
    {
        var activities = CreateActivities();
        var perception = new PerceptionModule(PerceptionNs, [new(MailNs, [StimulusKind.Notification])]);
        var attention = new AttentionModule(AttentionNs, perception, activities);
        await using var runtime = CreateRuntime(activities, perception, attention);
        var att = runtime.Bind(AttentionNs);
        var breakId = new MotivationId("break");
        var key = MotivationKey(breakId);

        await Ok(att, UpsertMotivation(Id(), breakId, "mind", "desire_for_break", 1,
            StimulusIntensity.High, urgency: 0.40m, relevance: 0.30m, attraction: 0.70m, novelty: 0.20m));
        await Ok(att, Evaluate(Id()));
        Assert.Equal(CandidateOutcome.SelectedForCognition,
            Assert.Single(attention.Read(runtime.GetSnapshot()).LastEvaluation!.Evaluations).Outcome);

        // T04：AI 决定继续工作 -> 忽略 rev=1 并增加习惯化与 5 分钟冷却
        await Ok(att, RecordFeedback(Id(), key, 1, StimulusIntensity.High, CandidateFeedbackKind.DismissedContinue,
            isInternal: true, habituationDelta: 0.20m, cooldown: TimeSpan.FromMinutes(5)));
        Assert.Empty(attention.Read(runtime.GetSnapshot()).ContendingKeys);

        await runtime.AdvanceToAsync(Min(1));
        var afterDismiss = Assert.Single(attention.PreviewEvaluate(runtime.GetSnapshot()).Evaluations);
        Assert.Equal(CandidateOutcome.SuppressedBySatisfaction, afterDismiss.Outcome);
        Assert.Equal("dismissed_unchanged", afterDismiss.Reason);
        Assert.Equal(0.20m, afterDismiss.Quality.Habituation);

        // T07：假设稍后完成摸鱼休息 -> Satisfied（抑制 30 分钟内的同级或更低强度重采样）
        await Ok(att, RecordFeedback(Id(), key, 1, StimulusIntensity.High, CandidateFeedbackKind.Satisfied,
            isInternal: true, cooldown: TimeSpan.FromMinutes(2), suppressDuration: TimeSpan.FromMinutes(30)));

        // rev=2 相同 High 强度在 5 分钟后仍被满足反馈抑制，不会复工一帧立刻再摸鱼
        await runtime.AdvanceToAsync(Min(5));
        await Ok(att, UpsertMotivation(Id(), breakId, "mind", "desire_for_break", 2,
            StimulusIntensity.High, urgency: 0.40m, relevance: 0.30m, attraction: 0.70m, novelty: 0.20m));
        var resampledSame = Assert.Single(attention.PreviewEvaluate(runtime.GetSnapshot()).Evaluations);
        Assert.Equal(CandidateOutcome.SuppressedBySatisfaction, resampledSame.Outcome);
        Assert.Equal("satisfied_no_reintensification", resampledSame.Reason);

        // rev=3 真实增强到 Severe -> 突破满足抑制，恢复竞争资格
        await Ok(att, UpsertMotivation(Id(), breakId, "mind", "desire_for_break", 3,
            StimulusIntensity.Severe, urgency: 0.60m, relevance: 0.30m, attraction: 0.80m, novelty: 0.30m));
        var reintensified = Assert.Single(attention.PreviewEvaluate(runtime.GetSnapshot()).Evaluations);
        Assert.Equal(CandidateOutcome.SelectedForCognition, reintensified.Outcome);
    }

    /// <summary>修饰器覆盖防堆叠、按源/全局限幅与 TTL 到期；单源通知刷屏限额；三层路由不误耗认知预算；水位防陈旧覆盖。</summary>
    [Fact]
    public async Task ModifierGovernance_AntiFlooding_ThreeTiers_AndWatermarks()
    {
        var profile = new AttentionProfile(
            maxModifierPerSource: 0.12m,
            maxTotalBarrierModifier: 0.20m,
            maxPerSourcePerRound: 1,
            maxCandidatesPerRound: 4,
            maxCognitionRequestsPerWindow: 2);
        var perception = new PerceptionModule(PerceptionNs, [
            new(MailNs, [StimulusKind.Notification]),
            new(CalendarNs, [StimulusKind.Obligation])
        ]);
        var attention = new AttentionModule(AttentionNs, perception, profile: profile, rules: [
            new(MailNs, StimulusKind.Notification, "bg", baseUrgency: 0.50m, relevance: 0.50m, attraction: 0.50m, novelty: 0.50m,
                decisionTier: NeedDecisionTier.PreAttentive),
            new(MailNs, StimulusKind.Notification, "auto", baseUrgency: 0.50m, relevance: 0.50m, attraction: 0.50m, novelty: 0.50m,
                decisionTier: NeedDecisionTier.AttentionSelection),
            new(MailNs, StimulusKind.Notification, "chat", baseUrgency: 0.50m, relevance: 0.50m, attraction: 0.50m, novelty: 0.50m,
                decisionTier: NeedDecisionTier.ExplicitCognition),
            new(CalendarNs, StimulusKind.Obligation, "due", baseUrgency: 0.50m, relevance: 0.50m, attraction: 0.50m, novelty: 0.50m,
                decisionTier: NeedDecisionTier.ExplicitCognition)
        ], modifierSources: [MoodNs, BodyNs], bodyOwner: BodyNs);

        await using var runtime = new RuntimeCoordinator(Origin, [.. perception.Commands, .. attention.Commands]);
        var mood = runtime.Bind(MoodNs);
        var body = runtime.Bind(BodyNs);
        var mail = runtime.Bind(MailNs);
        var cal = runtime.Bind(CalendarNs);
        var att = runtime.Bind(AttentionNs);

        // 未授权来源写基线或修饰器拒绝；陈旧基线版本拒绝
        await Denied(mood, UpdateBaseline(Id(), new(0.20m, 0.50m, 0.50m, sourceRevision: 1)));
        await Denied(mail, UpsertModifier(Id(), "cheat", AttentionModifierScope.Barrier, -0.20m, "spoof"));
        await Ok(body, UpdateBaseline(Id(), new(0.10m, 0.50m, 0.50m, sourceRevision: 2)));
        await Denied(body, UpdateBaseline(Id(), new(0.90m, 0.50m, 0.50m, sourceRevision: 2)));
        await Denied(body, UpdateBaseline(Id(), new(0.90m, 0.50m, 0.50m, sourceRevision: 1)));

        // 重复 key 覆盖而非叠加；单源限幅 0.12；跨源总限幅 0.20；容量修饰拒绝小数
        await Denied(mood, UpsertModifier(Id(), "bad-cap", AttentionModifierScope.CapacityExecutive, -2.5m, "frac"));
        await Ok(mood, UpsertModifier(Id(), "focus", AttentionModifierScope.Barrier, 0.10m, "flow", expiresAt: Min(5)));
        await Ok(mood, UpsertModifier(Id(), "focus", AttentionModifierScope.Barrier, 0.08m, "flow-updated", expiresAt: Min(5)));
        await Ok(mood, UpsertModifier(Id(), "extra", AttentionModifierScope.Barrier, 0.10m, "noise-cancel"));
        await Ok(body, UpsertModifier(Id(), "caffeine", AttentionModifierScope.Barrier, 0.15m, "alert"));

        var modEval = attention.PreviewEvaluate(runtime.GetSnapshot());
        Assert.Equal(0.33m, modEval.Barrier.RawModifierSum); // 0.08 + 0.10 + 0.15（focus 已覆盖，不是 0.10+0.08）
        Assert.Equal(0.20m, modEval.Barrier.BoundedModifierSum); // min(0.12 + 0.12, 0.20)

        // 到期与撤回清理修饰器
        await runtime.AdvanceToAsync(Min(5));
        await Ok(body, RevokeModifier(Id(), "caffeine"));
        await Denied(body, RevokeModifier(Id(), "caffeine"));
        Assert.Equal(0.10m, attention.PreviewEvaluate(runtime.GetSnapshot()).Barrier.BoundedModifierSum);

        // 三层路由 + 单源上限：mail 发 bg(PreAttentive) + auto(AttentionSelection) + 2条chat(ExplicitCognition)
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "song", 1, StimulusIntensity.High, "bg"));
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "hint", 2, StimulusIntensity.High, "auto"));
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "c1", 3, StimulusIntensity.High, "chat"));
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "c2", 4, StimulusIntensity.High, "chat"));
        await Ok(cal, PerceptionCommands.Report(Id(), StimulusKind.Obligation, "meet", 1, StimulusIntensity.High, "due", deadline: Min(20)));

        await Ok(att, Evaluate(Id(), consumeCognitionBudget: true));
        var res = attention.Read(runtime.GetSnapshot()).LastEvaluation!;
        Assert.Equal(CandidateOutcome.PreAttentiveOnly, res.Evaluations.Single(e => e.CandidateKey.EndsWith(":song", StringComparison.Ordinal)).Outcome);
        // mail 的 c1/c2/hint 同分，按字典序 c1 先入选并占满 mail 的单源上限 1，c2 与 hint 被单源限额拦截，calendar 仍不受挤占获选
        Assert.Equal(1, res.Selected.Count(e => e.Source == "mail"));
        Assert.Equal(1, res.Selected.Count(e => e.Source == "calendar"));
        Assert.Contains(res.Evaluations, e => e.Source == "mail" && e.Outcome == CandidateOutcome.SuppressedBySourceCap);

        // 动机水位防陈旧复活与跨源劫持
        var mot = new MotivationId("curiosity");
        await Ok(att, UpsertMotivation(Id(), mot, "mind", "explore", 5, StimulusIntensity.Medium));
        await Denied(att, UpsertMotivation(Id(), mot, "body", "hijack", 1, StimulusIntensity.Severe));
        await Ok(att, WithdrawMotivation(Id(), mot, "mind", 6));
        await Denied(att, UpsertMotivation(Id(), mot, "mind", "explore", 5, StimulusIntensity.Severe));
        await Denied(att, UpsertMotivation(Id(), mot, "mind", "explore", 6, StimulusIntensity.Severe));
    }

    /// <summary>大量低分通知不会靠条数累计突破屏障；AttentionSelection 获选不消耗显式认知预算。</summary>
    [Fact]
    public async Task LowIntensityFlood_NeverAccumulates_AndAttentionTierConsumesNoCognitionBudget()
    {
        var profile = new AttentionProfile(maxCognitionRequestsPerWindow: 1);
        var activities = CreateActivities();
        var perception = new PerceptionModule(PerceptionNs, [new(MailNs, [StimulusKind.Notification], maxActive: 16)]);
        var attention = new AttentionModule(AttentionNs, perception, activities, profile, rules: [
            new(MailNs, StimulusKind.Notification, "ping", baseUrgency: 0.00m, relevance: 0.10m, attraction: 0.10m, novelty: 0.10m),
            new(MailNs, StimulusKind.Notification, "auto", baseUrgency: 0.90m, relevance: 0.90m, attraction: 0.50m, novelty: 0.50m,
                decisionTier: NeedDecisionTier.AttentionSelection)
        ]);
        await using var runtime = CreateRuntime(activities, perception, attention);
        var life = runtime.Bind(Life);
        var mail = runtime.Bind(MailNs);
        var att = runtime.Bind(AttentionNs);

        await Ok(life, LifeActivityCommands.Initialize(Id(), "office"));
        await Ok(life, LifeActivityCommands.Start(Id(), Work, "coding", ExecutionMode.Foreground));
        for (var i = 1; i <= 10; i++)
            await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, $"p-{i}", i, StimulusIntensity.Low, "ping"));

        await Ok(att, Evaluate(Id(), consumeCognitionBudget: true));
        var flood = attention.Read(runtime.GetSnapshot()).LastEvaluation!;
        Assert.Equal(10, flood.Evaluations.Length);
        Assert.All(flood.Evaluations, e =>
        {
            Assert.Equal(CandidateOutcome.BelowThreshold, e.Outcome);
            Assert.Equal(0.095m, e.Quality.RawQuality); // 0.25*0.20 + 0.20*0.10 + 0.15*0.10 + 0.10*0.10
        });
        Assert.Empty(flood.Selected);
        Assert.Equal(1, flood.RemainingCognitionBudget);

        // AttentionSelection 获选但绝不消耗显式认知预算
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "auto-1", 11, StimulusIntensity.High, "auto"));
        await Ok(att, Evaluate(Id(), consumeCognitionBudget: true));
        var tierRes = attention.Read(runtime.GetSnapshot()).LastEvaluation!;
        Assert.Equal(CandidateOutcome.SelectedForAttention, Assert.Single(tierRes.Selected).Outcome);
        Assert.Equal(0, tierRes.CognitionHintCount);
        Assert.Equal(1, tierRes.RemainingCognitionBudget);
        Assert.Equal(0, attention.Read(runtime.GetSnapshot()).RecentCognitionCount);
    }

    private static LifeActivityModule CreateActivities() => new(Life, [
        new("coding", [
            new(ExecutionMode.Foreground, new(80, 65, 5, 55, 25, true)),
            new(ExecutionMode.Degraded, new(35, 30, 5, 20, 15, false))
        ])
    ]);

    private static RuntimeCoordinator CreateRuntime(LifeActivityModule activities, PerceptionModule perception, AttentionModule attention) =>
        new(Origin, [.. activities.Commands, .. perception.Commands, .. attention.Commands],
            new RuntimeBoundaryOptions(intervals: [activities.Interval]));

    private static Guid Id() => Guid.NewGuid();
    private static DateTimeOffset Min(int minutes) => Origin.AddMinutes(minutes);
    private static async Task Ok(RuntimeClient client, RuntimeCommand cmd) =>
        Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(cmd)).Status);
    private static async Task Denied(RuntimeClient client, RuntimeCommand cmd) =>
        Assert.Equal(RuntimeCommandStatus.Rejected, (await client.ExecuteAsync(cmd)).Status);
}
