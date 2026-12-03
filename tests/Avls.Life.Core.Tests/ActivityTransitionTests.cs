// ============================================================================
// 模块分层：A1b - 领域模式和恢复验收 (Avls.Life.Core.Tests)
// 文件职责：检验可重复的切换、背景排序及仅影响相关活动的硬约束。
// ============================================================================

using Avls.Kernel.Hosting;
using Avls.Kernel.Operations;
using Avls.Life.Core.Activities;
using Avls.Life.Core.Common;
using Avls.Life.Core.Intentions;
using static Avls.Life.Core.Activities.LifeActivityCommands;

namespace Avls.Life.Core.Tests;

public sealed partial class ActivityModuleTests
{
    /// <summary>短时可恢复的会话切换保留原作业 ID 和进度；直到实际条件满足才恢复。</summary>
    [Fact]
    public async Task CodingReplyAndResume_KeepOriginalOperationAndIndependentWorkingContext()
    {
        var module = Module();
        await using var runtime = Runtime(module);
        var client = runtime.Bind(Owner);
        await PrepareOffice(client);
        await Applied(client, Start(Id(), Play, "player", ExecutionMode.Background));
        await Applied(client, Start(Id(), Work, "coding", ExecutionMode.Foreground, Shift));
        var origin = Find(module.Read(runtime.GetSnapshot()), Work).Operation;
        await runtime.AdvanceToAsync(At(20));
        var trigger = new IntentionId("approved-reply");
        await Applied(client, Switch(Id(), Reply, "message", ExecutionMode.Foreground, previous: Work,
            displacement: ActivityDisplacement.Suspend, trigger: trigger, recovery: ResumePolicy.AutoResume, validUntil: At(50)));
        var diverted = module.Read(runtime.GetSnapshot());
        Assert.Equal(Reply, diverted.Foreground);
        Assert.Equal(ExecutionMode.Paused, Find(diverted, Work).Activity.Mode);
        Assert.Equal(trigger, Assert.Single(diverted.Recoveries).TriggeringIntention);
        Assert.Null(Assert.Single(diverted.Contexts).EndedAt);
        await Denied(client, Resume(Id(), Work, ExecutionMode.Foreground, automatic: true, trigger: trigger, revision: diverted.Revision));
        await runtime.AdvanceToAsync(At(25));
        await Applied(client, Complete(Id(), Reply));
        var returning = runtime.GetSnapshot();
        await Denied(client, Resume(Id(), Work, ExecutionMode.Foreground, automatic: true,
            trigger: new IntentionId("wrong"), revision: returning.Revision));
        var stale = await client.ExecuteAsync(Resume(Id(), Work, ExecutionMode.Foreground, automatic: true,
            trigger: trigger, revision: returning.Revision - 1));
        Assert.Equal(RuntimeCommandStatus.Conflict, stale.Status);
        Assert.Equal("revision_mismatch", stale.Code);
        Assert.Same(returning, runtime.GetSnapshot());
        await Applied(client, Resume(Id(), Work, ExecutionMode.Foreground, automatic: true, trigger: trigger, revision: returning.Revision));
        await runtime.AdvanceToAsync(At(65));
        var snapshot = runtime.GetSnapshot();
        var view = module.Read(snapshot);
        Assert.Equal(Work, view.Foreground);
        Assert.Empty(view.Recoveries);
        Assert.Equal(origin, Find(view, Work).Operation);
        Assert.Equal(120, snapshot.FindOperation(origin)!.Progress!.Amount);
        Assert.Equal(TimeSpan.FromTicks(60), snapshot.FindOperation(origin)!.ActiveDuration);
        Assert.Equal(TimeSpan.FromTicks(65), snapshot.GetWallDuration(origin));
        Assert.Equal(TimeSpan.FromTicks(65), snapshot.FindOperation(Find(view, Play).Operation)!.ActiveDuration);
        Assert.Null(Assert.Single(view.Contexts).EndedAt);
    }

    /// <summary>获批的降级保留原任务，逻辑区间按前一模式积算而不是倒推。</summary>
    [Fact]
    public async Task ApprovedDegrade_RunsBothWithoutCreditingNewRateBeforeBoundary()
    {
        var module = Module();
        await using var runtime = Runtime(module);
        var client = runtime.Bind(Owner);
        await PrepareOffice(client);
        await Applied(client, Start(Id(), Work, "coding", ExecutionMode.Foreground, Shift));
        await runtime.AdvanceToAsync(At(5));
        await Applied(client, Switch(Id(), Reply, "message", ExecutionMode.Foreground, previous: Work,
            displacement: ActivityDisplacement.Degrade));
        await runtime.AdvanceToAsync(At(9));
        var state = runtime.GetSnapshot();
        var view = module.Read(state);
        var link = Find(view, Work);
        Assert.Equal(ExecutionMode.Degraded, link.Activity.Mode);
        Assert.Equal(OperationStatus.Running, state.FindOperation(link.Operation)!.Status);
        Assert.Equal(14, state.FindOperation(link.Operation)!.Progress!.Amount);
        Assert.Equal(Reply, view.Foreground);
        Assert.Empty(view.Recoveries);
    }

