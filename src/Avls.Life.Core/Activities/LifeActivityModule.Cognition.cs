// ============================================================================
// 模块分层：A3/A1 协作 - 显式等待与认知原子转交 (Avls.Life.Core.Activities)
// 文件职责：提供显式 Pending 等待（T02）以及同事务认知资源申请、原子前景转交、
//           请假结算（保留目标）与硬失能清理的内部协调原语。
// ============================================================================

using System.Collections.Immutable;
using System.Text.Json;
using Avls.Kernel.Hosting;
using Avls.Kernel.Operations;
using Avls.Life.Core.Common;
using Avls.Life.Core.Intentions;
using Avls.Life.Core.Profiles;
using static Avls.Life.Core.Activities.LifeActivityCommands;

namespace Avls.Life.Core.Activities;

public sealed partial class LifeActivityModule
{
    private static string PendingTimer(string key) => "pending-expire:" + key;

    private bool Abandon(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<ReasonInput>(command);
        return TryAbandon(tx, input.Key, input.Reason);
    }

    internal bool TryAbandon(RuntimeTransaction tx, string key, string reason)
    {
        var scene = Load(tx);
        var row = scene.Activities.SingleOrDefault(x => x.Key == key);
        if (row is null || row.Lifecycle is not (ActivityLifecycle.Ongoing or ActivityLifecycle.Created))
            return false;
        var cleanReason = ActivityDefinition.RequireLocalKey(reason, nameof(reason));
        if (!tx.ApplyPlan(new OperationPlan(changes: [new(Operation(key), OperationTransition.Cancel, cleanReason)])).IsApplied)
            return false;
        tx.CancelTimer(PendingTimer(key));
        scene = RemoveRecovery(tx, scene, key);
        Store(tx, Replace(scene, row with { Lifecycle = ActivityLifecycle.Abandoned, Mode = null }));
        Fact(tx, "activity.abandoned", key);
        return true;
    }

    private bool StartPending(RuntimeTransaction tx, RuntimeCommand command)
    {
        var scene = Load(tx);
        var input = Input<PendingInput>(command);
        ActivityDefinition.RequireLocalKey(input.Key, "activity");
        var reason = ActivityDefinition.RequireLocalKey(input.Reason, "reason");
        var recheck = ActivityDefinition.RequireLocalKey(input.RecheckKey, "recheckKey");
        var expires = input.ExpiresAt.ToUniversalTime();
        if (scene.Place is null || expires <= tx.Now || scene.Activities.Any(x => x.Key == input.Key) ||
            !_definitions.TryGetValue(input.Definition, out var def) || !CanRun(scene, def, input.Context, tx.Now))
            return false;

        var id = Operation(input.Key);
        var wait = new OperationWait(reason, recheck, expires);
        var start = new OperationStart(id, def.CanPause, wait, def.WorkUnit, def.CompletionTarget);
        if (!tx.ApplyPlan(new OperationPlan(starts: [start])).IsApplied)
            return false;
        if (!tx.TryScheduleTimer(PendingTimer(input.Key), expires, ExpirePendingName,
                JsonSerializer.SerializeToElement(new KeyInput(input.Key))))
            return false;
        var row = new ActivityRow(input.Key, def.Key, input.Context, ActivityLifecycle.Created, null, null);
        Store(tx, scene with { Activities = scene.Activities.Add(row) });
        Fact(tx, "activity.pending", input.Key);
        return true;
    }

    private bool ActivatePending(RuntimeTransaction tx, RuntimeCommand command)
    {
        var scene = Load(tx);
        var input = Input<ActivateInput>(command);
        var row = scene.Activities.SingleOrDefault(x => x.Key == input.Key);
        if (row is not { Lifecycle: ActivityLifecycle.Created }) return false;
        var def = _definitions[row.Definition];
        var mode = def.Modes.SingleOrDefault(x => x.Mode == input.Mode);
        if (mode is null || !CanRun(scene, def, row.Context, tx.Now)) return false;
        var id = Operation(row.Key);
        var allocation = Allocation(id, mode);
        if (!Fits(Remaining(tx, []), allocation)) return false;
        if (!tx.ApplyPlan(new OperationPlan(
                changes: [new(id, OperationTransition.Activate, "pending-activated")],
                allocations: allocation)).IsApplied)
            return false;
        tx.CancelTimer(PendingTimer(row.Key));
        Store(tx, Replace(scene, row with { Lifecycle = ActivityLifecycle.Ongoing, Mode = mode.Mode, Started = tx.Now }));
        Fact(tx, "activity.activated", row.Key);
        return true;
    }

