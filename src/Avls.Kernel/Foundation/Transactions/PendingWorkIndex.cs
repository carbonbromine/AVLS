// ============================================================================
// 模块分层：K0 - Foundation.Transactions（Avls.Kernel.Foundation.Transactions）
// 文件职责：实现持久不可变待处理工作双索引 PendingWorkIndex（零取消墓碑物理删除），
//           提供 O(1) 草稿分叉、O(log N) 增删及按 (DueAt, OrderSequence) 严格 FIFO 读取。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Foundation.Transactions;

/// <summary>
/// 表示存储在待处理工作索引中的单条不可变内部工作项记录。
/// </summary>
internal sealed class PendingWorkEntry
{
    internal PendingWorkEntry(
        WorkId id,
        TransactionHandle transaction,
        EncodedValue args,
        WorkOrderKey orderKey,
        WorkIssuer issuer,
        RejectionPolicy rejectionPolicy,
        WorkId? causeWorkId,
        bool isImmediateExecute = false)
    {
        Id = id;
        Transaction = transaction;
        Args = args ?? throw new ArgumentNullException(nameof(args));
        OrderKey = orderKey;
        Issuer = issuer;
        RejectionPolicy = rejectionPolicy;
        CauseWorkId = causeWorkId;
        IsImmediateExecute = isImmediateExecute;
    }

    internal WorkId Id { get; }

    internal TransactionHandle Transaction { get; }

    internal EncodedValue Args { get; }

    internal WorkOrderKey OrderKey { get; }

    internal WorkIssuer Issuer { get; }

    internal RejectionPolicy RejectionPolicy { get; }

    internal WorkId? CauseWorkId { get; }

    internal bool IsImmediateExecute { get; }

    internal PendingWorkDescriptor ToDescriptor() =>
        new(
            Id,
            Transaction,
            OrderKey.DueAt,
            OrderKey.OrderSequence,
            Issuer,
            RejectionPolicy,
            CauseWorkId);
}

/// <summary>
/// 面向外部诊断与测试验证公开的待处理工作不可变摘要（不暴露内部已冻结参数载荷）。
/// </summary>
/// <param name="Id">永不复用的工作实例身份。</param>
/// <param name="Transaction">目标事务的非泛型窄标识。</param>
/// <param name="DueAt">预定到期执行的逻辑时刻。</param>
/// <param name="OrderSequence">同刻工作 FIFO 排序序号。</param>
/// <param name="Issuer">签发该工作项的来源与所有者。</param>
/// <param name="RejectionPolicy">显式业务拒绝时的消费或故障策略。</param>
/// <param name="CauseWorkId">若由另一工作内部派生，对应的上游工作身份。</param>
public sealed record PendingWorkDescriptor(
    WorkId Id,
    TransactionHandle Transaction,
    LogicalInstant DueAt,
    long OrderSequence,
    WorkIssuer Issuer,
    RejectionPolicy RejectionPolicy,
    WorkId? CauseWorkId);

/// <summary>
/// 基于持久化不可变字典与有序字典实现的待处理工作双索引，支持无墓碑物理删除与确定性 FIFO 序。
/// </summary>
/// <remarks>
/// 依 R3 决策 D03 与 D08：不维护独立微步优先级维度，也不保留分离的阻塞子队列；
/// 故障工作项直接留在 <see cref="PendingWorkIndex"/> 原 FIFO 队首，由运行时停机保护阻断后续推进。
/// </remarks>
internal sealed class PendingWorkIndex
{
    private readonly RuntimeScopeToken _scope;
    private readonly ImmutableDictionary<WorkId, PendingWorkEntry> _byId;
    private readonly ImmutableSortedDictionary<WorkOrderKey, WorkId> _ordered;

    private PendingWorkIndex(
        RuntimeScopeToken scope,
        ImmutableDictionary<WorkId, PendingWorkEntry> byId,
        ImmutableSortedDictionary<WorkOrderKey, WorkId> ordered)
    {
        _scope = scope;
        _byId = byId;
        _ordered = ordered;
    }

    internal static PendingWorkIndex Empty(RuntimeScopeToken scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new PendingWorkIndex(
            scope,
            ImmutableDictionary<WorkId, PendingWorkEntry>.Empty,
            ImmutableSortedDictionary<WorkOrderKey, WorkId>.Empty);
    }

    internal int Count => _byId.Count;