    /// <summary>新前景优先，存量后台按稳定 ID 取得有限模式，后台新请求不能挤占已运行活动。</summary>
    [Fact]
    public async Task FiniteAllocation_UsesForegroundThenStableBackgroundOrderWithoutBackendPreemption()
    {
        var focus = new ActivityId("focus");
        var alpha = new ActivityId("alpha");
        var beta = new ActivityId("beta");
        var intruder = new ActivityId("new-background");
        var module = new LifeActivityModule(Owner, [
            new("background", [new(ExecutionMode.Background, new(40, 0, 0, 0, 0, false)),
                new(ExecutionMode.Degraded, new(5, 0, 0, 0, 0, false))]),
            new("front", [new(ExecutionMode.Foreground, new(55, 0, 0, 0, 0, true))]),
            new("push", [new(ExecutionMode.Background, new(4, 0, 0, 0, 0, false))])
        ]);
        await using var runtime = Runtime(module);
        var client = runtime.Bind(Owner);
        await Applied(client, Initialize(Id(), "station"));
        await Applied(client, Start(Id(), beta, "background", ExecutionMode.Background));
        await Applied(client, Start(Id(), alpha, "background", ExecutionMode.Background));
        await Applied(client, Switch(Id(), focus, "front", ExecutionMode.Foreground));
        var before = runtime.GetSnapshot();
        var view = module.Read(before);
        Assert.Equal(focus, view.Foreground);
        Assert.Equal(ExecutionMode.Background, Find(view, alpha).Activity.Mode);
        Assert.Equal(ExecutionMode.Degraded, Find(view, beta).Activity.Mode);
        await Denied(client, Switch(Id(), intruder, "push", ExecutionMode.Background));
        Assert.Same(before, runtime.GetSnapshot());
    }

    /// <summary>显式替换须真的取得前景；若物理资源仍被独立设备占有，旧活动不能终止。</summary>
    [Fact]
    public async Task Replace_IsAtomic_WhenOnlyNewBackgroundFallbackFits()
    {
        var alternate = new ActivityId("alternate");
        var module = new LifeActivityModule(Owner, [
            new("front", [new(ExecutionMode.Foreground, new(55, 0, 0, 0, 0, true))]),
            new("device", [new(ExecutionMode.Background, new(0, 0, 0, 0, 0, false),
                physical: [new(Speaker, new("slot", 1))])], canPause: false),
            new("alternate", [new(ExecutionMode.Foreground, new(55, 0, 0, 0, 0, true),
                physical: [new(Speaker, new("slot", 1))]), new(ExecutionMode.Degraded, new(1, 0, 0, 0, 0, false))])
        ], [new(Speaker, ResourceKind.Exclusive, new("slot", 1))]);
        await using var runtime = Runtime(module);
        var client = runtime.Bind(Owner);
        await Applied(client, Initialize(Id(), "station"));
        await Applied(client, Start(Id(), Work, "front", ExecutionMode.Foreground));
        await Applied(client, Start(Id(), Play, "device", ExecutionMode.Background));
        var before = runtime.GetSnapshot();
        await Denied(client, Switch(Id(), alternate, "alternate", ExecutionMode.Foreground, previous: Work,
            displacement: ActivityDisplacement.Replace));
        Assert.Same(before, runtime.GetSnapshot());
        await Applied(client, Switch(Id(), alternate, "alternate", ExecutionMode.Foreground));
        var coexist = module.Read(runtime.GetSnapshot());
        Assert.Equal(Work, coexist.Foreground);
        Assert.Equal(ExecutionMode.Degraded, Find(coexist, alternate).Activity.Mode);
        await Applied(client, Invalidate(Id(), [Play], "speaker-off"));
        await Applied(client, Switch(Id(), Reply, "alternate", ExecutionMode.Foreground, previous: Work,
            displacement: ActivityDisplacement.Replace));
        var after = module.Read(runtime.GetSnapshot());
        Assert.Equal(Reply, after.Foreground);
        Assert.Equal(ActivityLifecycle.Abandoned, Find(after, Work).Activity.Lifecycle);
    }

