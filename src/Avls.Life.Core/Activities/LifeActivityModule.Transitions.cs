// ============================================================================
// 模块分层：A1 - 生活活动分配与恢复 (Avls.Life.Core.Activities)
// 文件职责：用已提交政策输入和账本计算可行模式，再一次性提交全部状态变化。
// ============================================================================

using System.Collections.Immutable;
using System.Text.Json;
using Avls.Kernel.Hosting;
using Avls.Kernel.Operations;
using Avls.Life.Core.Intentions;
using static Avls.Life.Core.Activities.LifeActivityCommands;

namespace Avls.Life.Core.Activities;

public sealed partial class LifeActivityModule
{
    private bool Switch(RuntimeTransaction tx, RuntimeCommand command)
    {
        var scene = Load(tx);
        var input = Input<SwitchInput>(command);
        if (!Enum.IsDefined(input.Displacement) || !Enum.IsDefined(input.Recovery) ||
            !ResolveStart(scene, input.Next, tx.Now, out var definition, out var requested)) return false;
        var previous = input.Previous is { } priorKey ? scene.Activities.SingleOrDefault(x => x.Key == priorKey) : null;
        if (input.Displacement == ActivityDisplacement.Coexist)
        {
            if (input.Previous is not null) return false;
        }
        else if (!requested.Demand.RequiresForeground || previous is null || previous.Lifecycle != ActivityLifecycle.Ongoing ||
                 !tx.GetAllocations(Operation(previous.Key)).Any(x => x.Resource == ForegroundResource)) return false;
        if (input.Displacement == ActivityDisplacement.Suspend &&
            (!CanPause(previous!) || input.ValidUntil <= tx.Now ||
             (input.Recovery == ResumePolicy.AutoResume && (input.Trigger is null || input.ValidUntil is null)))) return false;

        if (!requested.Demand.RequiresForeground) return StartWithoutDisplacement(tx, scene, input.Next, definition);

        // 未授权偏移的当前前景、已暂停保留项和不可暂停设备保持原有占用。
        // 只允许已登记的后台模式从当前模式向较低优先级候选降级。
        var backgrounds = scene.Activities.Where(x => x.Lifecycle == ActivityLifecycle.Ongoing &&
                x.Mode is not (null or ExecutionMode.Paused) && x.Key != previous?.Key && CanPause(x) &&
                !tx.GetAllocations(Operation(x.Key)).Any(h => h.Resource == ForegroundResource))
            .OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
        var rewrites = backgrounds.Select(x => Operation(x.Key)).ToHashSet();
        if (previous is not null) rewrites.Add(Operation(previous.Key));
        var budget = Remaining(tx, rewrites);
        var changes = new List<OperationChange>();
        var allocations = new List<ResourceAllocationChange>();
        var facts = new List<(string Topic, string Key)>();

        // 预留可暂停背景的物理留存，避免先分给前景后又无法履行保留承诺。
        var protectedHolds = backgrounds.ToDictionary(x => x.Key, x => Retained(tx, x), StringComparer.Ordinal);
        foreach (var kept in protectedHolds.Values) Spend(budget, kept);
        if (previous is not null && input.Displacement == ActivityDisplacement.Suspend)
        {
            var held = Retained(tx, previous);
            Spend(budget, held);
            allocations.AddRange(ToFinal(tx, Operation(previous.Key), held));
            changes.Add(new(Operation(previous.Key), OperationTransition.Pause, "approved-switch"));
            if (!RecordResume(tx, ref scene, previous, input.Recovery, input.Trigger, input.ValidUntil)) return false;
            scene = Replace(scene, previous with { Mode = ExecutionMode.Paused });
            facts.Add(("activity.suspended", previous.Key));
        }
        else if (previous is not null && input.Displacement == ActivityDisplacement.Replace)
        {
            changes.Add(new(Operation(previous.Key), OperationTransition.Cancel, "approved-replacement"));
            scene = Replace(scene, previous with { Lifecycle = ActivityLifecycle.Abandoned, Mode = null });
            facts.Add(("activity.replaced", previous.Key));
        }

        var newId = Operation(input.Next.Key);
        var selected = SelectMode(definition, requested.Mode, newId, budget, requireForeground: true);
        if (selected is null)
        {
            // 若新活动只够用后台模式，不得据此改变其他活动或消耗其已提交配额。
            return input.Displacement == ActivityDisplacement.Coexist &&
                StartWithoutDisplacement(tx, scene, input.Next, definition);
        }
        var started = new ActivityRow(input.Next.Key, definition.Key, input.Next.Context, ActivityLifecycle.Ongoing,
            selected.Mode, tx.Now);
        allocations.AddRange(Allocation(newId, selected));
        if (previous is not null && input.Displacement == ActivityDisplacement.Degrade)
        {
            var id = Operation(previous.Key);
            var downgraded = SelectMode(_definitions[previous.Definition], previous.Mode!.Value, id, budget, allowForeground: false);
            if (downgraded is null) return false;
            allocations.AddRange(ToFinal(tx, id, Allocation(id, downgraded)));
            scene = Replace(scene, previous with { Mode = downgraded.Mode });
            facts.Add(("activity.degraded", previous.Key));
        }

        foreach (var row in backgrounds)
        {
            var id = Operation(row.Key);
            var kept = protectedHolds[row.Key];
            Credit(budget, kept);
            var viable = SelectMode(_definitions[row.Definition], row.Mode!.Value, id, budget, allowForeground: false);
            if (viable is null)
            {
                Spend(budget, kept);
                allocations.AddRange(ToFinal(tx, id, kept));
                changes.Add(new(id, OperationTransition.Pause, "capacity-after-approved-switch"));
                scene = Replace(scene, row with { Mode = ExecutionMode.Paused });
                if (!RecordResume(tx, ref scene, row, ResumePolicy.PreferResume, null, null)) return false;
                facts.Add(("activity.suspended", row.Key));
            }
            else
            {
                allocations.AddRange(ToFinal(tx, id, Allocation(id, viable)));
                if (viable.Mode == row.Mode) continue;
                scene = Replace(scene, row with { Mode = viable.Mode });
                facts.Add(("activity.degraded", row.Key));
            }
        }

        if (!tx.ApplyPlan(new OperationPlan(starts: [NewOperation(started, definition)], changes: changes,
                allocations: allocations)).IsApplied) return false;
        Store(tx, scene with { Activities = scene.Activities.Add(started) });
        foreach (var (topic, key) in facts) Fact(tx, topic, key);
        Fact(tx, "activity.started", started.Key);
        return true;
    }