    /// <summary>
    /// 添加新工作项并返回更新后的新索引实例；校验作用域、身份唯一性与排序键唯一性。
    /// </summary>
    internal PendingWorkIndex Add(PendingWorkEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (!entry.Id.IsValid || !ReferenceEquals(entry.Id.Scope, _scope))
        {
            throw new ArgumentException("PendingWorkEntry WorkId belongs to an invalid or foreign runtime scope.", nameof(entry));
        }

        if (!entry.OrderKey.IsValid)
        {
            throw new ArgumentException("PendingWorkEntry WorkOrderKey must be valid.", nameof(entry));
        }

        if (_byId.ContainsKey(entry.Id))
        {
            throw new InvalidOperationException($"Duplicate WorkId '{entry.Id}' detected in PendingWorkIndex.");
        }

        if (_ordered.ContainsKey(entry.OrderKey))
        {
            throw new InvalidOperationException($"Duplicate WorkOrderKey '{entry.OrderKey}' detected in PendingWorkIndex.");
        }

        return new PendingWorkIndex(
            _scope,
            _byId.Add(entry.Id, entry),
            _ordered.Add(entry.OrderKey, entry.Id));
    }

    /// <summary>
    /// 物理删除指定 <see cref="WorkId"/> 对应的工作项（零墓碑残留）；若不存在则返回 <see langword="false"/>。
    /// </summary>
    internal bool TryRemove(WorkId workId, out PendingWorkEntry? removed, out PendingWorkIndex updated)
    {
        if (!workId.IsValid || !ReferenceEquals(workId.Scope, _scope) || !_byId.TryGetValue(workId, out removed))
        {
            removed = null;
            updated = this;
            return false;
        }

        // 同时从主键索引与有序索引物理移除，避免取消后遗留无效墓碑导致内存与遍历开销无界增长。
        updated = new PendingWorkIndex(
            _scope,
            _byId.Remove(workId),
            _ordered.Remove(removed.OrderKey));
        return true;
    }

    internal bool TryGet(WorkId workId, out PendingWorkEntry? entry)
    {
        if (!workId.IsValid || !ReferenceEquals(workId.Scope, _scope))
        {
            entry = null;
            return false;
        }

        return _byId.TryGetValue(workId, out entry);
    }

    /// <summary>
    /// 窥视全局最早（按 <see cref="WorkOrderKey"/> 升序）的待处理工作项，不从索引中移除。
    /// </summary>
    internal bool TryPeekEarliest(out PendingWorkEntry? earliest)
    {
        foreach (var pair in _ordered)
        {
            earliest = _byId[pair.Value];
            return true;
        }

        earliest = null;
        return false;
    }

    /// <summary>统计给定时刻仍到期的工作，仅用于驱动受阻时从同一不可变根提取诊断。</summary>
    /// <remarks>
    /// 排序键先比较到期时刻，首条未来记录之后不可能再有到期项。遍历不构建描述符或工作列表，
    /// 成本随到期前缀长度增长，计数上限为索引自身的项数。
    /// </remarks>
    internal int CountDue(LogicalInstant now)
    {
        int count = 0;
        foreach (var pair in _ordered)
        {
            if (pair.Key.DueAt > now) break;
            count++;
        }
        return count;
    }

    /// <summary>
    /// 窥视当前时刻 <paramref name="now"/> 已到期（<c>DueAt &lt;= now</c>）的 FIFO 首项。
    /// </summary>
    internal bool TryPeekEarliestDue(LogicalInstant now, out PendingWorkEntry? earliestDue)
    {
        if (TryPeekEarliest(out var candidate) && candidate!.OrderKey.DueAt <= now)
        {
            earliestDue = candidate;
            return true;
        }

        earliestDue = null;
        return false;
    }

    /// <summary>
    /// 按确定性执行顺序导出当前待处理工作的只读摘要列表。
    /// </summary>
    internal IReadOnlyList<PendingWorkDescriptor> SnapshotDescriptors()
    {
        if (_ordered.Count == 0)
        {
            return Array.Empty<PendingWorkDescriptor>();
        }

        var list = new List<PendingWorkDescriptor>(_ordered.Count);
        foreach (var pair in _ordered)
        {
            list.Add(_byId[pair.Value].ToDescriptor());
        }

        return list;
    }

    /// <summary>
    /// 内部结构一致性自检，验证双索引元素个数与双向映射完全吻合。
    /// </summary>
    internal bool VerifyConsistency(out string error)
    {
        if (_byId.Count != _ordered.Count)
        {
            error = $"PendingWorkIndex count mismatch: byId={_byId.Count}, ordered={_ordered.Count}.";
            return false;
        }

        foreach (var pair in _ordered)
        {
            if (!_byId.TryGetValue(pair.Value, out var entry))
            {
                error = $"Ordered entry points to missing WorkId '{pair.Value}'.";
                return false;
            }

            if (!entry.OrderKey.Equals(pair.Key) || !entry.Id.Equals(pair.Value))
            {
                error = $"Ordered key '{pair.Key}' mismatches entry '{entry.Id}' / '{entry.OrderKey}'.";
                return false;
            }
        }

        foreach (var entry in _byId.Values)
        {
            if (!_ordered.TryGetValue(entry.OrderKey, out var orderedId) || !orderedId.Equals(entry.Id))
            {
                error = $"ById entry '{entry.Id}' missing or mismatched in ordered index.";
                return false;
            }
        }

        error = string.Empty;
        return true;
    }
}