    /// <summary>地点发生改变时只暂停受影响活动，回到合法地点后同一活动可显式恢复。</summary>
    [Fact]
    public async Task HardLocationConstraint_DoesNotTouchIndependentPlayback()
    {
        var module = Module();
        await using var runtime = Runtime(module);
        var client = runtime.Bind(Owner);
        await PrepareOffice(client);
        await Applied(client, Start(Id(), Work, "coding", ExecutionMode.Foreground, Shift));
        await Applied(client, Start(Id(), Play, "player", ExecutionMode.Background));
        var initial = Find(module.Read(runtime.GetSnapshot()), Work).Operation;
        await runtime.AdvanceToAsync(At(2));
        await Applied(client, Move(Id(), "outside"));
        var after = runtime.GetSnapshot();
        Assert.Null(module.Read(after).Foreground);
        Assert.Equal(ExecutionMode.Paused, Find(module.Read(after), Work).Activity.Mode);
        Assert.Equal(ResumePolicy.PreferResume, Assert.Single(module.Read(after).Recoveries).Policy);
        Assert.Equal(ActivityLifecycle.Ongoing, Find(module.Read(after), Play).Activity.Lifecycle);
        await Denied(client, Resume(Id(), Work, ExecutionMode.Foreground));
        await Applied(client, Move(Id(), "office"));
        await Denied(client, Resume(Id(), Work, ExecutionMode.Foreground, automatic: true,
            trigger: new IntentionId("made-up"), revision: runtime.GetSnapshot().Revision));
        await Applied(client, Resume(Id(), Work, ExecutionMode.Foreground));
        var beforeHardFault = runtime.GetSnapshot();
        Assert.Equal(initial, Find(module.Read(beforeHardFault), Work).Operation);
        await Denied(client, Invalidate(Id(), [], "not-scoped"));
        await Applied(client, Invalidate(Id(), [Work], "incapacity"));
        var invalidated = module.Read(runtime.GetSnapshot());
        Assert.Equal(ActivityLifecycle.Failed, Find(invalidated, Work).Activity.Lifecycle);
        Assert.Equal(ActivityLifecycle.Ongoing, Find(invalidated, Play).Activity.Lifecycle);
        Assert.Null(Assert.Single(invalidated.Contexts).EndedAt);
    }

    /// <summary>过期或撤回不能被同 ID 的迟到恢复复活；重验失败保留活动及工作量。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recoveries_ExpireOrAreWithdrawn_WithoutResumingOrDeletingWork(bool withdraw)
    {
        var module = Module();
        await using var runtime = Runtime(module);
        var client = runtime.Bind(Owner);
        await PrepareOffice(client);
        await Applied(client, Start(Id(), Work, "coding", ExecutionMode.Foreground, Shift));
        await runtime.AdvanceToAsync(At(2));
        var trigger = new IntentionId("interrupt");
        await Denied(client, Switch(Id(), Reply, "message", ExecutionMode.Foreground, previous: Work,
            displacement: ActivityDisplacement.Suspend, recovery: ResumePolicy.AutoResume));
        await Applied(client, Switch(Id(), Reply, "message", ExecutionMode.Foreground, previous: Work,
            displacement: ActivityDisplacement.Suspend, trigger: trigger, validUntil: At(4), recovery: ResumePolicy.AutoResume));
        if (withdraw) await Applied(client, WithdrawRecovery(Id(), Work));
        await runtime.AdvanceToAsync(At(7));
        await Applied(client, Complete(Id(), Reply));
        var state = runtime.GetSnapshot();
        var view = module.Read(state);
        Assert.Empty(view.Recoveries);
        var work = Find(view, Work);
        Assert.Equal(ExecutionMode.Paused, work.Activity.Mode);
        Assert.Equal(4, state.FindOperation(work.Operation)!.Progress!.Amount);
        await Denied(client, Resume(Id(), Work, ExecutionMode.Foreground, automatic: true, trigger: trigger, revision: state.Revision));
        Assert.Same(state, runtime.GetSnapshot());
    }

