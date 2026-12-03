// ============================================================================
// 模块分层：A1 - 活动与情境纵向验收 (Avls.Life.Core.Tests)
// 文件职责：用可重复场景验证真实账本、情境独立性、进度及焦点来源。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Hosting;
using Avls.Kernel.Operations;
using Avls.Life.Core.Activities;
using Avls.Life.Core.Common;
using Avls.Life.Core.Profiles;
using static Avls.Life.Core.Activities.LifeActivityCommands;

namespace Avls.Life.Core.Tests;

/// <summary>通过宿主真实装配和命令提交验收 A1 的领域集成。</summary>
public sealed partial class ActivityModuleTests
{
    private static readonly NamespaceId Owner = new("life");
    private static readonly DateTimeOffset Origin = DateTimeOffset.UnixEpoch;
    private static readonly ContextId Shift = new("shift");
    private static readonly ActivityId Work = new("work");
    private static readonly ActivityId Play = new("playback");
    private static readonly ActivityId Reply = new("reply");
    private static readonly ResourceId Speaker = new(Owner, "devices", "speaker");

    /// <summary>在岗不是任务；完成编程不会结束情境，播放器能独立执行。</summary>
    [Fact]
    public async Task ContextAndPlayback_DoNotFollowProgrammingLifecycle()
    {
        var module = Module(workTarget: 8);
        await using var runtime = Runtime(module);
        var client = runtime.Bind(Owner);
        var empty = module.Read(runtime.GetSnapshot());
        Assert.Empty(empty.Activities);
        Assert.Empty(empty.Contexts);
        Assert.Null(empty.Place);
        Assert.Null(runtime.GetSnapshot().FindResource(module.ForegroundResource));
        await Applied(client, Initialize(Id(), "office"));
        await Applied(client, OpenContext(Id(), Shift, "work-shift", At(15), "office"));
        await Applied(client, Start(Id(), Play, "player", ExecutionMode.Background));
        await Applied(client, Start(Id(), Work, "coding", ExecutionMode.Foreground, Shift));
        var initial = module.Read(runtime.GetSnapshot());
        Assert.Equal(Work, initial.Foreground);
        var working = Find(initial, Work);
        Assert.Equal(Origin, working.Activity.StartedAt);
        Assert.Equal(Shift, working.Activity.Context);
        await runtime.AdvanceToAsync(At(3));
        await Denied(client, Complete(Id(), Work));
        await runtime.AdvanceToAsync(At(4));
        await Applied(client, Complete(Id(), Work));
        var after = runtime.GetSnapshot();
        var view = module.Read(after);
        Assert.Null(view.Foreground);
        Assert.Equal(ActivityLifecycle.Completed, Find(view, Work).Activity.Lifecycle);
        Assert.Null(Assert.Single(view.Contexts).EndedAt);
        Assert.Equal(ActivityLifecycle.Ongoing, Find(view, Play).Activity.Lifecycle);
        Assert.Equal(8, after.FindOperation(working.Operation)!.Progress!.Amount);
        Assert.Equal(new ResourceAllocation(Find(view, Play).Operation, Speaker, new("slot", 1)),
            Assert.Single(after.GetAllocations(Find(view, Play).Operation)));
        Assert.Empty(after.GetAllocations(working.Operation));
        Assert.Equal(Work, initial.Foreground);
    }

    /// <summary>同一前景不能被两项持有，资源冲突及版本陈旧都不能改变原活动或泄漏事实。</summary>
    [Fact]
    public async Task CompetingStart_CannotLeakActivityOrDisturbCurrentFocus()
    {
        var module = Module();
        var observed = new List<string>();
        await using var runtime = Runtime(module, [fact => { observed.Add(fact.Topic); return ValueTask.CompletedTask; }]);
        var client = runtime.Bind(Owner);
        await Applied(client, Initialize(Id(), "office"));
        await Applied(client, OpenContext(Id(), Shift, "office", place: "office"));
        await Applied(client, Start(Id(), Work, "coding", ExecutionMode.Foreground, Shift));
        var before = runtime.GetSnapshot();
        var conflict = await client.ExecuteAsync(Start(Id(), Reply, "message", ExecutionMode.Foreground));
        Assert.Equal("plan_OverCapacity", conflict.Code);
        var stale = await client.ExecuteAsync(Start(Id(), Play, "player", ExecutionMode.Background, revision: before.Revision - 1));
        Assert.Equal("revision_mismatch", stale.Code);
        Assert.Same(before, runtime.GetSnapshot());
        var view = module.Read(runtime.GetSnapshot());
        Assert.Equal(Work, view.Foreground);
        Assert.Equal(Work, Assert.Single(view.Activities).Activity.Id);
        Assert.Null(before.FindOperation(new OperationId(Owner, Reply.Value)));
        await runtime.DisposeAsync();
        Assert.Equal(["life.context.opened", "life.activity.started"], observed);
    }

