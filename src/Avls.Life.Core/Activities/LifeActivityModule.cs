// ============================================================================
// 模块分层：A1 - 活动、情境与任务协调 (Avls.Life.Core.Activities)
// 文件职责：只在现有单写权威内更新 Life Core 域状态和任务资源；宿主负责装配。
// ============================================================================

using System.Collections.Immutable;
using System.Text.Json;
using Avls.Kernel.Common;
using Avls.Kernel.Hosting;
using Avls.Kernel.Operations;
using Avls.Life.Core.Common;
using Avls.Life.Core.Intentions;
using static Avls.Life.Core.Activities.LifeActivityCommands;

namespace Avls.Life.Core.Activities;

/// <summary>Life Core 的显式活动与情境模块。无 CLR 特权、不启动任何后台或模型服务。</summary>
public sealed partial class LifeActivityModule
{
    private const string Scope = "subject";
    private const string SceneKey = "a1.scene";
    private const string AttentionUnit = "attention-tick";
    private const string FocusUnit = "focus-slot";
    private readonly ImmutableDictionary<string, ActivityDefinition> _definitions;
    private readonly ImmutableArray<ResourceRegistration> _resources;
    private readonly ResourceId[] _dimensions;

    /// <summary>只供宿主绑定可信命令入口的模块标识。</summary>
    public NamespaceId Owner { get; }
    /// <summary>唯一前景资源；活动视图从真实分配导出焦点。</summary>
    public ResourceId ForegroundResource { get; }
    /// <summary>宿主应装配的固定领域命令。</summary>
    public ImmutableArray<RuntimeCommandRegistration> Commands { get; }
    /// <summary>宿主应装配的领域逻辑区间推进；不驱动实际时钟。</summary>
    public RuntimeIntervalRegistration Interval { get; }