    private bool StartWithoutDisplacement(RuntimeTransaction tx, Scene scene, StartInput input, ActivityDefinition definition)
    {
        var id = Operation(input.Key);
        var selected = SelectMode(definition, input.Mode, id, Remaining(tx, []), allowForeground: false);
        if (selected is null) return false;
        var started = new ActivityRow(input.Key, definition.Key, input.Context, ActivityLifecycle.Ongoing, selected.Mode, tx.Now);
        if (!tx.ApplyPlan(new OperationPlan(starts: [NewOperation(started, definition)], allocations: Allocation(id, selected))).IsApplied)
            return false;
        Store(tx, scene with { Activities = scene.Activities.Add(started) });
        Fact(tx, "activity.started", started.Key);
        return true;
    }

    private bool Resume(RuntimeTransaction tx, RuntimeCommand command)
    {
        var scene = Load(tx);
        var input = Input<ResumeInput>(command);
        var row = scene.Activities.SingleOrDefault(x => x.Key == input.Key);
        var intent = scene.Recoveries.SingleOrDefault(x => x.Key == input.Key);
        if (row is not { Lifecycle: ActivityLifecycle.Ongoing, Mode: ExecutionMode.Paused } || intent is null ||
            intent.Expiry <= tx.Now || intent.Context != row.Context) return false;
        if (input.Automatic && (command.ExpectedRevision is null || intent.Policy != ResumePolicy.AutoResume ||
            intent.Expiry is null || intent.Trigger is null || intent.Trigger != input.Trigger)) return false;
        var definition = _definitions[row.Definition];
        var mode = definition.Modes.SingleOrDefault(x => x.Mode == input.Mode);
        if (mode is null || !CanRun(scene, definition, row.Context, tx.Now)) return false;

        var id = Operation(row.Key);
        var allocation = Allocation(id, mode);
        if (!Fits(Remaining(tx, [id]), allocation)) return false;
        if (!tx.ApplyPlan(new OperationPlan(changes: [new(id, OperationTransition.Resume, "revalidated-resume")],
                allocations: ToFinal(tx, id, allocation))).IsApplied) return false;
        scene = RemoveRecovery(tx, scene, row.Key);
        Store(tx, Replace(scene, row with { Mode = mode.Mode }));
        Fact(tx, "activity.resumed", row.Key);
        return true;
    }