    private bool CancelPending(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<ReasonInput>(command);
        return RemovePending(tx, input.Key, input.Reason, expirationOnly: false);
    }

    private bool ExpirePending(RuntimeTransaction tx, RuntimeCommand command) =>
        RemovePending(tx, Input<KeyInput>(command).Key, "pending-expired", expirationOnly: true);

    private bool RemovePending(RuntimeTransaction tx, string key, string reason, bool expirationOnly)
    {
        var scene = Load(tx);
        var row = scene.Activities.SingleOrDefault(x => x.Key == key);
        if (row is not { Lifecycle: ActivityLifecycle.Created }) return false;
        var id = Operation(key);
        var op = tx.FindOperation(id);
        if (op is { Status: OperationStatus.Pending })
        {
            if (expirationOnly && op.Wait is { } wait && wait.ExpiresAt > tx.Now) return false;
            var cleanReason = ActivityDefinition.RequireLocalKey(reason, nameof(reason));
            if (!tx.ApplyPlan(new OperationPlan(changes: [new(id, OperationTransition.Cancel, cleanReason)])).IsApplied)
                return false;
        }
        else if (!expirationOnly || op is not { Status: OperationStatus.Cancelled })
        {
            return false;
        }
        tx.CancelTimer(PendingTimer(key));
        Store(tx, Replace(scene, row with { Lifecycle = ActivityLifecycle.Abandoned, Mode = null }));
        Fact(tx, expirationOnly ? "activity.pending-expired" : "activity.pending-cancelled", key);
        return true;
    }

    internal bool HasActiveContext(RuntimeSnapshot snapshot, ContextId contextId, DateTimeOffset now)
    {
        var scene = snapshot.TryReadState(Owner, SceneKey, out var root) ? Deserialize<Scene>(root!.Value) : Scene.Empty;
        var ctx = scene.Contexts.SingleOrDefault(x => x.Key == contextId.Value);
        return ctx is { Ended: null } && (ctx.Due is null || ctx.Due > now) && (ctx.Place is null || ctx.Place == scene.Place);
    }

    internal bool TryAcquireCognition(RuntimeTransaction tx, OperationId cogOpId, ResourceDemandProfile demand,
        out ActivityId? interruptedActivity, out ExecutionMode? interruptedMode)
    {
        interruptedActivity = null;
        interruptedMode = null;
        var scene = Load(tx);
        if (scene.Place is null) return false;
        var cogNeeds = DemandAllocation(cogOpId, demand);

        var currentFg = scene.Activities.SingleOrDefault(x => x.Lifecycle == ActivityLifecycle.Ongoing &&
            x.Mode is not (null or ExecutionMode.Paused) &&
            tx.GetAllocations(Operation(x.Key)).Any(a => a.Resource == ForegroundResource && a.Amount.Ticks == 1));

        var backgrounds = scene.Activities.Where(x => x.Lifecycle == ActivityLifecycle.Ongoing &&
                x.Mode is not (null or ExecutionMode.Paused) && x.Key != currentFg?.Key && CanPause(x) &&
                !tx.GetAllocations(Operation(x.Key)).Any(a => a.Resource == ForegroundResource))
            .OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();

        var rewrites = backgrounds.Select(x => Operation(x.Key)).ToHashSet();
        if (demand.RequiresForeground && currentFg is not null)
        {
            if (!CanPause(currentFg)) return false;
            rewrites.Add(Operation(currentFg.Key));
        }

        var budget = Remaining(tx, rewrites);
        var changes = new List<OperationChange>();
        var allocations = new List<ResourceAllocationChange>();
        var facts = new List<(string Topic, string Key)>();

        var protectedHolds = backgrounds.ToDictionary(x => x.Key, x => Retained(tx, x), StringComparer.Ordinal);
        foreach (var kept in protectedHolds.Values) Spend(budget, kept);

        if (demand.RequiresForeground && currentFg is not null)
        {
            var fgId = Operation(currentFg.Key);
            var held = Retained(tx, currentFg);
            Spend(budget, held);
            allocations.AddRange(ToFinal(tx, fgId, held));
            changes.Add(new(fgId, OperationTransition.Pause, "cognition-turn"));
            interruptedActivity = new ActivityId(currentFg.Key);
            interruptedMode = currentFg.Mode;
            scene = Replace(scene, currentFg with { Mode = ExecutionMode.Paused });
            facts.Add(("activity.suspended-for-cognition", currentFg.Key));
        }

        if (!Fits(budget, cogNeeds)) return false;
        Spend(budget, cogNeeds);
        allocations.AddRange(cogNeeds);

        if (!RebalanceBackgrounds(tx, ref scene, backgrounds, protectedHolds, budget, changes, allocations, facts,
                "capacity-for-cognition"))
            return false;

        if (!tx.ApplyPlan(new OperationPlan(
                starts: [new OperationStart(cogOpId, CanPause: false)],
                changes: changes,
                allocations: allocations)).IsApplied)
            return false;

        Store(tx, scene);
        foreach (var (topic, key) in facts) Fact(tx, topic, key);
        return true;
    }

