// ============================================================================
// 模块分层：Layer 2 - 通用任务与资源账本 (Avls.Kernel.Operations)
// 文件职责：用不可变草稿原子验证状态机、容量、归属与非负刻度。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Common;
using Avls.Kernel.Hosting;

namespace Avls.Kernel.Operations;

internal sealed record OperationLedger(
    ImmutableDictionary<OperationId, OperationSnapshot> Operations,
    ImmutableDictionary<ResourceId, ResourceSnapshot> Resources,
    ImmutableDictionary<(OperationId Operation, ResourceId Resource), long> Allocations)
{
    internal static OperationLedger Empty { get; } = new(
        ImmutableDictionary<OperationId, OperationSnapshot>.Empty,
        ImmutableDictionary<ResourceId, ResourceSnapshot>.Empty,
        ImmutableDictionary<(OperationId, ResourceId), long>.Empty);

    internal OperationPlanResult TryApply(OperationPlan plan, NamespaceId caller, ImmutableHashSet<RuntimePlanGrant> grants,
        DateTimeOffset now, long revision, Guid? cause, out OperationLedger result)
    {
        result = this;
        if (Duplicates(plan.Resources, x => x.Id) || Duplicates(plan.Capacities, x => x.Id) ||
            Duplicates(plan.Starts, x => x.Id) || Duplicates(plan.Changes, x => x.Id) || Duplicates(plan.Work, x => x.Id) ||
            Duplicates(plan.Allocations, x => (x.Operation, x.Resource)))
            return new(OperationPlanCode.Duplicate);

        // 1. 只暂存在局部 builder；中途任何拒绝都不会替换调用侧草稿。
        var resources = Resources.ToBuilder();
        var operations = Operations.ToBuilder();
        var allocations = Allocations.ToBuilder();
        foreach (var create in plan.Resources)
        {
            var id = create.Id;
            if (!id.IsValid || !RuntimeCommand.IsKey(create.Capacity.Unit) ||
                !Enum.IsDefined(create.Kind) || !LegalCapacity(create.Kind, create.Capacity.Ticks) ||
                create.TicksPerUnit <= 0 || (create.Kind != ResourceKind.Continuous && create.TicksPerUnit != 1))
                return new(OperationPlanCode.InvalidInput, Resource: id);
            if (id.Owner != caller)
                return new(OperationPlanCode.Unauthorized, Resource: id);
            if (resources.ContainsKey(id))
                return new(OperationPlanCode.Duplicate, Resource: id);
            resources.Add(id, new(id, create.Kind, create.Capacity, create.TicksPerUnit, revision));
        }
        foreach (var change in plan.Capacities)
        {
            var id = change.Id;
            if (!id.IsValid)
                return new(OperationPlanCode.InvalidInput, Resource: id);
            if (!CanManage(id.Owner))
                return new(OperationPlanCode.Unauthorized, Resource: id);
            if (!resources.TryGetValue(id, out var resource))
                return new(OperationPlanCode.MissingResource, Resource: id);
            if (change.Capacity.Unit != resource.Capacity.Unit)
                return new(OperationPlanCode.UnitMismatch, Resource: id);
            if (!LegalCapacity(resource.Kind, change.Capacity.Ticks))
                return new(OperationPlanCode.InvalidInput, Resource: id);
            resources[id] = resource with { Capacity = change.Capacity, Revision = revision };
        }

        foreach (var start in plan.Starts)
        {
            var id = start.Id;
            var wait = start.Wait;
            if (!id.IsValid || (start.ProgressUnit is { } unit && !RuntimeCommand.IsKey(unit)) ||
                (start.CompletionTarget is { } target && (target <= 0 || start.ProgressUnit is null)) ||
                (wait is not null && (wait.ExpiresAt <= now || string.IsNullOrWhiteSpace(wait.Reason) ||
                                     !RuntimeCommand.IsKey(wait.RecheckKey))))
                return new(OperationPlanCode.InvalidInput, id);
            if (id.Owner != caller)
                return new(OperationPlanCode.Unauthorized, id);
            if (operations.ContainsKey(id))
                return new(OperationPlanCode.Duplicate, id);
            if (wait is not null)
                wait = wait with { ExpiresAt = wait.ExpiresAt.ToUniversalTime() };
            var status = wait is null ? OperationStatus.Running : OperationStatus.Pending;
            OperationProgress? progress = start.ProgressUnit is { } progressUnit
                ? new(progressUnit, 0, start.CompletionTarget) : null;
            operations.Add(id, new(id, status, start.CanPause, wait, wait is null ? now : null, null,
                TimeSpan.Zero, progress, revision, now, wait?.Reason ?? "started", cause));
        }

        // 2. 先计入此前 Running 的工作量；同计划随后可完成或暂停，不倒算恢复前的行为。
        foreach (var work in plan.Work)
        {
            var id = work.Id;
            if (!id.IsValid) return new(OperationPlanCode.InvalidInput, id);
            if (!CanManage(id.Owner)) return new(OperationPlanCode.Unauthorized, id);
            if (!Operations.TryGetValue(id, out var operation)) return new(OperationPlanCode.MissingOperation, id);
            if (operation.Status != OperationStatus.Running) return new(OperationPlanCode.IllegalState, id);
            if (operation.Progress is not { } progress || work.Delta < 0 || work.Delta > long.MaxValue - progress.Amount)
                return new(OperationPlanCode.InvalidProgress, id);
            if (work.Unit != progress.Unit) return new(OperationPlanCode.UnitMismatch, id);
            operations[id] = operation with { Progress = progress with { Amount = progress.Amount + work.Delta }, Revision = revision };
        }

        var requestedAllocations = plan.Allocations.Select(x => (x.Operation, x.Resource)).ToHashSet();
        foreach (var change in plan.Changes)
        {
            var id = change.Id;
            if (!id.IsValid || !Enum.IsDefined(change.Transition) || string.IsNullOrWhiteSpace(change.Reason))
                return new(OperationPlanCode.InvalidInput, id);
            if (!CanManage(id.Owner)) return new(OperationPlanCode.Unauthorized, id);
            if (!Operations.ContainsKey(id)) return new(OperationPlanCode.MissingOperation, id);
            var operation = operations[id];
            if (!TryTransition(operation, change, now, out var status, out var refusal))
                return new(refusal, id);

            var held = Allocations.Keys.Where(x => x.Operation == id).OrderBy(x => x.Resource);
            if (status == OperationStatus.Paused)
            {
                foreach (var key in held)
                    if (!requestedAllocations.Contains(key))
                        return new(OperationPlanCode.MissingPauseDisposition, id, key.Resource);
            }
            if (Terminal(status))
                foreach (var key in held)
                    allocations.Remove(key);

            operations[id] = Changed(operation, status, now, revision, change.Reason, cause);
        }

        // 3. 分配只写绝对目标值；暂停不可增加持有，Pending/终态不能持有。
        foreach (var allocation in plan.Allocations)
        {
            var (id, resourceId, amount) = allocation;
            if (!id.IsValid || !resourceId.IsValid || amount.Ticks < 0)
                return new(OperationPlanCode.InvalidInput, id, resourceId);
            if (!CanManage(id.Owner) || !CanManage(resourceId.Owner))
                return new(OperationPlanCode.Unauthorized, id, resourceId);
            if (!operations.TryGetValue(id, out var operation))
                return new(OperationPlanCode.MissingOperation, id, resourceId);
            if (!resources.TryGetValue(resourceId, out var resource))
                return new(OperationPlanCode.MissingResource, id, resourceId);
            if (amount.Unit != resource.Capacity.Unit)
                return new(OperationPlanCode.UnitMismatch, id, resourceId);

            var key = (id, resourceId);
            if (amount.Ticks == 0)
                allocations.Remove(key);
            else if (operation.Status != OperationStatus.Running &&
                     !(operation.Status == OperationStatus.Paused && amount.Ticks <= Allocations.GetValueOrDefault(key)))
                return new(OperationPlanCode.IllegalState, id, resourceId);
            else
                allocations[key] = amount.Ticks;
        }

        // 4. 只验证最终容量。按稳定键报告第一个冲突，逐项扣除而不是累加到溢出。
        var remaining = resources.ToDictionary(x => x.Key, x => x.Value.Capacity.Ticks);
        foreach (var (key, amount) in allocations.OrderBy(x => x.Key.Resource).ThenBy(x => x.Key.Operation))
        {
            if (amount > remaining[key.Resource])
                return new(OperationPlanCode.OverCapacity, key.Operation, key.Resource);
            remaining[key.Resource] -= amount;
        }
        result = new(operations.ToImmutable(), resources.ToImmutable(), allocations.ToImmutable());
        return new(OperationPlanCode.Applied);

        bool CanManage(NamespaceId owner) => owner == caller || grants.Contains(new(caller, owner));
    }

    internal ImmutableArray<ResourceAllocation> GetAllocations(OperationId id) =>
        [.. Allocations.Where(x => x.Key.Operation == id).OrderBy(x => x.Key.Resource).Select(x =>
            new ResourceAllocation(id, x.Key.Resource, new ResourceQuantity(Resources[x.Key.Resource].Capacity.Unit, x.Value)))];

    internal ImmutableArray<ResourceAllocation> GetResourceAllocations(ResourceId id) =>
        Resources.TryGetValue(id, out var resource)
            ? [.. Allocations.Where(x => x.Key.Resource == id).OrderBy(x => x.Key.Operation).Select(x =>
                new ResourceAllocation(x.Key.Operation, id, new ResourceQuantity(resource.Capacity.Unit, x.Value)))]
            : [];

    internal DateTimeOffset CutAtExpiry(DateTimeOffset target)
    {
        foreach (var operation in Operations.Values)
            if (operation.Wait is { } waiting && waiting.ExpiresAt < target)
                target = waiting.ExpiresAt;
        return target;
    }

    internal OperationLedger Advance(DateTimeOffset from, DateTimeOffset to, long revision)
    {
        var elapsed = to - from;
        if (elapsed == TimeSpan.Zero || Operations.Count == 0)
            return this;
        var next = Operations.ToBuilder();
        foreach (var operation in Operations.Values)
        {
            if (operation.Status == OperationStatus.Running)
                next[operation.Id] = operation with { ActiveDuration = operation.ActiveDuration + elapsed, Revision = revision };
            else if (operation.Wait is { } wait && wait.ExpiresAt <= to)
                next[operation.Id] = Changed(operation, OperationStatus.Cancelled, to, revision, "wait_expired", null);
        }
        return this with { Operations = next.ToImmutable() };
    }

    private static bool TryTransition(OperationSnapshot operation, OperationChange change, DateTimeOffset now,
        out OperationStatus status, out OperationPlanCode refusal)
    {
        status = operation.Status;
        refusal = OperationPlanCode.IllegalState;
        switch (change.Transition)
        {
            case OperationTransition.Activate when operation.Status == OperationStatus.Pending && operation.Wait!.ExpiresAt > now:
                status = OperationStatus.Running;
                return true;
            case OperationTransition.Pause when operation.Status == OperationStatus.Running && operation.CanPause:
                status = OperationStatus.Paused;
                return true;
            case OperationTransition.Resume when operation.Status == OperationStatus.Paused:
                status = OperationStatus.Running;
                return true;
            case OperationTransition.Complete when operation.Status == OperationStatus.Running:
                if (!change.CompletionConfirmed || operation.Progress is { Target: { } target } value && value.Amount < target)
                {
                    refusal = OperationPlanCode.InvalidProgress;
                    return false;
                }
                status = OperationStatus.Completed;
                return true;
            case OperationTransition.Cancel when !Terminal(operation.Status):
                status = OperationStatus.Cancelled;
                return true;
            case OperationTransition.Fail when !Terminal(operation.Status):
                status = OperationStatus.Faulted;
                return true;
            default:
                return false;
        }
    }

    private static OperationSnapshot Changed(OperationSnapshot before, OperationStatus status, DateTimeOffset now,
        long revision, string reason, Guid? cause) => before with
    {
        Status = status,
        Wait = null,
        StartedAt = status == OperationStatus.Running ? before.StartedAt ?? now : before.StartedAt,
        EndedAt = Terminal(status) ? now : null,
        Revision = revision,
        LastTransitionAt = now,
        LastReason = reason,
        CausationId = cause
    };

    private static bool Terminal(OperationStatus status) =>
        status is OperationStatus.Completed or OperationStatus.Cancelled or OperationStatus.Faulted;

    private static bool LegalCapacity(ResourceKind kind, long ticks) => ticks >= 0 && (kind != ResourceKind.Exclusive || ticks <= 1);

    private static bool Duplicates<T, TKey>(ImmutableArray<T> entries, Func<T, TKey> key)
    {
        var seen = new HashSet<TKey>();
        return entries.Any(x => !seen.Add(key(x)));
    }
}