    private bool Move(RuntimeTransaction tx, RuntimeCommand command)
    {
        var scene = Load(tx);
        var place = ActivityDefinition.RequireLocalKey(Input<KeyInput>(command).Key, "place");
        if (scene.Place is null || scene.Place == place) return false;
        scene = scene with { Place = place };
        var changes = new List<OperationChange>();
        var allocations = new List<ResourceAllocationChange>();
        var facts = new List<ActivityRow>();
        foreach (var row in scene.Activities.Where(x => x.Lifecycle is ActivityLifecycle.Ongoing or ActivityLifecycle.Created &&
                     !CanRun(scene, _definitions[x.Definition], x.Context, tx.Now)).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var id = Operation(row.Key);
            if (row.Lifecycle == ActivityLifecycle.Created)
            {
                tx.CancelTimer(PendingTimer(row.Key));
                changes.Add(new(id, OperationTransition.Cancel, "location-invalidated"));
                scene = Replace(scene, row with { Lifecycle = ActivityLifecycle.Abandoned, Mode = null });
                facts.Add(row);
                continue;
            }
            if (!CanPause(row))
            {
                changes.Add(new(id, OperationTransition.Fail, "location-invalidated"));
                scene = RemoveRecovery(tx, scene, row.Key);
                scene = Replace(scene, row with { Lifecycle = ActivityLifecycle.Failed, Mode = null });
                facts.Add(row);
                continue;
            }
            allocations.AddRange(ToFinal(tx, id, []));
            if (row.Mode == ExecutionMode.Paused) continue;
            changes.Add(new(id, OperationTransition.Pause, "location-invalidated"));
            if (!RecordResume(tx, ref scene, row, ResumePolicy.PreferResume, null, null)) return false;
            scene = Replace(scene, row with { Mode = ExecutionMode.Paused });
            facts.Add(row);
        }
        if (!tx.ApplyPlan(new OperationPlan(changes: changes, allocations: allocations)).IsApplied) return false;
        Store(tx, scene);
        foreach (var row in facts) Fact(tx, "activity.location-invalidated", row.Key);
        Fact(tx, "location.changed", place);
        return true;
    }