    /// <summary>构造一个无需新增内核机制的 Life Core 模块。</summary>
    /// <param name="owner">有效的、仅用于这个领域实例的命名空间。</param>
    /// <param name="definitions">唯一键的模式定义，装配后不可变。</param>
    /// <param name="physicalResources">预登记的额外物理资源（归此模块），不能覆盖保留维度。</param>
    /// <exception cref="ArgumentException">命名空间、注册项或物理需求无效。</exception>
    /// <exception cref="ArgumentNullException">没有提供定义集合。</exception>
    public LifeActivityModule(NamespaceId owner, IEnumerable<ActivityDefinition> definitions,
        IEnumerable<ResourceRegistration>? physicalResources = null)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        Owner = owner;
        ForegroundResource = new(owner, Scope, "foreground");
        _dimensions = [new(owner, Scope, "executive"), new(owner, Scope, "visual"), new(owner, Scope, "auditory"),
            new(owner, Scope, "verbal"), new(owner, Scope, "motor")];
        _definitions = definitions.ToImmutableDictionary(x => x.Key, StringComparer.Ordinal);
        var physical = physicalResources?.ToImmutableDictionary(x => x.Id) ?? ImmutableDictionary<ResourceId, ResourceRegistration>.Empty;
        if (physical.Keys.Any(x => !x.IsValid || x.Owner != owner || x == ForegroundResource || _dimensions.Contains(x)) ||
            _definitions.Values.SelectMany(x => x.Modes).SelectMany(x => x.Physical)
                .Any(x => !physical.TryGetValue(x.Id, out var resource) || x.Amount.Unit != resource.Capacity.Unit))
            throw new ArgumentException("物理需求须在装配时登记且不得覆盖领域基本维度。", nameof(physicalResources));
        _resources = [new(ForegroundResource, ResourceKind.Exclusive, new(FocusUnit, 1)),
            .. _dimensions.Select(x => new ResourceRegistration(x, ResourceKind.Discrete, new(AttentionUnit, 100))),
            .. physical.Values.OrderBy(x => x.Id)];
        Commands = [new(owner, InitializeName, Initialize), new(owner, OpenContextName, OpenContext),
            new(owner, EndContextName, EndContext), new(owner, StartName, Start), new(owner, CompleteName, Complete),
            new(owner, SwitchName, Switch), new(owner, ResumeName, Resume), new(owner, MoveName, Move),
            new(owner, InvalidateName, Invalidate), new(owner, WithdrawResumeName, WithdrawResume),
            new(owner, ExpireResumeName, ExpireResume), new(owner, CapacityName, ChangeCapacity),
            new(owner, AbandonName, Abandon), new(owner, StartPendingName, StartPending),
            new(owner, ActivatePendingName, ActivatePending), new(owner, CancelPendingName, CancelPending),
            new(owner, ExpirePendingName, ExpirePending)];
        Interval = new(owner, Advance);
    }

    /// <summary>由同一已提交运行时版本重建只读领域视图，不使用事件历史推算资源。</summary>
    /// <param name="snapshot">由待查询模块所在运行时获取的快照。</param>
    /// <returns>领域视图；未初始化时各集合为空。</returns>
    public LifeActivityView Read(RuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var scene = snapshot.TryReadState(Owner, SceneKey, out var root) ? Deserialize<Scene>(root!.Value) : Scene.Empty;
        var links = scene.Activities.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => new ActivityOperationLink(
            x.ToState(), Operation(x.Key))).ToImmutableArray();
        var focused = links.SingleOrDefault(link => snapshot.GetAllocations(link.Operation)
            .Any(x => x.Resource == ForegroundResource && x.Amount.Ticks == 1));
        return new(snapshot.Revision, snapshot.Now, scene.Place,
            [.. scene.Contexts.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.ToState())], links,
            [.. scene.Recoveries.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.ToState())], focused?.Activity.Id);
    }

    private bool Initialize(RuntimeTransaction tx, RuntimeCommand command)
    {
        if (Load(tx).Place is not null) return false;
        var place = ActivityDefinition.RequireLocalKey(Input<KeyInput>(command).Key, "place");
        if (!tx.ApplyPlan(new OperationPlan(resources: _resources)).IsApplied) return false;
        Store(tx, Scene.Empty with { Place = place });
        return true;
    }

    private bool OpenContext(RuntimeTransaction tx, RuntimeCommand command)
    {
        var scene = Load(tx);
        var input = Input<ContextInput>(command);
        var key = ActivityDefinition.RequireLocalKey(input.Key, "context");
        if (scene.Place is null || scene.Contexts.Any(x => x.Key == key) || input.Due <= tx.Now) return false;
        var context = new ContextRow(key, ActivityDefinition.RequireLocalKey(input.Kind, "kind"), tx.Now,
            input.Due?.ToUniversalTime(), null,
            input.Place is null ? null : ActivityDefinition.RequireLocalKey(input.Place, "place"));
        if (context.Due is { } due && !tx.TryScheduleTimer(ContextTimer(key), due, EndContextName,
                JsonSerializer.SerializeToElement(new KeyInput(key)))) return false;
        Store(tx, scene with { Contexts = scene.Contexts.Add(context) });
        Fact(tx, "context.opened", key);
        return true;
    }

    private bool EndContext(RuntimeTransaction tx, RuntimeCommand command)
    {
        var scene = Load(tx);
        var key = Input<KeyInput>(command).Key;
        var context = scene.Contexts.SingleOrDefault(x => x.Key == key);
        if (context is null || context.Ended is not null || tx.Now <= context.Start) return false;
        var affected = scene.Activities.Where(x => x.Context == key && x.Lifecycle is ActivityLifecycle.Ongoing or ActivityLifecycle.Created)
            .OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
        var cancels = affected
            .Where(x => tx.FindOperation(Operation(x.Key))?.Status is OperationStatus.Pending or OperationStatus.Running or OperationStatus.Paused)
            .Select(x => new OperationChange(Operation(x.Key), OperationTransition.Cancel, "context-ended")).ToArray();
        if (cancels.Length > 0 && !tx.ApplyPlan(new OperationPlan(changes: cancels)).IsApplied)
            return false;
        tx.CancelTimer(ContextTimer(key));
        foreach (var item in affected)
        {
            tx.CancelTimer(PendingTimer(item.Key));
            scene = Replace(scene, item with { Lifecycle = ActivityLifecycle.Abandoned, Mode = null });
            Fact(tx, "activity.ended-with-context", item.Key);
        }
        foreach (var recovery in scene.Recoveries.Where(x => x.Context == key))
            tx.CancelTimer(RecoveryTimer(recovery.Key));
        var closing = context with { Ended = tx.Now };
        Store(tx, scene with { Contexts = scene.Contexts.SetItem(scene.Contexts.IndexOf(context), closing),
            Recoveries = scene.Recoveries.RemoveAll(x => x.Context == key) });
        Fact(tx, "context.ended", key);
        return true;
    }

    private bool Start(RuntimeTransaction tx, RuntimeCommand command)
    {
        var scene = Load(tx);
        var input = Input<StartInput>(command);
        if (!ResolveStart(scene, input, tx.Now, out var definition, out var requested)) return false;
        var row = new ActivityRow(input.Key, definition.Key, input.Context, ActivityLifecycle.Ongoing, requested.Mode, tx.Now);
        var id = Operation(row.Key);
        if (!tx.ApplyPlan(new OperationPlan(starts: [NewOperation(row, definition)],
            allocations: Allocation(id, requested))).IsApplied) return false;
        Store(tx, scene with { Activities = scene.Activities.Add(row) });
        Fact(tx, "activity.started", row.Key);
        return true;
    }

    private bool Complete(RuntimeTransaction tx, RuntimeCommand command)
    {
        var scene = Load(tx);
        var key = Input<KeyInput>(command).Key;
        var row = scene.Activities.SingleOrDefault(x => x.Key == key);
        if (row is null || row.Lifecycle != ActivityLifecycle.Ongoing || row.Mode == ExecutionMode.Paused) return false;
        if (!tx.ApplyPlan(new OperationPlan(changes:
                [new(Operation(key), OperationTransition.Complete, "completed", CompletionConfirmed: true)])).IsApplied)
            return false;
        Store(tx, Replace(scene, row with { Lifecycle = ActivityLifecycle.Completed, Mode = null }));
        Fact(tx, "activity.completed", key);
        return true;
    }

    private bool Advance(RuntimeTransaction tx, RuntimeInterval interval)
    {
        // 模式和账本均来自 t0，绝不用 t1 转换或已暂存的新分配倒推已过区间。
        var snapshot = tx.BaseSnapshot;
        var scene = snapshot.TryReadState(Owner, SceneKey, out var state) ? Deserialize<Scene>(state!.Value) : Scene.Empty;
        var work = new List<OperationWork>();
        foreach (var row in scene.Activities)
        {
            if (row.Lifecycle != ActivityLifecycle.Ongoing || row.Mode is null or ExecutionMode.Paused) continue;
            var definition = _definitions[row.Definition];
            var mode = definition.Modes.Single(x => x.Mode == row.Mode);
            if (mode.WorkPerTick == 0) continue;
            var id = Operation(row.Key);
            var operation = snapshot.FindOperation(id);
            if (operation is not { Status: OperationStatus.Running, Progress: { } progress }) continue;
            var allocations = snapshot.GetAllocations(id);
            if (!Allocation(id, mode).All(change => allocations.Any(x => x.Resource == change.Resource &&
                    x.Amount.Unit == change.Amount.Unit && x.Amount.Ticks >= change.Amount.Ticks))) continue;
            var elapsed = interval.Duration.Ticks;
            // 达标并不隐式结束任务；阈值后的时长独立累计，度量在已登记阈值处饱和。
            var delta = progress.Target is { } target && elapsed > (target - progress.Amount) / mode.WorkPerTick
                ? target - progress.Amount : checked(elapsed * mode.WorkPerTick);
            if (delta > 0) work.Add(new(id, progress.Unit, delta));
        }
        return work.Count == 0 || tx.ApplyPlan(new OperationPlan(work: work)).IsApplied;
    }

    private bool ResolveStart(Scene scene, StartInput input, DateTimeOffset now, out ActivityDefinition definition,
        out ActivityModeDefinition mode)
    {
        ActivityDefinition.RequireLocalKey(input.Key, "activity");
        mode = null!;
        definition = null!;
        if (scene.Place is null || scene.Activities.Any(x => x.Key == input.Key) ||
            !_definitions.TryGetValue(input.Definition, out var found) || !CanRun(scene, found, input.Context, now) ||
            found.Modes.SingleOrDefault(x => x.Mode == input.Mode) is not { } requested) return false;
        definition = found;
        mode = requested;
        return true;
    }

    private static bool CanRun(Scene scene, ActivityDefinition definition, string? contextKey, DateTimeOffset now)
    {
        if (definition.RequiredPlace is { } required && required != scene.Place) return false;
        if (contextKey is null) return !definition.RequiresContext;
        var context = scene.Contexts.SingleOrDefault(x => x.Key == contextKey);
        return context is { Ended: null } && (context.Due is null || context.Due > now) &&
            (context.Place is null || context.Place == scene.Place);
    }

    private ImmutableArray<ResourceAllocationChange> Allocation(OperationId id, ActivityModeDefinition mode)
    {
        var output = ImmutableArray.CreateBuilder<ResourceAllocationChange>();
        var d = mode.Demand;
        int[] amounts = [d.Executive, d.Visual, d.Auditory, d.Verbal, d.Motor];
        for (var i = 0; i < amounts.Length; i++)
            if (amounts[i] > 0) output.Add(new(id, _dimensions[i], new(AttentionUnit, amounts[i])));
        if (d.RequiresForeground) output.Add(new(id, ForegroundResource, new(FocusUnit, 1)));
        output.AddRange(mode.Physical.Select(x => new ResourceAllocationChange(id, x.Id, x.Amount)));
        return output.ToImmutable();
    }

    private OperationId Operation(string key) => new(Owner, key);
    private OperationStart NewOperation(ActivityRow row, ActivityDefinition definition) =>
        new(Operation(row.Key), definition.CanPause, ProgressUnit: definition.WorkUnit, CompletionTarget: definition.CompletionTarget);
    private static string ContextTimer(string key) => "context-end:" + key;
    private static T Input<T>(RuntimeCommand command) where T : class =>
        Deserialize<T>(command.Payload ?? throw new ArgumentException("缺少活动命令载荷。"));
    private static T Deserialize<T>(JsonElement value) where T : class =>
        value.Deserialize<T>() ?? throw new ArgumentException("活动模块数据无法反序列化。");
    private static Scene Load(RuntimeTransaction tx) => tx.ReadState(SceneKey) is { } value ? Deserialize<Scene>(value.Value) : Scene.Empty;
    private static void Store(RuntimeTransaction tx, Scene scene) => tx.SetState(SceneKey, JsonSerializer.SerializeToElement(scene));
    private static void Fact(RuntimeTransaction tx, string suffix, string key) =>
        tx.PublishFact(tx.Owner.Value + "." + suffix, payload: JsonSerializer.SerializeToElement(new { key }));
    private static Scene Replace(Scene scene, ActivityRow row) => scene with
    {
        Activities = scene.Activities.SetItem(scene.Activities.IndexOf(scene.Activities.Single(x => x.Key == row.Key)), row)
    };

    private sealed record Scene(string? Place, ImmutableArray<ContextRow> Contexts,
        ImmutableArray<ActivityRow> Activities, ImmutableArray<RecoveryRow> Recoveries)
    {
        internal static Scene Empty { get; } = new(null, [], [], []);
    }

    private sealed record ContextRow(string Key, string Kind, DateTimeOffset Start, DateTimeOffset? Due,
        DateTimeOffset? Ended, string? Place)
    {
        internal ContextState ToState() => new(new ContextId(Key), Kind, Start, Due, Ended, Place);
    }

    private sealed record ActivityRow(string Key, string Definition, string? Context, ActivityLifecycle Lifecycle,
        ExecutionMode? Mode, DateTimeOffset? Started)
    {
        internal ActivityState ToState() => new(new ActivityId(Key), Definition, Lifecycle, Mode,
            Context is { } context ? new ContextId(context) : null, Started, Key);
    }

    private sealed record RecoveryRow(string Key, ResumePolicy Policy, string? Trigger, DateTimeOffset Suspended,
        DateTimeOffset? Expiry, string? Context)
    {
        internal ResumeIntention ToState() => new(new ActivityId(Key), Policy, Suspended,
            Trigger is { } trigger ? new IntentionId(trigger) : null, Expiry,
            Context is { } context ? new ContextId(context) : null, Key);
    }
}