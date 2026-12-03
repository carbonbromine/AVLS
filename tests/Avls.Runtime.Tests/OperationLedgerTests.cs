// ============================================================================
// 模块分层：K2 运行时验收 (Avls.Runtime.Tests)
// 文件职责：用非人生设备验证通用任务、原子多资源计划与恢复边界。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Common;
using Avls.Kernel.Hosting;
using Avls.Kernel.Operations;

namespace Avls.Runtime.Tests;

/// <summary>通用设备运行场景与资源守恒反例。</summary>
public sealed class OperationLedgerTests
{
    private static readonly NamespaceId Plant = new("plant");
    private static readonly NamespaceId Operator = new("operator");
    private static readonly OperationId A = new(Plant, "scan");
    private static readonly OperationId B = new(Plant, "relay");
    private static readonly ResourceId Bay = new(Plant, "station", "bay");
    private static readonly ResourceId Bus = new(Plant, "station", "bus");
    private static readonly DateTimeOffset T0 = DateTimeOffset.UnixEpoch;

    /// <summary>两个设备并行，暂停一个后显式保留及释放不同资源，恢复原任务并正常完成。</summary>
    [Fact]
    public async Task DevicePipeline_AgreesOnParallelPauseResumeAndSeparateDurations()
    {
        await using var runtime = new RuntimeCoordinator(T0, [
            Plan("initialize", new(resources: [BayOne(), BusCapacity(10)],
                starts: [new(A, ProgressUnit: "packets", CompletionTarget: 8), new(B)],
                allocations: [Hold(A, Bay, 1), Hold(A, Bus, 3), Hold(B, Bus, 5)])),
            Plan("implicit-retention", new(changes: [new(A, OperationTransition.Pause, "station check")])),
            Plan("pause", new(changes: [new(A, OperationTransition.Pause, "station check")],
                work: [new(A, "packets", 3)], allocations: [Hold(A, Bay, 0), Hold(A, Bus, 2)])),
            Plan("paused-work", new(work: [new(A, "packets", 1)])),
            Plan("paused-increase", new(allocations: [Hold(A, Bus, 3)])),
            Plan("paused-complete", new(changes: [new(A, OperationTransition.Complete, "not running", true)])),
            Plan("resume", new(changes: [new(A, OperationTransition.Resume, "station ready")],
                allocations: [Hold(A, Bay, 1)])),
            Plan("premature", new(changes: [new(A, OperationTransition.Complete, "not reached", true)])),
            Plan("complete", new(changes: [new(A, OperationTransition.Complete, "target confirmed", true)],
                work: [new(A, "packets", 5)])),
            Plan("resurrect", new(changes: [new(A, OperationTransition.Resume, "closed id")])),
            Plan("reuse-id", new(starts: [new(A)]))
        ]);
        var client = runtime.Bind(Plant);
        await Accepted(client, "initialize");
        await runtime.AdvanceToAsync(At(4));
        var bothRunning = runtime.GetSnapshot();
        await Rejected(client, "implicit-retention", OperationPlanCode.MissingPauseDisposition);
        Assert.Same(bothRunning, runtime.GetSnapshot());
        await Accepted(client, "pause");
        var paused = runtime.GetSnapshot();
        Assert.Equal(OperationStatus.Paused, paused.FindOperation(A)!.Status);
        Assert.Equal(new ResourceAllocation(A, Bus, Quantity(2)), Assert.Single(paused.GetAllocations(A)));
        await Rejected(client, "paused-work", OperationPlanCode.IllegalState);
        await Rejected(client, "paused-increase", OperationPlanCode.IllegalState);
        await Rejected(client, "paused-complete", OperationPlanCode.IllegalState);
        await runtime.AdvanceToAsync(At(10));
        var advanced = runtime.GetSnapshot();
        Assert.Equal(TimeSpan.FromSeconds(4), advanced.FindOperation(A)!.ActiveDuration);
        Assert.Equal(TimeSpan.FromSeconds(10), advanced.GetWallDuration(A));
        Assert.Equal(TimeSpan.FromSeconds(10), advanced.FindOperation(B)!.ActiveDuration);
        Assert.Equal(3, advanced.FindOperation(A)!.Progress!.Amount);
        await Accepted(client, "resume");
        await runtime.AdvanceToAsync(At(14));
        await Rejected(client, "premature", OperationPlanCode.InvalidProgress);
        var complete = Command("complete");
        Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(complete)).Status);
        var end = runtime.GetSnapshot();
        var task = end.FindOperation(A)!;
        Assert.Equal(OperationStatus.Completed, task.Status);
        Assert.Equal(T0, task.StartedAt);
        Assert.Equal(At(14), task.EndedAt);
        Assert.Equal(TimeSpan.FromSeconds(8), task.ActiveDuration);
        Assert.Equal(TimeSpan.FromSeconds(14), end.GetWallDuration(A));
        Assert.Equal(8, task.Progress!.Amount);
        Assert.Equal(complete.Id, task.CausationId);
        Assert.Empty(end.GetAllocations(A));
        Assert.Equal(new ResourceAllocation(B, Bus, Quantity(5)), Assert.Single(end.GetAllocations(B)));
        Assert.Equal(OperationStatus.Paused, paused.FindOperation(A)!.Status);
        await Rejected(client, "resurrect", OperationPlanCode.IllegalState);
        await Rejected(client, "reuse-id", OperationPlanCode.Duplicate);
    }

    /// <summary>多资源失败不能留下另一项分配、领域写入、事实或半启动，即使处理器误报接受。</summary>
    [Fact]
    public async Task Plan_ConflictAfterSeveralStagedWrites_AbortsWholeBoundary()
    {
        var delivered = new List<RuntimeFact>();
        OperationPlanResult failure = default;
        var options = new RuntimeBoundaryOptions(observers: [fact => { delivered.Add(fact); return ValueTask.CompletedTask; }]);
        await using var runtime = new RuntimeCoordinator(T0, [
            Plan("initialize", new(resources: [BayOne(), BusCapacity(10)], starts: [new(A)],
                allocations: [Hold(A, Bay, 1)])),
            new(Plant, "conflict", (tx, _) =>
            {
                tx.SetState("intent", JsonSerializer.SerializeToElement("do-not-commit"));
                tx.PublishFact("plant.staged");
                failure = tx.ApplyPlan(new OperationPlan(starts: [new(B)],
                    allocations: [Hold(B, Bus, 2), Hold(B, Bay, 1)]));
                return true;
            })
        ], options);
        var client = runtime.Bind(Plant);
        await Accepted(client, "initialize");
        var before = runtime.GetSnapshot();
        await Rejected(client, "conflict", OperationPlanCode.OverCapacity);
        Assert.Equal(OperationPlanCode.OverCapacity, failure.Code);
        Assert.Equal(Bay, failure.Resource);
        Assert.Same(before, runtime.GetSnapshot());
        Assert.Equal(OperationStatus.Running, before.FindOperation(A)!.Status);
        Assert.Null(before.FindOperation(B));
        Assert.False(before.TryReadState(Plant, "intent", out _));
        Assert.Equal(new ResourceAllocation(A, Bay, Quantity(1)), Assert.Single(before.GetAllocations(A)));
        await runtime.DisposeAsync();
        Assert.Empty(delivered);
    }

    /// <summary>满额 long 加一不得绕过容量检查；降容必须与合法重分配同事务完成。</summary>
    [Fact]
    public async Task Ledger_RejectsOverflowAndIllegalShrink_AcceptsCombinedFinalState()
    {
        await using var runtime = new RuntimeCoordinator(T0, [
            Plan("initialize", new(resources: [BusCapacity(long.MaxValue)], starts: [new(A)],
                allocations: [Hold(A, Bus, long.MaxValue)])),
            Plan("overflow", new(starts: [new(B)], allocations: [Hold(B, Bus, 1)])),
            Plan("capacity-only", new(capacities: [new(Bus, Quantity(4))])),
            Plan("negative", new(allocations: [Hold(A, Bus, -1)])),
            Plan("wrong-unit", new(capacities: [new(Bus, new ResourceQuantity("wrong-unit", 4))])),
            Plan("rebalance", new(capacities: [new(Bus, Quantity(4))], starts: [new(B)],
                allocations: [Hold(A, Bus, 1), Hold(B, Bus, 3)]))
        ]);
        var client = runtime.Bind(Plant);
        await Accepted(client, "initialize");
        var full = runtime.GetSnapshot();
        await Rejected(client, "overflow", OperationPlanCode.OverCapacity);
        await Rejected(client, "capacity-only", OperationPlanCode.OverCapacity);
        await Rejected(client, "negative", OperationPlanCode.InvalidInput);
        await Rejected(client, "wrong-unit", OperationPlanCode.UnitMismatch);
        Assert.Same(full, runtime.GetSnapshot());
        Assert.Null(full.FindOperation(B));
        await Accepted(client, "rebalance");
        var smaller = runtime.GetSnapshot();
        Assert.Equal(4, smaller.FindResource(Bus)!.Capacity.Ticks);
        Assert.Equal(100, smaller.FindResource(Bus)!.TicksPerUnit);
        Assert.Equal(1, Assert.Single(smaller.GetAllocations(A)).Amount.Ticks);
        Assert.Equal(3, Assert.Single(smaller.GetAllocations(B)).Amount.Ticks);
    }

    /// <summary>Pending 不持有资源，不累计时长；过期边界稳定取消，另一个等待任务可合法启动。</summary>
    [Fact]
    public async Task Pending_WaitIsExplicit_DoesNotAllocate_ExpiresOrActivates()
    {
        var touched = new List<DateTimeOffset>();
        var options = new RuntimeBoundaryOptions(intervals: [new(Plant, (_, interval) => { touched.Add(interval.End); return true; })]);
        await using var runtime = new RuntimeCoordinator(T0, [
            Plan("initialize", new(resources: [BusCapacity(10)],
                starts: [new(A, Wait: new("line busy", "check", At(3))), new(B, Wait: new("switch", "check", At(7)))])),
            Plan("reserve-before-start", new(allocations: [Hold(A, Bus, 1)])),
            Plan("activate-b", new(changes: [new(B, OperationTransition.Activate, "line ready")],
                allocations: [Hold(B, Bus, 1)])),
            Plan("activate-a", new(changes: [new(A, OperationTransition.Activate, "late signal")]))
        ], options);
        var client = runtime.Bind(Plant);
        await Accepted(client, "initialize");
        await Rejected(client, "reserve-before-start", OperationPlanCode.IllegalState);
        Assert.Equal(OperationStatus.Pending, runtime.GetSnapshot().FindOperation(A)!.Status);
        await runtime.AdvanceToAsync(At(1));
        Assert.Equal(TimeSpan.Zero, runtime.GetSnapshot().FindOperation(A)!.ActiveDuration);
        await Accepted(client, "activate-b");
        await runtime.AdvanceToAsync(At(5));
        var state = runtime.GetSnapshot();
        Assert.Equal([At(1), At(3), At(5)], touched);
        var expired = state.FindOperation(A)!;
        Assert.Equal(OperationStatus.Cancelled, expired.Status);
        Assert.Null(expired.StartedAt);
        Assert.Null(expired.Wait);
        Assert.Equal("wait_expired", expired.LastReason);
        Assert.Equal(At(3), expired.EndedAt);
        Assert.Equal(TimeSpan.Zero, state.GetWallDuration(A));
        Assert.Equal(TimeSpan.FromSeconds(4), state.FindOperation(B)!.ActiveDuration);
        Assert.Equal(At(1), state.FindOperation(B)!.StartedAt);
        await Rejected(client, "activate-a", OperationPlanCode.IllegalState);
    }

    /// <summary>Default、未知资源及任务、重复变更和不可暂停任务受到不同拒绝约束。</summary>
    [Fact]
    public async Task Ledger_RejectsInvalidIdsUnknownReferencesAndNonPausableTask()
    {
        await using var runtime = new RuntimeCoordinator(T0, [
            Plan("initialize", new(resources: [BayOne()], starts: [new(A, CanPause: false)], allocations: [Hold(A, Bay, 1)])),
            Plan("invalid", new(starts: [new(default)])),
            Plan("unknown-resource", new(allocations: [Hold(A, Bus, 0)])),
            Plan("unknown-op", new(allocations: [Hold(B, Bay, 0)])),
            Plan("invalid-exclusive", new(capacities: [new(Bay, Quantity(2))])),
            Plan("unconfirmed", new(changes: [new(A, OperationTransition.Complete, "no proof")])),
            Plan("cannot-pause", new(changes: [new(A, OperationTransition.Pause, "invalid")], allocations: [Hold(A, Bay, 0)])),
            Plan("duplicate", new(allocations: [Hold(A, Bay, 0), Hold(A, Bay, 1)])),
            Plan("fail", new(changes: [new(A, OperationTransition.Fail, "device fault")]))
        ]);
        var client = runtime.Bind(Plant);
        await Accepted(client, "initialize");
        await Rejected(client, "invalid", OperationPlanCode.InvalidInput);
        await Rejected(client, "unknown-resource", OperationPlanCode.MissingResource);
        await Rejected(client, "unknown-op", OperationPlanCode.MissingOperation);
        await Rejected(client, "invalid-exclusive", OperationPlanCode.InvalidInput);
        await Rejected(client, "unconfirmed", OperationPlanCode.InvalidProgress);
        await Rejected(client, "cannot-pause", OperationPlanCode.IllegalState);
        await Rejected(client, "duplicate", OperationPlanCode.Duplicate);
        await Accepted(client, "fail");
        Assert.Equal(OperationStatus.Faulted, runtime.GetSnapshot().FindOperation(A)!.Status);
        Assert.Empty(runtime.GetSnapshot().GetAllocations(A));
    }

    /// <summary>跨所有者授权只作用于已注册任务和资源，不改变调用者身份，也不允许替别人创建任务。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Plan_RequiresExplicitHostGrant_ForCrossOwnerChanges(bool granted)
    {
        var options = new RuntimeBoundaryOptions(planGrants: granted ? [new(Operator, Plant)] : []);
        await using var runtime = new RuntimeCoordinator(T0, [
            Plan("initialize", new(resources: [BayOne(), BusCapacity(8)], starts: [new(A)],
                allocations: [Hold(A, Bay, 1), Hold(A, Bus, 8)])),
            new(Operator, "resize", (tx, _) =>
            {
                tx.SetState("action", JsonSerializer.SerializeToElement("authority probe"));
                return tx.ApplyPlan(new OperationPlan(capacities: [new(Bus, Quantity(2))],
                    allocations: [Hold(A, Bus, 2)])).IsApplied;
            }),
            new(Operator, "foreign-start", (tx, _) => tx.ApplyPlan(new OperationPlan(starts: [new(B)])).IsApplied)
        ], options);
        await Accepted(runtime.Bind(Plant), "initialize");
        var client = runtime.Bind(Operator);
        if (granted) await Accepted(client, "resize");
        else await Rejected(client, "resize", OperationPlanCode.Unauthorized);
        await Rejected(client, "foreign-start", OperationPlanCode.Unauthorized);
        var current = runtime.GetSnapshot();
        Assert.Equal(granted ? 2 : 8, current.FindResource(Bus)!.Capacity.Ticks);
        Assert.Null(current.FindOperation(B));
        Assert.Equal(granted, current.TryReadState(Operator, "action", out _));
        Assert.False(current.TryReadState(Plant, "action", out _));
    }

    /// <summary>任务和资源计划合法后发生异常或取消，仍不能泄漏任何暂存状态或事实。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WholeBoundary_RollsBackLegallyStagedLedgerAfterLaterFailure(bool cancelInstead)
    {
        using var cancellation = new CancellationTokenSource();
        var delivered = new List<RuntimeFact>();
        var options = new RuntimeBoundaryOptions(observers: [fact => { delivered.Add(fact); return ValueTask.CompletedTask; }]);
        var staged = false;
        await using var runtime = new RuntimeCoordinator(T0, [
            new(Plant, "try", (tx, _) =>
            {
                staged = tx.ApplyPlan(new OperationPlan(resources: [BayOne()], starts: [new(A)],
                    allocations: [Hold(A, Bay, 1)])).IsApplied;
                tx.SetState("operator", JsonSerializer.SerializeToElement("probe"));
                tx.PublishFact("plant.do-not-see");
                if (!cancelInstead) throw new InvalidOperationException("after allocation plan");
                cancellation.Cancel();
                return true;
            })
        ], options);
        var before = runtime.GetSnapshot();
        var client = runtime.Bind(Plant);
        if (cancelInstead)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ExecuteAsync(Command("try"), cancellation.Token).AsTask());
        else
            Assert.Equal(RuntimeCommandStatus.Fault, (await client.ExecuteAsync(Command("try"))).Status);
        Assert.True(staged);
        Assert.Same(before, runtime.GetSnapshot());
        Assert.Null(before.FindOperation(A));
        Assert.Null(before.FindResource(Bay));
        Assert.Empty(before.GetAllocations(A));
        Assert.False(before.TryReadState(Plant, "operator", out _));
        await runtime.DisposeAsync();
        Assert.Empty(delivered);
    }

    /// <summary>恢复冲突不会偷偷抢占；明确暂停另一任务、释放和接入可在同一计划成功。</summary>
    [Fact]
    public async Task DeviceHandover_ResumeRevalidatesCapacityWithoutImplicitPreemption()
    {
        await using var runtime = new RuntimeCoordinator(T0, [
            Plan("initialize", new(resources: [BayOne()], starts: [new(A)], allocations: [Hold(A, Bay, 1)])),
            Plan("switch", new(starts: [new(B)], changes: [new(A, OperationTransition.Pause, "handover")],
                allocations: [Hold(A, Bay, 0), Hold(B, Bay, 1)])),
            Plan("resume-too-early", new(changes: [new(A, OperationTransition.Resume, "try resume")],
                allocations: [Hold(A, Bay, 1)])),
            Plan("handover-back", new(changes: [new(B, OperationTransition.Pause, "yield"), new(A, OperationTransition.Resume, "resume")],
                allocations: [Hold(B, Bay, 0), Hold(A, Bay, 1)]))
        ]);
        var client = runtime.Bind(Plant);
        await Accepted(client, "initialize");
        await Accepted(client, "switch");
        var before = runtime.GetSnapshot();
        await Rejected(client, "resume-too-early", OperationPlanCode.OverCapacity);
        Assert.Same(before, runtime.GetSnapshot());
        Assert.Equal(OperationStatus.Paused, before.FindOperation(A)!.Status);
        Assert.Equal(OperationStatus.Running, before.FindOperation(B)!.Status);
        await Accepted(client, "handover-back");
        var after = runtime.GetSnapshot();
        Assert.Equal(OperationStatus.Running, after.FindOperation(A)!.Status);
        Assert.Equal(OperationStatus.Paused, after.FindOperation(B)!.Status);
        Assert.Equal(A, Assert.Single(after.GetAllocations(A)).Operation);
        Assert.Empty(after.GetAllocations(B));
    }

    /// <summary>完成需要合法工作量及显式确认；工作量不是时间且不得整数绕回。</summary>
    [Fact]
    public async Task Progress_RejectsIncorrectUnitAndOverflow_WhileTimeStaysIndependent()
    {
        await using var runtime = new RuntimeCoordinator(T0, [
            Plan("initialize", new(starts: [new(A, ProgressUnit: "packets")])),
            Plan("wrong-unit", new(work: [new(A, "bytes", 1)])),
            Plan("fill", new(work: [new(A, "packets", long.MaxValue)])),
            Plan("overflow", new(work: [new(A, "packets", 1)]))
        ]);
        var client = runtime.Bind(Plant);
        await Accepted(client, "initialize");
        await Rejected(client, "wrong-unit", OperationPlanCode.UnitMismatch);
        await Accepted(client, "fill");
        var full = runtime.GetSnapshot();
        await Rejected(client, "overflow", OperationPlanCode.InvalidProgress);
        Assert.Same(full, runtime.GetSnapshot());
        Assert.Equal(TimeSpan.Zero, full.FindOperation(A)!.ActiveDuration);
        Assert.Equal(long.MaxValue, full.FindOperation(A)!.Progress!.Amount);
    }

    private static RuntimeCommandRegistration Plan(string name, OperationPlan plan) =>
        new(Plant, name, (tx, _) => tx.ApplyPlan(plan).IsApplied);

    private static RuntimeCommand Command(string name) => new(Guid.NewGuid(), name);

    private static async Task Accepted(RuntimeClient client, string name) =>
        Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(Command(name))).Status);

    private static async Task Rejected(RuntimeClient client, string name, OperationPlanCode code)
    {
        var result = await client.ExecuteAsync(Command(name));
        Assert.Equal(RuntimeCommandStatus.Rejected, result.Status);
        Assert.Equal("plan_" + code, result.Code);
    }

    private static DateTimeOffset At(long seconds) => T0.AddSeconds(seconds);
    private static ResourceQuantity Quantity(long ticks) => new("units", ticks);
    private static ResourceRegistration BayOne() => new(Bay, ResourceKind.Exclusive, Quantity(1));
    private static ResourceRegistration BusCapacity(long capacity) => new(Bus, ResourceKind.Continuous, Quantity(capacity), 100);
    private static ResourceAllocationChange Hold(OperationId id, ResourceId resource, long ticks) => new(id, resource, Quantity(ticks));
}