    private bool ChangeCapacity(RuntimeTransaction tx, RuntimeCommand command)
    {
        var scene = Load(tx);
        var input = Input<CapacityInput>(command);
        if (scene.Place is null || !Enum.IsDefined(input.Dimension) || input.Capacity is < 0 or > 100) return false;
        var resource = _dimensions[(int)input.Dimension];
        var current = tx.FindResource(resource)!;
        if (current.Capacity.Ticks == input.Capacity) return false;
        var capacity = new ResourceCapacityChange(resource, current.Capacity with { Ticks = input.Capacity });
        if (input.Capacity > current.Capacity.Ticks)
        {
            // 容量增加不代表所有挂起活动应自动恢复，也不撤销其他决策。
            if (!tx.ApplyPlan(new OperationPlan(capacities: [capacity])).IsApplied) return false;
            Fact(tx, "capacity.changed", resource.Key);
            return true;
        }

        var affected = tx.GetResourceAllocations(resource).Select(x => x.Operation).ToHashSet();
        var rows = scene.Activities.Where(x => x.Lifecycle == ActivityLifecycle.Ongoing &&
                x.Mode is not (null or ExecutionMode.Paused) && affected.Contains(Operation(x.Key)))
            .Select(x => (Activity: x, IsFocus: tx.GetAllocations(Operation(x.Key)).Any(a => a.Resource == ForegroundResource)))
            .OrderBy(x => CanPause(x.Activity)).ThenByDescending(x => x.IsFocus)
            .ThenBy(x => x.Activity.Key, StringComparer.Ordinal).ToArray();
        var budget = Remaining(tx, rows.Select(x => Operation(x.Activity.Key)).ToHashSet());
        budget[resource] -= current.Capacity.Ticks - input.Capacity;
        if (budget[resource] < 0) return false; // 外部或不可修改持有不靠隐式抢占腾空。
        var held = rows.ToDictionary(x => x.Activity.Key, x => Retained(tx, x.Activity), StringComparer.Ordinal);
        foreach (var kept in held.Values) Spend(budget, kept);
        var changes = new List<OperationChange>();
        var allocations = new List<ResourceAllocationChange>();
        var facts = new List<(string Topic, string Key)>();
        foreach (var (row, isFocus) in rows)
        {
            var id = Operation(row.Key);
            var kept = held[row.Key];
            Credit(budget, kept);
            var viable = SelectMode(_definitions[row.Definition], row.Mode!.Value, id, budget, allowForeground: isFocus);
            if (viable is null)
            {
                if (!CanPause(row)) return false;
                Spend(budget, kept);
                allocations.AddRange(ToFinal(tx, id, kept));
                changes.Add(new(id, OperationTransition.Pause, "capacity-reduced"));
                scene = Replace(scene, row with { Mode = ExecutionMode.Paused });
                if (!RecordResume(tx, ref scene, row, ResumePolicy.PreferResume, null, null)) return false;
                facts.Add(("activity.suspended", row.Key));
            }
            else
            {
                allocations.AddRange(ToFinal(tx, id, Allocation(id, viable)));
                if (viable.Mode == row.Mode) continue;
                scene = Replace(scene, row with { Mode = viable.Mode });
                facts.Add(("activity.degraded", row.Key));
            }
        }
        if (!tx.ApplyPlan(new OperationPlan(capacities: [capacity], changes: changes, allocations: allocations)).IsApplied)
            return false;
        Store(tx, scene);
        foreach (var (topic, key) in facts) Fact(tx, topic, key);
        Fact(tx, "capacity.changed", resource.Key);
        return true;
    }

    private bool Invalidate(RuntimeTransaction tx, RuntimeCommand command)
    {
        var scene = Load(tx);
        var input = Input<InvalidateInput>(command);
        var reason = ActivityDefinition.RequireLocalKey(input.Reason, "reason");
        if (input.Keys is not { Length: > 0 } || input.Keys.Distinct(StringComparer.Ordinal).Count() != input.Keys.Length)
            return false;
        var changes = new List<OperationChange>();
        foreach (var key in input.Keys.OrderBy(x => x, StringComparer.Ordinal))
        {
            var row = scene.Activities.SingleOrDefault(x => x.Key == key);
            if (row is not { Lifecycle: ActivityLifecycle.Ongoing }) return false;
            changes.Add(new(Operation(key), OperationTransition.Fail, reason));
            scene = RemoveRecovery(tx, scene, key);
            scene = Replace(scene, row with { Lifecycle = ActivityLifecycle.Failed, Mode = null });
        }
        if (!tx.ApplyPlan(new OperationPlan(changes: changes)).IsApplied) return false;
        Store(tx, scene);
        foreach (var item in changes) Fact(tx, "activity.invalidated", item.Id.Key);
        return true;
    }

    private bool WithdrawResume(RuntimeTransaction tx, RuntimeCommand command) => RemoveResume(tx, command, expirationOnly: false);
    private bool ExpireResume(RuntimeTransaction tx, RuntimeCommand command) => RemoveResume(tx, command, expirationOnly: true);

    private static bool RemoveResume(RuntimeTransaction tx, RuntimeCommand command, bool expirationOnly)
    {
        var scene = Load(tx);
        var key = Input<KeyInput>(command).Key;
        var intent = scene.Recoveries.SingleOrDefault(x => x.Key == key);
        if (intent is null || (expirationOnly && (intent.Expiry is null || intent.Expiry > tx.Now))) return false;
        Store(tx, RemoveRecovery(tx, scene, key));
        Fact(tx, expirationOnly ? "recovery.expired" : "recovery.withdrawn", key);
        return true;
    }