    internal bool TryReleaseCognition(RuntimeTransaction tx, OperationId cogOpId, string reason, bool complete)
    {
        var op = tx.BaseSnapshot.FindOperation(cogOpId);
        if (op is not { Status: OperationStatus.Running }) return false;
        var clean = ActivityDefinition.RequireLocalKey(reason, nameof(reason));
        var transition = complete
            ? new OperationChange(cogOpId, OperationTransition.Complete, clean, CompletionConfirmed: true)
            : new OperationChange(cogOpId, OperationTransition.Cancel, clean);
        return tx.ApplyPlan(new OperationPlan(changes: [transition])).IsApplied;
    }

    internal bool TryHandoffCognitionToActivity(
        RuntimeTransaction tx,
        OperationId cogOpId,
        ActivityId nextActivity,
        string nextDefinition,
        ExecutionMode requestedMode,
        ContextId? nextContext,
        ActivityId? interrupted,
        ActivityDisplacement displacement,
        ResumePolicy recovery,
        IntentionId? recoveryTrigger,
        DateTimeOffset? recoveryValidUntil)
    {
        var scene = Load(tx);
        var startInput = new StartInput(nextActivity.Value, nextDefinition, requestedMode, nextContext?.Value);
        if (!Enum.IsDefined(displacement) || !Enum.IsDefined(recovery) ||
            !ResolveStart(scene, startInput, tx.Now, out var def, out var requested))
            return false;

        var cogOp = tx.BaseSnapshot.FindOperation(cogOpId);
        if (cogOp is not { Status: OperationStatus.Running }) return false;

        var prior = interrupted is { } pk ? scene.Activities.SingleOrDefault(x => x.Key == pk.Value) : null;
        if (displacement == ActivityDisplacement.Suspend && prior is { Lifecycle: ActivityLifecycle.Ongoing })
        {
            if (recoveryValidUntil <= tx.Now ||
                (recovery == ResumePolicy.AutoResume && (recoveryTrigger is null || recoveryValidUntil is null)))
                return false;
        }

        var backgrounds = scene.Activities.Where(x => x.Lifecycle == ActivityLifecycle.Ongoing &&
                x.Mode is not (null or ExecutionMode.Paused) && x.Key != prior?.Key && CanPause(x) &&
                !tx.GetAllocations(Operation(x.Key)).Any(a => a.Resource == ForegroundResource))
            .OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();

        var rewrites = backgrounds.Select(x => Operation(x.Key)).ToHashSet();
        rewrites.Add(cogOpId);
        if (prior is { Lifecycle: ActivityLifecycle.Ongoing } &&
            displacement is ActivityDisplacement.Replace or ActivityDisplacement.Degrade)
            rewrites.Add(Operation(prior.Key));

        var budget = Remaining(tx, rewrites);
        var changes = new List<OperationChange>
        {
            new(cogOpId, OperationTransition.Complete, "cognition-handoff", CompletionConfirmed: true)
        };
        var allocations = new List<ResourceAllocationChange>();
        var facts = new List<(string Topic, string Key)>();

        var protectedHolds = backgrounds.ToDictionary(x => x.Key, x => Retained(tx, x), StringComparer.Ordinal);
        foreach (var kept in protectedHolds.Values) Spend(budget, kept);

        if (prior is { Lifecycle: ActivityLifecycle.Ongoing })
        {
            var priorId = Operation(prior.Key);
            if (displacement == ActivityDisplacement.Suspend)
            {
                if (prior.Mode != ExecutionMode.Paused)
                {
                    if (!CanPause(prior)) return false;
                    var held = Retained(tx, prior);
                    Credit(budget, tx.GetAllocations(priorId).Select(a => new ResourceAllocationChange(priorId, a.Resource, a.Amount)).ToImmutableArray());
                    Spend(budget, held);
                    allocations.AddRange(ToFinal(tx, priorId, held));
                    changes.Add(new(priorId, OperationTransition.Pause, "cognition-handoff-suspend"));
                    scene = Replace(scene, prior with { Mode = ExecutionMode.Paused });
                }
                // 若因认知已处于 Paused，直接保持 Paused，绝不瞬时恢复再重挂（T05）。
                if (!RecordResume(tx, ref scene, prior, recovery, recoveryTrigger?.Value, recoveryValidUntil?.ToUniversalTime()))
                    return false;
                facts.Add(("activity.recovery-recorded", prior.Key));
            }
            else if (displacement == ActivityDisplacement.Replace)
            {
                changes.Add(new(priorId, OperationTransition.Cancel, "cognition-handoff-replace"));
                scene = RemoveRecovery(tx, scene, prior.Key);
                scene = Replace(scene, prior with { Lifecycle = ActivityLifecycle.Abandoned, Mode = null });
                facts.Add(("activity.replaced", prior.Key));
            }
        }

        var newId = Operation(startInput.Key);
        var selected = SelectMode(def, requested.Mode, newId, budget,
            allowForeground: requested.Demand.RequiresForeground,
            requireForeground: requested.Demand.RequiresForeground);
        if (selected is null) return false;

        var started = new ActivityRow(startInput.Key, def.Key, startInput.Context, ActivityLifecycle.Ongoing, selected.Mode, tx.Now);
        allocations.AddRange(Allocation(newId, selected));

        if (prior is { Lifecycle: ActivityLifecycle.Ongoing } && displacement == ActivityDisplacement.Degrade)
        {
            var priorId = Operation(prior.Key);
            var startMode = prior.Mode == ExecutionMode.Paused ? ExecutionMode.Degraded : prior.Mode!.Value;
            var downgraded = SelectMode(_definitions[prior.Definition], startMode, priorId, budget, allowForeground: false);
            if (downgraded is null) return false;
            if (prior.Mode == ExecutionMode.Paused)
                changes.Add(new(priorId, OperationTransition.Resume, "cognition-handoff-degrade"));
            allocations.AddRange(ToFinal(tx, priorId, Allocation(priorId, downgraded)));
            scene = RemoveRecovery(tx, scene, prior.Key);
            scene = Replace(scene, prior with { Mode = downgraded.Mode });
            facts.Add(("activity.degraded", prior.Key));
        }

        if (!RebalanceBackgrounds(tx, ref scene, backgrounds, protectedHolds, budget, changes, allocations, facts,
                "capacity-after-cognition-handoff"))
            return false;

        if (!tx.ApplyPlan(new OperationPlan(
                starts: [NewOperation(started, def)],
                changes: changes,
                allocations: allocations)).IsApplied)
            return false;

        Store(tx, scene with { Activities = scene.Activities.Add(started) });
        foreach (var (topic, key) in facts) Fact(tx, topic, key);
        Fact(tx, "activity.started", started.Key);
        return true;
    }