    /// <summary>降容和模式变更同版本提交；容量恢复不是自动复工授权。</summary>
    [Fact]
    public async Task CapacityDrop_DegradesThenPausesAtomically_AndIncreaseDoesNotAutoresume()
    {
        var module = Module();
        await using var runtime = Runtime(module);
        var client = runtime.Bind(Owner);
        await PrepareOffice(client);
        await Applied(client, Start(Id(), Play, "player", ExecutionMode.Background));
        await Applied(client, Start(Id(), Work, "coding", ExecutionMode.Foreground, Shift));
        var resource = new ResourceId(Owner, "subject", "executive");
        var original = runtime.GetSnapshot();
        await Applied(client, SetCapacity(Id(), LifeAttentionDimension.Executive, 40));
        var reduced = runtime.GetSnapshot();
        var view = module.Read(reduced);
        Assert.Equal(original.Revision + 1, reduced.Revision);
        Assert.Equal(40, reduced.FindResource(resource)!.Capacity.Ticks);
        Assert.Equal(35, Assert.Single(reduced.GetResourceAllocations(resource)).Amount.Ticks);
        Assert.Equal(ExecutionMode.Degraded, Find(view, Work).Activity.Mode);
        Assert.Null(view.Foreground);
        await Applied(client, SetCapacity(Id(), LifeAttentionDimension.Executive, 10));
        var paused = runtime.GetSnapshot();
        Assert.Equal(10, paused.FindResource(resource)!.Capacity.Ticks);
        Assert.Empty(paused.GetResourceAllocations(resource));
        Assert.Equal(ExecutionMode.Paused, Find(module.Read(paused), Work).Activity.Mode);
        await Applied(client, SetCapacity(Id(), LifeAttentionDimension.Executive, 100));
        var restored = module.Read(runtime.GetSnapshot());
        Assert.Equal(ExecutionMode.Paused, Find(restored, Work).Activity.Mode);
        Assert.Equal(ExecutionMode.Background, Find(restored, Play).Activity.Mode);
        Assert.Null(Assert.Single(restored.Contexts).EndedAt);
        Assert.Single(restored.Recoveries);
    }

    /// <summary>无法合法降容时不发布超容状态或停止不可暂停活动。</summary>
    [Fact]
    public async Task CapacityDrop_RejectsWhenRequiredModeCannotPauseOrDegrade()
    {
        var module = new LifeActivityModule(Owner,
            [new("fixed", [new(ExecutionMode.Foreground, new(90, 0, 0, 0, 0, true))], canPause: false)]);
        await using var runtime = Runtime(module);
        var client = runtime.Bind(Owner);
        await Applied(client, Initialize(Id(), "site"));
        await Applied(client, Start(Id(), Work, "fixed", ExecutionMode.Foreground));
        var before = runtime.GetSnapshot();
        await Denied(client, SetCapacity(Id(), LifeAttentionDimension.Executive, 50));
        Assert.Same(before, runtime.GetSnapshot());
        Assert.Equal(Work, module.Read(before).Foreground);
    }

    /// <summary>软挂起保留定义的物理持有；失败切换不会泄漏已暂存的恢复定时器。</summary>
    [Fact]
    public async Task PauseRetention_ProtectsPhysicalDeviceAndRejectedSwitchDoesNotLeakTimer()
    {
        var module = new LifeActivityModule(Owner, [
            new("device", [new(ExecutionMode.Foreground, new(50, 0, 0, 0, 0, true),
                physical: [new(Speaker, new("slot", 1), RetainWhilePaused: true)])]),
            new("reply", [new(ExecutionMode.Foreground, new(40, 0, 0, 0, 0, true))])
        ], [new(Speaker, ResourceKind.Exclusive, new("slot", 1))]);
        await using var runtime = Runtime(module);
        var client = runtime.Bind(Owner);
        await Applied(client, Initialize(Id(), "station"));
        await Applied(client, Start(Id(), Work, "device", ExecutionMode.Foreground));
        var before = runtime.GetSnapshot();
        await Denied(client, Switch(Id(), Play, "device", ExecutionMode.Foreground, previous: Work,
            displacement: ActivityDisplacement.Suspend, validUntil: At(3)));
        Assert.Same(before, runtime.GetSnapshot());
        await runtime.AdvanceToAsync(At(5));
        Assert.Equal(before.Revision + 1, runtime.GetSnapshot().Revision);
        await Applied(client, Switch(Id(), Reply, "reply", ExecutionMode.Foreground, previous: Work,
            displacement: ActivityDisplacement.Suspend));
        var paused = runtime.GetSnapshot();
        var link = Find(module.Read(paused), Work);
        var held = Assert.Single(paused.GetAllocations(link.Operation));
        Assert.Equal(Speaker, held.Resource);
        Assert.Equal(ExecutionMode.Paused, link.Activity.Mode);
        Assert.Equal(Reply, module.Read(paused).Foreground);
    }

    private static async Task PrepareOffice(RuntimeClient client)
    {
        await Applied(client, Initialize(Id(), "office"));
        await Applied(client, OpenContext(Id(), Shift, "shift", place: "office"));
    }
}