    private static bool RecordResume(RuntimeTransaction tx, ref Scene scene, ActivityRow row, ResumePolicy policy,
        string? trigger, DateTimeOffset? expires)
    {
        scene = RemoveRecovery(tx, scene, row.Key);
        if (expires is { } due && !tx.TryScheduleTimer(RecoveryTimer(row.Key), due, ExpireResumeName,
                JsonSerializer.SerializeToElement(new KeyInput(row.Key)))) return false;
        scene = scene with { Recoveries = scene.Recoveries.Add(new(row.Key, policy, trigger, tx.Now,
            expires?.ToUniversalTime(), row.Context)) };
        return true;
    }

    private static Scene RemoveRecovery(RuntimeTransaction tx, Scene scene, string key)
    {
        tx.CancelTimer(RecoveryTimer(key));
        return scene with { Recoveries = scene.Recoveries.RemoveAll(x => x.Key == key) };
    }

    private static string RecoveryTimer(string key) => "resume-expiry:" + key;
    private bool CanPause(ActivityRow activity) => _definitions[activity.Definition].CanPause;

    private ImmutableArray<ResourceAllocationChange> Retained(RuntimeTransaction tx, ActivityRow row)
    {
        var physical = _definitions[row.Definition].Modes.Single(x => x.Mode == row.Mode).Physical;
        var id = Operation(row.Key);
        return [.. tx.GetAllocations(id).Where(x => physical.Any(p => p.Id == x.Resource && p.RetainWhilePaused))
            .Select(x => new ResourceAllocationChange(id, x.Resource, x.Amount))];
    }

    private static ImmutableArray<ResourceAllocationChange> ToFinal(RuntimeTransaction tx, OperationId id,
        ImmutableArray<ResourceAllocationChange> next) => [.. next,
            .. tx.GetAllocations(id).Where(x => !next.Any(change => change.Resource == x.Resource))
                .Select(x => new ResourceAllocationChange(id, x.Resource, x.Amount with { Ticks = 0 }))];

    private Dictionary<ResourceId, long> Remaining(RuntimeTransaction tx, HashSet<OperationId> rewriting)
    {
        var result = new Dictionary<ResourceId, long>();
        foreach (var registration in _resources)
        {
            var capacity = tx.FindResource(registration.Id)!.Capacity.Ticks;
            foreach (var allocation in tx.GetResourceAllocations(registration.Id))
                if (!rewriting.Contains(allocation.Operation)) capacity -= allocation.Amount.Ticks;
            result.Add(registration.Id, capacity);
        }
        return result;
    }

    private ActivityModeDefinition? SelectMode(ActivityDefinition definition, ExecutionMode preferred, OperationId id,
        Dictionary<ResourceId, long> budget, bool allowForeground = true, bool requireForeground = false)
    {
        var start = definition.Modes.IndexOf(definition.Modes.Single(m => m.Mode == preferred));
        foreach (var candidate in definition.Modes.Skip(start))
        {
            if ((!allowForeground && candidate.Demand.RequiresForeground) ||
                (requireForeground && !candidate.Demand.RequiresForeground)) continue;
            var required = Allocation(id, candidate);
            if (!Fits(budget, required)) continue;
            Spend(budget, required);
            return candidate;
        }
        return null;
    }

    private static bool Fits(Dictionary<ResourceId, long> budget, ImmutableArray<ResourceAllocationChange> needs) =>
        needs.All(x => x.Amount.Ticks <= budget[x.Resource]);

    private static void Spend(Dictionary<ResourceId, long> budget, ImmutableArray<ResourceAllocationChange> needs)
    {
        foreach (var item in needs) budget[item.Resource] -= item.Amount.Ticks;
    }

    private static void Credit(Dictionary<ResourceId, long> budget, ImmutableArray<ResourceAllocationChange> held)
    {
        foreach (var item in held) budget[item.Resource] += item.Amount.Ticks;
    }
}