    internal bool TryCompleteCognitionAndContinue(RuntimeTransaction tx, OperationId cogOpId,
        ActivityId? interrupted, ExecutionMode? resumeMode)
    {
        var cogOp = tx.BaseSnapshot.FindOperation(cogOpId);
        if (cogOp is not { Status: OperationStatus.Running }) return false;

        var changes = new List<OperationChange>
        {
            new(cogOpId, OperationTransition.Complete, "cognition-continue", CompletionConfirmed: true)
        };
        var allocations = new List<ResourceAllocationChange>();
        var scene = Load(tx);
        string? resumedKey = null;

        if (interrupted is { } target)
        {
            var row = scene.Activities.SingleOrDefault(x => x.Key == target.Value);
            var modeEnum = resumeMode ?? ExecutionMode.Foreground;
            if (row is not { Lifecycle: ActivityLifecycle.Ongoing, Mode: ExecutionMode.Paused })
                return false;
            var def = _definitions[row.Definition];
            var mode = def.Modes.SingleOrDefault(x => x.Mode == modeEnum);
            if (mode is null || !CanRun(scene, def, row.Context, tx.Now))
                return false;
            var id = Operation(row.Key);
            var budget = Remaining(tx, [cogOpId, id]);
            var req = Allocation(id, mode);
            if (!Fits(budget, req)) return false;
            changes.Add(new(id, OperationTransition.Resume, "cognition-continue-previous"));
            allocations.AddRange(ToFinal(tx, id, req));
            scene = RemoveRecovery(tx, scene, row.Key);
            scene = Replace(scene, row with { Mode = mode.Mode });
            resumedKey = row.Key;
        }

        if (!tx.ApplyPlan(new OperationPlan(changes: changes, allocations: allocations)).IsApplied)
            return false;
        if (resumedKey is not null)
        {
            Store(tx, scene);
            Fact(tx, "activity.resumed", resumedKey);
        }
        return true;
    }