    /// <summary>情境到期切出边界，Linked 活动只能积算到期前的区间，其他设备正常运行。</summary>
    [Fact]
    public async Task ContextTimer_TerminatesOnlyAssociatedActivities_AtExactBoundary()
    {
        var module = Module();
        await using var runtime = Runtime(module);
        var client = runtime.Bind(Owner);
        await Applied(client, Initialize(Id(), "office"));
        await Applied(client, OpenContext(Id(), Shift, "shift", At(5), "office"));
        await Applied(client, Start(Id(), Work, "coding", ExecutionMode.Foreground, Shift));
        await Applied(client, Start(Id(), Play, "player", ExecutionMode.Background));
        await runtime.AdvanceToAsync(At(11));
        var state = runtime.GetSnapshot();
        var view = module.Read(state);
        Assert.Equal(At(5), Assert.Single(view.Contexts).EndedAt);
        var work = Find(view, Work);
        Assert.Equal(ActivityLifecycle.Abandoned, work.Activity.Lifecycle);
        Assert.Equal(At(5), state.FindOperation(work.Operation)!.EndedAt);
        Assert.Equal(TimeSpan.FromTicks(5), state.FindOperation(work.Operation)!.ActiveDuration);
        Assert.Equal(10, state.FindOperation(work.Operation)!.Progress!.Amount);
        Assert.Equal(TimeSpan.FromTicks(11), state.FindOperation(Find(view, Play).Operation)!.ActiveDuration);
        Assert.Null(view.Foreground);
        await Denied(client, Start(Id(), Reply, "coding", ExecutionMode.Foreground, Shift));
    }

    /// <summary>地点及情境缺失时不能开始；显式结束情境会取消其旧截止定时器。</summary>
    [Fact]
    public async Task ContextPolicy_RejectsWrongPlaceAndCancelsSupersededTimer()
    {
        var module = Module();
        await using var runtime = Runtime(module);
        var client = runtime.Bind(Owner);
        await Applied(client, Initialize(Id(), "office"));
        await Denied(client, Start(Id(), Work, "coding", ExecutionMode.Foreground));
        await Applied(client, OpenContext(Id(), Shift, "different", At(8), "elsewhere"));
        await Denied(client, Start(Id(), Work, "coding", ExecutionMode.Foreground, Shift));
        await runtime.AdvanceToAsync(At(1));
        await Applied(client, EndContext(Id(), Shift));
        await runtime.AdvanceToAsync(At(10));
        Assert.Equal(At(1), Assert.Single(module.Read(runtime.GetSnapshot()).Contexts).EndedAt);
    }

    private static LifeActivityModule Module(long? workTarget = null) => new(Owner, [
        new("coding", [new(ExecutionMode.Foreground, new ResourceDemandProfile(80, 40, 0, 20, 25, true), 2),
            new(ExecutionMode.Degraded, new ResourceDemandProfile(35, 20, 0, 10, 10, false), 1)],
            requiresContext: true, requiredPlace: "office", workUnit: "units", completionTarget: workTarget),
        new("player", [new(ExecutionMode.Background, new ResourceDemandProfile(0, 0, 0, 0, 0, false),
            physical: [new(Speaker, new("slot", 1))])]),
        new("message", [new(ExecutionMode.Foreground, new ResourceDemandProfile(55, 30, 0, 60, 25, true))])
    ], [new(Speaker, ResourceKind.Exclusive, new("slot", 1))]);

    private static RuntimeCoordinator Runtime(LifeActivityModule module, IEnumerable<Func<RuntimeFact, ValueTask>>? observers = null) =>
        new(Origin, module.Commands, new RuntimeBoundaryOptions(intervals: [module.Interval], observers: observers));

    private static Guid Id() => Guid.NewGuid();
    private static DateTimeOffset At(int ticks) => Origin.AddTicks(ticks);
    private static ActivityOperationLink Find(LifeActivityView view, ActivityId id) => Assert.Single(view.Activities, x => x.Activity.Id == id);
    private static async Task Applied(RuntimeClient client, RuntimeCommand command) =>
        Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(command)).Status);
    private static async Task Denied(RuntimeClient client, RuntimeCommand command) =>
        Assert.Equal(RuntimeCommandStatus.Rejected, (await client.ExecuteAsync(command)).Status);
}
