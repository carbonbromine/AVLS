// ============================================================================
// 模块分层：A2a - 活跃刺激与真实观察验收 (Avls.Life.Core.Tests)
// 文件职责：验证来源绑定、单调水位防复活、精确到期、有界容量及真实观察隔离。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Common;
using Avls.Kernel.Hosting;
using Avls.Life.Core.Activities;
using Avls.Life.Core.Common;
using Avls.Life.Core.Perception;
using static Avls.Life.Core.Perception.PerceptionCommands;

namespace Avls.Life.Core.Tests;

/// <summary>通过宿主装配验证 A2a 感知注册表与真实观察边界（A08–A10）。</summary>
public sealed class PerceptionModuleTests
{
    private static readonly NamespaceId Observer = new("perception");
    private static readonly NamespaceId Body = new("body");
    private static readonly NamespaceId Mail = new("mail");
    private static readonly NamespaceId Calendar = new("calendar");
    private static readonly DateTimeOffset Origin = DateTimeOffset.UnixEpoch;

    /// <summary>构造期拒绝非法观察者、角色重叠、重复来源、内部类型或越界容量。</summary>
    [Fact]
    public void Constructor_RejectsInvalidAuthorityOrBounds()
    {
        Assert.Throws<ArgumentException>(() => new StimulusSourceRegistration(default, [StimulusKind.Persistent]));
        Assert.Throws<ArgumentException>(() => new StimulusSourceRegistration(NamespaceId.Kernel, [StimulusKind.Persistent]));
        Assert.Throws<ArgumentException>(() => new StimulusSourceRegistration(Body, []));
        Assert.Throws<ArgumentException>(() => new StimulusSourceRegistration(Body, [StimulusKind.Internal]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StimulusSourceRegistration(Body, [StimulusKind.Persistent], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StimulusSourceRegistration(Body, [StimulusKind.Persistent], 257));

        var valid = new StimulusSourceRegistration(Body, [StimulusKind.Persistent]);
        Assert.Throws<ArgumentException>(() => new PerceptionModule(default, [valid]));
        Assert.Throws<ArgumentException>(() => new PerceptionModule(NamespaceId.Kernel, [valid]));
        Assert.Throws<ArgumentException>(() => new PerceptionModule(Body, [valid]));
        Assert.Throws<ArgumentException>(() => new PerceptionModule(Observer, [valid, new(Body, [StimulusKind.Transient])]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PerceptionModule(Observer, [valid], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PerceptionModule(Observer, [valid], 4097));
    }

    /// <summary>A08：未注意的轻微疼痛撤回与瞬时声响过期后，不产生观察或主观历史；已注意后撤回保留历史。</summary>
    [Fact]
    public async Task UnnoticedStimulus_LeavesNoObservation_WhileNoticedHistorySurvivesWithdrawal()
    {
        var module = CreateModule();
        var facts = new List<RuntimeFact>();
        await using var runtime = CreateRuntime(module, facts);
        var body = runtime.Bind(Body);
        var observer = runtime.Bind(Observer);

        var painId = SignalId(Body, StimulusKind.Persistent, "stomach");
        var soundId = SignalId(Body, StimulusKind.Transient, "door-click", occurrence: 2);

        await Applied(body, Report(Id(), StimulusKind.Persistent, "stomach", 1, StimulusIntensity.Low, "visceral", "mild-ache"));
        await Applied(body, Report(Id(), StimulusKind.Transient, "door-click", 2, StimulusIntensity.Low, "auditory", expires: At(5)));
        Assert.Equal(2, module.ReadCurrent(runtime.GetSnapshot()).Length);
        Assert.Empty(module.ReadHistory(runtime.GetSnapshot()));

        // 未注意即撤回与到期
        await Applied(body, Withdraw(Id(), StimulusKind.Persistent, "stomach", 3));
        await runtime.AdvanceToAsync(At(5));

        var afterGone = runtime.GetSnapshot();
        Assert.Empty(module.ReadCurrent(afterGone));
        Assert.Empty(module.ReadHistory(afterGone));
        await Rejected(observer, ObserveDelivered(Id(), painId, 1));
        await Rejected(observer, ObserveDelivered(Id(), soundId, 2));
        Assert.Same(afterGone, runtime.GetSnapshot());

        // 再次出现并真实交付注意后撤回：活跃列表清空，但真实观察历史保留且可确认
        await Applied(body, Report(Id(), StimulusKind.Persistent, "stomach", 4, StimulusIntensity.Medium, "visceral", "ache-again"));
        await Applied(observer, ObserveDelivered(Id(), painId, 4));
        var noticed = Assert.Single(module.ReadCurrent(runtime.GetSnapshot()));
        Assert.Equal(AwarenessStatus.Noticed, noticed.Record.Awareness);
        await Applied(body, Withdraw(Id(), StimulusKind.Persistent, "stomach", 5));

        var withdrawn = runtime.GetSnapshot();
        Assert.Empty(module.ReadCurrent(withdrawn));
        var hist = Assert.Single(module.ReadHistory(withdrawn));
        Assert.Equal(painId, hist.Stimulus);
        Assert.Equal(4, hist.SourceRevision);
        Assert.False(hist.Acknowledged);

        await Applied(observer, Acknowledge(Id(), painId, 4));
        Assert.True(Assert.Single(module.ReadHistory(runtime.GetSnapshot())).Acknowledged);
        Assert.Empty(module.ReadCurrent(runtime.GetSnapshot()));
        await Rejected(observer, Acknowledge(Id(), painId, 4));
    }

    /// <summary>A09：感知注意与确认不改写业务未读状态；通知消退后未读业务对象仍独立存在。</summary>
    [Fact]
    public async Task NotificationAwareness_IsOrthogonalToIndependentUnreadState()
    {
        var module = CreateModule();
        var mailboxNs = new NamespaceId("mailbox_domain");
        var setUnread = new RuntimeCommandRegistration(mailboxNs, "mail.set-unread", (tx, cmd) =>
        {
            tx.SetState("msg-1", cmd.Payload!.Value);
            return true;
        });
        await using var runtime = new RuntimeCoordinator(Origin, [.. module.Commands, setUnread]);
        var mailSource = runtime.Bind(Mail);
        var mailDomain = runtime.Bind(mailboxNs);
        var observer = runtime.Bind(Observer);

        await Applied(mailDomain, new RuntimeCommand(Id(), "mail.set-unread", payload: JsonSerializer.SerializeToElement(new { unread = true })));
        await Applied(mailSource, Report(Id(), StimulusKind.Notification, "msg-1", 1, StimulusIntensity.Medium, "visual", "banner", expires: At(10)));

        var bannerId = SignalId(Mail, StimulusKind.Notification, "msg-1");
        await Applied(observer, ObserveDelivered(Id(), bannerId, 1));
        await Applied(observer, Acknowledge(Id(), bannerId, 1));
        Assert.Equal(AwarenessStatus.Acknowledged, Assert.Single(module.ReadCurrent(runtime.GetSnapshot())).Record.Awareness);

        // 通知到期消失后，业务未读状态依然为 true
        await runtime.AdvanceToAsync(At(10));
        var snap = runtime.GetSnapshot();
        Assert.Empty(module.ReadCurrent(snap));
        Assert.True(snap.TryReadState(mailboxNs, "msg-1", out var msgState));
        Assert.True(msgState!.Value.GetProperty("unread").GetBoolean());
    }

    /// <summary>A10：稳定 ID 重复采样只更新单条；重复命令幂等；旧/重复版本与迟到已过期报告不会复活刺激。</summary>
    [Fact]
    public async Task StableIdDedup_AndMonotonicWatermark_PreventStaleResurrection()
    {
        var module = CreateModule();
        var facts = new List<RuntimeFact>();
        await using var runtime = CreateRuntime(module, facts);
        var body = runtime.Bind(Body);
        var observer = runtime.Bind(Observer);
        var painId = SignalId(Body, StimulusKind.Persistent, "headache");

        var firstId = Id();
        var firstCmd = Report(firstId, StimulusKind.Persistent, "headache", 1, StimulusIntensity.Low, "somatic", "dull");
        var firstResult = await body.ExecuteAsync(firstCmd);
        Assert.Equal(RuntimeCommandStatus.Success, firstResult.Status);
        var afterFirst = runtime.GetSnapshot();
        var factsAfterFirst = facts.Count;
        var dupResult = await body.ExecuteAsync(firstCmd);
        Assert.Equal(RuntimeCommandStatus.Success, dupResult.Status);
        Assert.Equal(firstResult.Revision, dupResult.Revision);
        Assert.Same(afterFirst, runtime.GetSnapshot());
        Assert.Equal(factsAfterFirst, facts.Count);
        var conflictResult = await body.ExecuteAsync(Report(firstId, StimulusKind.Persistent, "headache", 2, StimulusIntensity.High, "somatic", "tampered"));
        Assert.Equal(RuntimeCommandStatus.Conflict, conflictResult.Status);

        await Applied(observer, ObserveDelivered(Id(), painId, 1));
        await runtime.AdvanceToAsync(At(3));
        await Applied(body, Report(Id(), StimulusKind.Persistent, "headache", 2, StimulusIntensity.High, "somatic", "sharp"));

        var updated = runtime.GetSnapshot();
        var live = Assert.Single(module.ReadCurrent(updated));
        Assert.Equal(painId, live.Record.Id);
        Assert.Equal(2, live.Record.SourceRevision);
        Assert.Equal(Origin, live.Record.CreatedAt);
        Assert.Equal(At(3), live.Record.UpdatedAt);
        Assert.Equal(StimulusIntensity.High, live.Intensity);
        Assert.Equal(AwarenessStatus.Unnoticed, live.Record.Awareness);

        // 不同 command ID 的重复或更旧版本必须拒绝，且无新事实
        var factCount = facts.Count;
        await Rejected(body, Report(Id(), StimulusKind.Persistent, "headache", 2, StimulusIntensity.Low, "somatic"));
        await Rejected(body, Report(Id(), StimulusKind.Persistent, "headache", 1, StimulusIntensity.Low, "somatic"));
        await Rejected(body, Withdraw(Id(), StimulusKind.Persistent, "headache", 2));
        Assert.Same(updated, runtime.GetSnapshot());
        Assert.Equal(factCount, facts.Count);

        // 撤回后活跃集合为空，旧版本依然不得复活
        await Applied(body, Withdraw(Id(), StimulusKind.Persistent, "headache", 3));
        var emptySnap = runtime.GetSnapshot();
        Assert.Empty(module.ReadCurrent(emptySnap));
        await Rejected(body, Report(Id(), StimulusKind.Persistent, "headache", 1, StimulusIntensity.Severe, "somatic"));
        await Rejected(body, Report(Id(), StimulusKind.Persistent, "headache", 3, StimulusIntensity.Severe, "somatic"));
        Assert.Same(emptySnap, runtime.GetSnapshot());

        // 迟到且已过期的更高版本只推进水位，不生成可见刺激
        var beforeLate = facts.Count;
        await Applied(body, Report(Id(), StimulusKind.Persistent, "headache", 5, StimulusIntensity.Medium, "somatic",
            expires: At(2), occurredAt: new DateTimeOffset(1970, 1, 1, 8, 0, 1, TimeSpan.FromHours(8))));
        Assert.Empty(module.ReadCurrent(runtime.GetSnapshot()));
        Assert.Equal(beforeLate, facts.Count);
        await Rejected(body, Report(Id(), StimulusKind.Persistent, "headache", 4, StimulusIntensity.Medium, "somatic"));
        await Rejected(body, Report(Id(), StimulusKind.Persistent, "headache", 5, StimulusIntensity.Medium, "somatic"));
    }

    /// <summary>瞬时刺激必须有 TTL 且按发生版本区分；义务以 deadline 封顶并在精确边界发布到期事实。</summary>
    [Fact]
    public async Task TransientAndObligation_EnforceRequiredTimingsAndUtcNormalization()
    {
        var module = CreateModule();
        var facts = new List<RuntimeFact>();
        await using var runtime = CreateRuntime(module, facts);
        var body = runtime.Bind(Body);
        var calendar = runtime.Bind(Calendar);

        await Rejected(body, Report(Id(), StimulusKind.Transient, "ping", 1, StimulusIntensity.Low, "auditory"));
        await Applied(body, Report(Id(), StimulusKind.Transient, "ping", 1, StimulusIntensity.Low, "auditory", expires: At(4)));
        await Applied(body, Report(Id(), StimulusKind.Transient, "ping", 2, StimulusIntensity.Low, "auditory", expires: At(6)));
        Assert.Equal(2, module.ReadCurrent(runtime.GetSnapshot()).Length);
        await Rejected(body, Withdraw(Id(), StimulusKind.Transient, "ping", 2, occurrence: 2));
        await Applied(body, Withdraw(Id(), StimulusKind.Transient, "ping", 3, occurrence: 1));
        Assert.Single(module.ReadCurrent(runtime.GetSnapshot()));

        // 义务必填 deadline；提供东八区偏移时自动规范到 UTC，并覆盖更晚的 expires
        await Rejected(calendar, Report(Id(), StimulusKind.Obligation, "standup", 1, StimulusIntensity.Medium, "schedule"));
        var duePlus8 = At(8).ToOffset(TimeSpan.FromHours(8));
        var lateOccurred = Origin.ToOffset(TimeSpan.FromHours(8));
        await Applied(calendar, Report(Id(), StimulusKind.Obligation, "standup", 1, StimulusIntensity.Medium, "schedule",
            expires: At(20), deadline: duePlus8, occurredAt: lateOccurred));

        var obligation = module.ReadCurrent(runtime.GetSnapshot()).Single(x => x.Record.Kind == StimulusKind.Obligation);
        Assert.Equal(At(8), obligation.Record.ExpiresAt);
        Assert.Equal(TimeSpan.Zero, obligation.Record.ExpiresAt!.Value.Offset);
        Assert.Equal(TimeSpan.Zero, obligation.OccurredAt!.Value.Offset);

        await runtime.AdvanceToAsync(At(8));
        Assert.Empty(module.ReadCurrent(runtime.GetSnapshot()));
        Assert.Contains(facts, f => f.Topic == "calendar.stimulus.deadline-reached");

        // 用已过 deadline 的新版本覆盖活跃义务时同样发布 deadline-reached
        await Applied(calendar, Report(Id(), StimulusKind.Obligation, "review", 2, StimulusIntensity.High, "schedule", deadline: At(15)));
        facts.Clear();
        await Applied(calendar, Report(Id(), StimulusKind.Obligation, "review", 3, StimulusIntensity.High, "schedule", deadline: At(7)));
        Assert.Empty(module.ReadCurrent(runtime.GetSnapshot()));
        Assert.Contains(facts, f => f.Topic == "calendar.stimulus.deadline-reached");
    }

    /// <summary>角色与来源严格隔离、容量上限与观察历史 FIFO 有界、Severe 报告不越权中断 A1 活动。</summary>
    [Fact]
    public async Task AuthorityIsolation_CapacityBounds_AndSevereReportWithoutHardConstraint()
    {
        var module = new PerceptionModule(Observer, [
            new(Body, [StimulusKind.Persistent], maxActive: 2),
            new(Mail, [StimulusKind.Notification], maxActive: 2)
        ], historyCapacity: 2);
        var lifeNs = new NamespaceId("life");
        var activities = new LifeActivityModule(lifeNs, [
            new("coding", [new(ExecutionMode.Foreground, new(60, 40, 0, 0, 20, true))])
        ]);
        await using var runtime = new RuntimeCoordinator(Origin,
            [.. module.Commands, .. activities.Commands],
            new RuntimeBoundaryOptions(intervals: [activities.Interval]));
        var body = runtime.Bind(Body);
        var mail = runtime.Bind(Mail);
        var observer = runtime.Bind(Observer);
        var life = runtime.Bind(lifeNs);

        await Applied(life, LifeActivityCommands.Initialize(Id(), "office"));
        var work = new ActivityId("work");
        await Applied(life, LifeActivityCommands.Start(Id(), work, "coding", ExecutionMode.Foreground));

        // 越权与未授权 schema 拒绝
        await Rejected(body, Report(Id(), StimulusKind.Notification, "spoof", 1, StimulusIntensity.High, "visual"));
        await Rejected(observer, Report(Id(), StimulusKind.Persistent, "spoof", 1, StimulusIntensity.High, "somatic"));
        await Rejected(body, ObserveDelivered(Id(), SignalId(Body, StimulusKind.Persistent, "p1"), 1));
        await Rejected(mail, Acknowledge(Id(), SignalId(Body, StimulusKind.Persistent, "p1"), 1));

        // 满容拒绝新项且不推进水位；原地更新旧项允许；Severe 强度不会自动暂停/终止 A1 活动
        await Applied(body, Report(Id(), StimulusKind.Persistent, "p1", 1, StimulusIntensity.Severe, "somatic"));
        await Applied(body, Report(Id(), StimulusKind.Persistent, "p2", 2, StimulusIntensity.Low, "somatic", expires: At(5)));
        await Rejected(body, Report(Id(), StimulusKind.Persistent, "p3", 3, StimulusIntensity.Low, "somatic"));
        await Applied(body, Report(Id(), StimulusKind.Persistent, "p1", 3, StimulusIntensity.Severe, "somatic", "updated"));
        Assert.Equal(work, activities.Read(runtime.GetSnapshot()).Foreground);

        // 过期释放名额后新项允许
        await runtime.AdvanceToAsync(At(5));
        await Applied(body, Report(Id(), StimulusKind.Persistent, "p3", 4, StimulusIntensity.Medium, "somatic"));
        await Applied(mail, Report(Id(), StimulusKind.Notification, "m1", 1, StimulusIntensity.Medium, "visual"));

        // 观察历史 FIFO 有界（容量 2）且重复观察、未观察确认、旧版本观察均拒绝
        var p1 = SignalId(Body, StimulusKind.Persistent, "p1");
        var p3 = SignalId(Body, StimulusKind.Persistent, "p3");
        var m1 = SignalId(Mail, StimulusKind.Notification, "m1");
        await Rejected(observer, ObserveDelivered(Id(), p1, 1));
        await Rejected(observer, Acknowledge(Id(), p1, 3));
        await Applied(observer, ObserveDelivered(Id(), p1, 3));
        await Rejected(observer, ObserveDelivered(Id(), p1, 3));
        await Applied(observer, ObserveDelivered(Id(), p3, 4));
        await Applied(observer, ObserveDelivered(Id(), m1, 1));

        var history = module.ReadHistory(runtime.GetSnapshot());
        Assert.Equal(2, history.Length);
        Assert.Equal(p3, history[0].Stimulus);
        Assert.Equal(m1, history[1].Stimulus);

        // 即使 p1 已从历史淘汰，只要仍活跃且已注意，仍可确认一次
        await Applied(observer, Acknowledge(Id(), p1, 3));
        Assert.Equal(AwarenessStatus.Acknowledged,
            module.ReadCurrent(runtime.GetSnapshot()).Single(x => x.Record.Id == p1).Record.Awareness);
        await Rejected(observer, Acknowledge(Id(), p1, 3));
    }

    private static PerceptionModule CreateModule(int historyCapacity = 16) => new(Observer, [
        new(Body, [StimulusKind.Persistent, StimulusKind.Transient]),
        new(Mail, [StimulusKind.Notification]),
        new(Calendar, [StimulusKind.Obligation])
    ], historyCapacity);

    private static RuntimeCoordinator CreateRuntime(PerceptionModule module, List<RuntimeFact> facts) =>
        new(Origin, module.Commands, new RuntimeBoundaryOptions(observers: [fact =>
        {
            facts.Add(fact);
            return ValueTask.CompletedTask;
        }]));

    private static Guid Id() => Guid.NewGuid();
    private static DateTimeOffset At(long ticks) => Origin.AddTicks(ticks);

    private static async Task Applied(RuntimeClient client, RuntimeCommand command)
    {
        var result = await client.ExecuteAsync(command);
        Assert.Equal(RuntimeCommandStatus.Success, result.Status);
    }

    private static async Task Rejected(RuntimeClient client, RuntimeCommand command)
    {
        var result = await client.ExecuteAsync(command);
        Assert.Equal(RuntimeCommandStatus.Rejected, result.Status);
    }
}