    internal bool TryCompleteCognitionForLeave(RuntimeTransaction tx, OperationId cogOpId,
        ContextId contextId, ActivityId? primaryActivity, bool keepPrimaryPaused)
    {
        var cogOp = tx.BaseSnapshot.FindOperation(cogOpId);
        if (cogOp is not { Status: OperationStatus.Running }) return false;
        var scene = Load(tx);
        var context = scene.Contexts.SingleOrDefault(x => x.Key == contextId.Value);
        if (context is null || context.Ended is not null || tx.Now <= context.Start)
            return false;

        var changes = new List<OperationChange>
        {
            new(cogOpId, OperationTransition.Complete, "cognition-leave", CompletionConfirmed: true)
        };
        var allocations = new List<ResourceAllocationChange>();
        var linked = scene.Activities.Where(x => x.Context == context.Key &&
                x.Lifecycle is ActivityLifecycle.Ongoing or ActivityLifecycle.Created)
            .OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
        var facts = new List<(string Topic, string Key)>();

        foreach (var item in linked)
        {
            var id = Operation(item.Key);
            if (keepPrimaryPaused && primaryActivity is { } keep && item.Key == keep.Value &&
                item.Lifecycle == ActivityLifecycle.Ongoing && CanPause(item))
            {
                if (item.Mode != ExecutionMode.Paused)
                {
                    changes.Add(new(id, OperationTransition.Pause, "leave-paused"));
                    allocations.AddRange(ToFinal(tx, id, []));
                }
                else if (tx.GetAllocations(id).Any())
                {
                    allocations.AddRange(ToFinal(tx, id, []));
                }
                scene = RemoveRecovery(tx, scene, item.Key);
                scene = Replace(scene, item with { Mode = ExecutionMode.Paused, Context = null });
                facts.Add(("activity.paused-for-leave", item.Key));
                continue;
            }

            tx.CancelTimer(PendingTimer(item.Key));
            changes.Add(new(id, OperationTransition.Cancel, "leave-ended-context"));
            scene = RemoveRecovery(tx, scene, item.Key);
            scene = Replace(scene, item with { Lifecycle = ActivityLifecycle.Abandoned, Mode = null });
            facts.Add(("activity.ended-with-context", item.Key));
        }

        if (!tx.ApplyPlan(new OperationPlan(changes: changes, allocations: allocations)).IsApplied)
            return false;

        tx.CancelTimer(ContextTimer(context.Key));
        foreach (var recovery in scene.Recoveries.Where(x => x.Context == context.Key))
            tx.CancelTimer(RecoveryTimer(recovery.Key));
        var closing = context with { Ended = tx.Now };
        Store(tx, scene with
        {
            Contexts = scene.Contexts.SetItem(scene.Contexts.IndexOf(context), closing),
            Recoveries = scene.Recoveries.RemoveAll(x => x.Context == context.Key)
        });
        foreach (var (topic, key) in facts) Fact(tx, topic, key);
        Fact(tx, "context.ended", context.Key);
        return true;
    }

