// ============================================================================
// 模块分层：A0 领域契约测试层 - 动机与意图边界 (Avls.Life.Core.Tests)
// 文件职责：验证候选动机不产生承诺副作用、行为意图的三种状态、恢复意图资料
//           完整保存但不执行恢复调度，以及非法关联/时间边界被拒绝。
// ============================================================================

using System.Reflection;
using Avls.Life.Core.Activities;
using Avls.Life.Core.Common;
using Avls.Life.Core.Intentions;
using Avls.Life.Core.Motivation;

namespace Avls.Life.Core.Tests;

/// <summary>
/// 针对 <see cref="MotivationSignal"/>、<see cref="BehaviorIntention"/> 与
/// <see cref="ResumeIntention"/> 的确定性边界与语义隔离测试。
/// </summary>
public sealed class IntentionAndMotivationTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 12, 4, 11, 0, 0, TimeSpan.FromHours(8));

    /// <summary>
    /// 验证动机只是候选信号：保存稳定身份与可选来源刺激，但不携带承诺状态或任务引用。
    /// </summary>
    [Fact]
    public void Motivation_ShouldBeCandidateSignalWithoutCommitment()
    {
        var motivation = new MotivationSignal(
            new MotivationId("motivation:boredom:3"),
            "mind",
            "boredom",
            Now,
            sourceStimulus: new StimulusId("stimulus:internal:boredom"),
            expiresAt: Now.AddMinutes(10));

        Assert.Equal("motivation:boredom:3", motivation.Id.Value);
        Assert.Equal("mind", motivation.Source);
        Assert.Equal("boredom", motivation.Kind);
        Assert.Equal("stimulus:internal:boredom", motivation.SourceStimulus!.Value.Value);
        Assert.Equal(TimeSpan.Zero, motivation.CreatedAt.Offset);
        Assert.Equal(TimeSpan.Zero, motivation.ExpiresAt!.Value.Offset);

        var propertyNames = typeof(MotivationSignal)
            .GetProperties()
            .Select(property => property.Name)
            .ToArray();

        Assert.DoesNotContain("Status", propertyNames);
        Assert.DoesNotContain("TargetActivity", propertyNames);
        Assert.DoesNotContain(propertyNames, name => name.Contains("Operation", StringComparison.Ordinal));

        Assert.Throws<ArgumentException>(() => new MotivationSignal(
            default,
            "mind",
            "boredom",
            Now));

        Assert.Throws<ArgumentException>(() => new MotivationSignal(
            new MotivationId("motivation:x"),
            "   ",
            "boredom",
            Now));

        Assert.Throws<ArgumentException>(() => new MotivationSignal(
            new MotivationId("motivation:x"),
            "mind",
            "   ",
            Now));

        Assert.Throws<ArgumentException>(() => new MotivationSignal(
            new MotivationId("motivation:x"),
            "mind",
            "boredom",
            Now,
            sourceStimulus: (StimulusId?)default(StimulusId)));

        Assert.Throws<ArgumentOutOfRangeException>(() => new MotivationSignal(
            new MotivationId("motivation:x"),
            "mind",
            "boredom",
            Now,
            expiresAt: Now));
    }

    /// <summary>
    /// 验证行为意图支持 Candidate/Committed/Resolved 三种状态，并校验时间、标识与关联。
    /// </summary>
    [Fact]
    public void BehaviorIntention_ShouldSupportDeclaredStatusesAndValidateBounds()
    {
        foreach (var status in Enum.GetValues<BehaviorIntentionStatus>())
        {
            var intention = new BehaviorIntention(
                new IntentionId("intention:reply:7"),
                "reply_message",
                status,
                Now,
                sourceStimulus: new StimulusId("stimulus:message:42"),
                targetActivity: new ActivityId("activity:reply:7"),
                expiresAt: Now.AddMinutes(2));

            Assert.Equal(status, intention.Status);
            Assert.Equal("reply_message", intention.ActionKind);
            Assert.Equal("activity:reply:7", intention.TargetActivity!.Value.Value);
            Assert.Equal(TimeSpan.Zero, intention.CreatedAt.Offset);
        }

        Assert.Throws<ArgumentException>(() => new BehaviorIntention(
            default,
            "reply_message",
            BehaviorIntentionStatus.Candidate,
            Now));

        Assert.Throws<ArgumentException>(() => new BehaviorIntention(
            new IntentionId("intention:x"),
            "   ",
            BehaviorIntentionStatus.Candidate,
            Now));

        Assert.Throws<ArgumentOutOfRangeException>(() => new BehaviorIntention(
            new IntentionId("intention:x"),
            "reply_message",
            (BehaviorIntentionStatus)99,
            Now));

        Assert.Throws<ArgumentException>(() => new BehaviorIntention(
            new IntentionId("intention:x"),
            "reply_message",
            BehaviorIntentionStatus.Candidate,
            Now,
            sourceStimulus: (StimulusId?)default(StimulusId)));

        Assert.Throws<ArgumentException>(() => new BehaviorIntention(
            new IntentionId("intention:x"),
            "reply_message",
            BehaviorIntentionStatus.Candidate,
            Now,
            targetActivity: (ActivityId?)default(ActivityId)));

        Assert.Throws<ArgumentOutOfRangeException>(() => new BehaviorIntention(
            new IntentionId("intention:x"),
            "reply_message",
            BehaviorIntentionStatus.Candidate,
            Now,
            expiresAt: Now));
    }

    /// <summary>
    /// 验证恢复意图完整保存活动、策略、触发关联、挂起时间、有效期、情境与进度引用，
    /// 且不提供任何自动恢复或调度方法。
    /// </summary>
    [Fact]
    public void ResumeIntention_ShouldCarryRestoreContextWithoutExecutingResume()
    {
        var intention = new ResumeIntention(
            new ActivityId("activity:watching:1"),
            ResumePolicy.PreferResume,
            Now,
            triggeringIntention: new IntentionId("intention:reply:7"),
            validUntil: Now.AddMinutes(30),
            context: new ContextId("context:living_room"),
            progressReference: "  progress:watching:episode_3  ");

        Assert.Equal("activity:watching:1", intention.Activity.Value);
        Assert.Equal(ResumePolicy.PreferResume, intention.Policy);
        Assert.Equal("intention:reply:7", intention.TriggeringIntention!.Value.Value);
        Assert.Equal(TimeSpan.Zero, intention.SuspendedAt.Offset);
        Assert.Equal(TimeSpan.Zero, intention.ValidUntil!.Value.Offset);
        Assert.Equal("context:living_room", intention.Context!.Value.Value);
        Assert.Equal("progress:watching:episode_3", intention.ProgressReference);

        foreach (var policy in Enum.GetValues<ResumePolicy>())
        {
            var minimal = new ResumeIntention(
                new ActivityId("activity:x"),
                policy,
                Now);

            Assert.Equal(policy, minimal.Policy);
            Assert.Null(minimal.TriggeringIntention);
            Assert.Null(minimal.ValidUntil);
            Assert.Null(minimal.Context);
            Assert.Null(minimal.ProgressReference);
        }

        Assert.Throws<ArgumentException>(() => new ResumeIntention(
            default,
            ResumePolicy.AutoResume,
            Now));

        Assert.Throws<ArgumentOutOfRangeException>(() => new ResumeIntention(
            new ActivityId("activity:x"),
            (ResumePolicy)99,
            Now));

        Assert.Throws<ArgumentException>(() => new ResumeIntention(
            new ActivityId("activity:x"),
            ResumePolicy.AutoResume,
            Now,
            triggeringIntention: (IntentionId?)default(IntentionId)));

        Assert.Throws<ArgumentException>(() => new ResumeIntention(
            new ActivityId("activity:x"),
            ResumePolicy.AutoResume,
            Now,
            context: (ContextId?)default(ContextId)));

        Assert.Throws<ArgumentOutOfRangeException>(() => new ResumeIntention(
            new ActivityId("activity:x"),
            ResumePolicy.AutoResume,
            Now,
            validUntil: Now));

        var declaredMethods = typeof(ResumeIntention)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(method => method.Name)
            .ToArray();

        Assert.DoesNotContain("Resume", declaredMethods);
        Assert.DoesNotContain("Execute", declaredMethods);
        Assert.DoesNotContain("Schedule", declaredMethods);
    }

    /// <summary>
    /// 验证相同构造参数产生值相等且哈希一致的不可变意图/动机对象。
    /// </summary>
    [Fact]
    public void IntentionAndMotivation_ShouldBeDeterministicValueObjects()
    {
        var first = new BehaviorIntention(
            new IntentionId("intention:x"),
            "reply_message",
            BehaviorIntentionStatus.Candidate,
            Now);

        var second = new BehaviorIntention(
            new IntentionId("intention:x"),
            "reply_message",
            BehaviorIntentionStatus.Candidate,
            Now);

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());

        var resumeA = new ResumeIntention(
            new ActivityId("activity:x"),
            ResumePolicy.AutoResume,
            Now);

        var resumeB = new ResumeIntention(
            new ActivityId("activity:x"),
            ResumePolicy.AutoResume,
            Now);

        Assert.Equal(resumeA, resumeB);
        Assert.Equal(resumeA.GetHashCode(), resumeB.GetHashCode());
    }
}