    internal bool TryCompleteCognitionAndAbandon(RuntimeTransaction tx, OperationId cogOpId, ActivityId target, string reason)
    {
        var cogOp = tx.BaseSnapshot.FindOperation(cogOpId);
        if (cogOp is not { Status: OperationStatus.Running }) return false;
        var scene = Load(tx);
        var row = scene.Activities.SingleOrDefault(x => x.Key == target.Value);
        if (row is null || row.Lifecycle is not (ActivityLifecycle.Ongoing or ActivityLifecycle.Created))
            return false;
        var clean = ActivityDefinition.RequireLocalKey(reason, nameof(reason));
        if (!tx.ApplyPlan(new OperationPlan(changes: [
                new(cogOpId, OperationTransition.Complete, "cognition-abandon", CompletionConfirmed: true),
                new(Operation(row.Key), OperationTransition.Cancel, clean)])).IsApplied)
            return false;
        tx.CancelTimer(PendingTimer(row.Key));
        scene = RemoveRecovery(tx, scene, row.Key);
        Store(tx, Replace(scene, row with { Lifecycle = ActivityLifecycle.Abandoned, Mode = null }));
        Fact(tx, "activity.abandoned", row.Key);
        return true;
    }

    internal bool TryInvalidateForIncapacity(RuntimeTransaction tx, IEnumerable<ActivityId> affected,
        OperationId? activeCogOp, string reason)
    {
        var scene = Load(tx);
        var clean = ActivityDefinition.RequireLocalKey(reason, nameof(reason));
        var keys = affected.Select(x => x.Value).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var changes = new List<OperationChange>();
        foreach (var key in keys)
        {
            var row = scene.Activities.SingleOrDefault(x => x.Key == key);
            if (row is null || row.Lifecycle is not (ActivityLifecycle.Ongoing or ActivityLifecycle.Created))
                return false;
            tx.CancelTimer(PendingTimer(key));
            changes.Add(new(Operation(key),
                row.Lifecycle == ActivityLifecycle.Created ? OperationTransition.Cancel : OperationTransition.Fail, clean));
            scene = RemoveRecovery(tx, scene, key);
            scene = Replace(scene, row with
            {
                Lifecycle = row.Lifecycle == ActivityLifecycle.Created ? ActivityLifecycle.Abandoned : ActivityLifecycle.Failed,
                Mode = null
            });
        }
        if (activeCogOp is { } cog && tx.BaseSnapshot.FindOperation(cog) is { Status: OperationStatus.Running })
            changes.Add(new(cog, OperationTransition.Fail, clean));

        if (changes.Count > 0 && !tx.ApplyPlan(new OperationPlan(changes: changes)).IsApplied)
            return false;
        Store(tx, scene);
        foreach (var key in keys) Fact(tx, "activity.invalidated", key);
        return true;
    }

    private ImmutableArray<ResourceAllocationChange> DemandAllocation(OperationId id, ResourceDemandProfile d)
    {
        var output = ImmutableArray.CreateBuilder<ResourceAllocationChange>();
        int[] amounts = [d.Executive, d.Visual, d.Auditory, d.Verbal, d.Motor];
        for (var i = 0; i < amounts.Length; i++)
            if (amounts[i] > 0) output.Add(new(id, _dimensions[i], new(AttentionUnit, amounts[i])));
        if (d.RequiresForeground) output.Add(new(id, ForegroundResource, new(FocusUnit, 1)));
        return output.ToImmutable();
    }

    private bool RebalanceBackgrounds(
        RuntimeTransaction tx,
        ref Scene scene,
        ActivityRow[] backgrounds,
        Dictionary<string, ImmutableArray<ResourceAllocationChange>> protectedHolds,
        Dictionary<ResourceId, long> budget,
        List<OperationChange> changes,
        List<ResourceAllocationChange> allocations,
        List<(string Topic, string Key)> facts,
        string pauseReason)
    {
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
                changes.Add(new(id, OperationTransition.Pause, pauseReason));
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
        return true;
    }
}
