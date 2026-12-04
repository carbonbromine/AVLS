// ============================================================================
// 模块分层：Layer 1 - Transactions（Avls.Kernel.Transactions）
// 文件职责：实现随事务草稿原子提交/回滚的持久化有序工作索引 PendingWorkIndex（R08），
//           同时维护活跃待处理工作与阻塞待恢复工作的双索引一致性，不建立第二可变调度权威。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;

namespace Avls.Kernel.Transactions;

/// <summary>
/// 记录导致工作项进入阻塞状态或重试失败的不可变诊断信息。
/// </summary>
/// <remarks>
/// 用于 <see cref="PendingWorkDescriptor.LastFailure"/> 与 <see cref="CommitRecord.Failure"/>，
/// 不包含可变异常对象引用，确保外部快照与诊断回执完全隔离。
/// </remarks>
public sealed record WorkFailureInfo
{
    /// <summary>
    /// 构造工作项失败诊断记录。
    /// </summary>
    /// <param name="category">失败分类（如 <c>Fault</c>、<c>Rejected</c>、<c>Conflict</c>、<c>BudgetExhausted</c>、<c>Overflow</c>）。</param>
    /// <param name="code">稳定的机器可读错误码。</param>
    /// <param name="message">人类可读的错误说明。</param>
    /// <param name="exceptionType">若由异常引发，记录异常类型全名；否则为 <see langword="null"/>。</param>
    /// <param name="failedAtRevision">失败发生时的基线提交版本。</param>
    /// <param name="failedAtInstant">失败发生时的逻辑时刻。</param>
    /// <param name="attemptCount">截至本次失败的累计尝试次数（&gt;= 1）。</param>
    public WorkFailureInfo(
        string category,
        string code,
        string message,
        string? exceptionType,
        Revision failedAtRevision,
        LogicalInstant failedAtInstant,
        int attemptCount)
    {
        Category = category;
        Code = code;
        Message = message;
        ExceptionType = exceptionType;
        FailedAtRevision = failedAtRevision;
        FailedAtInstant = failedAtInstant;
        AttemptCount = attemptCount;
    }

    /// <summary>
    /// 获取失败大类标识。
    /// </summary>
    public string Category { get; }

    /// <summary>
    /// 获取稳定的机器可读错误码。
    /// </summary>
    public string Code { get; }

    /// <summary>
    /// 获取诊断消息文本。
    /// </summary>
    public string Message { get; }

    /// <summary>
    /// 获取引发故障的 CLR 异常类型全名（若非异常触发则为 <see langword="null"/>）。
    /// </summary>
    public string? ExceptionType { get; }

    /// <summary>
    /// 获取失败发生时的基线提交版本号。
    /// </summary>
    public Revision FailedAtRevision { get; }

    /// <summary>
    /// 获取失败发生时的逻辑时刻。
    /// </summary>
    public LogicalInstant FailedAtInstant { get; }

    /// <summary>
    /// 获取累计执行尝试次数。
    /// </summary>
    public int AttemptCount { get; }
}

/// <summary>
/// 供外部诊断读取的不可变待处理/阻塞工作项元数据投影（不暴露内部已冻结载荷缓冲区）。
/// </summary>
public sealed record PendingWorkDescriptor
{
    /// <summary>
    /// 构造工作项只读元数据投影。
    /// </summary>
    /// <param name="id">运行实例内永不复用的工作身份。</param>
    /// <param name="operation">目标操作窄令牌。</param>
    /// <param name="orderKey">决定执行先后顺序的逻辑排序键。</param>
    /// <param name="causeWorkId">直接因果父工作身份；外部根输入为 <see langword="null"/>。</param>
    /// <param name="issuer">工作发行主体。</param>
    /// <param name="attemptCount">已累计执行的尝试次数。</param>
    /// <param name="isBlocked">是否处于等待显式恢复的阻塞状态。</param>
    /// <param name="lastFailure">最近一次失败的诊断信息（未失败时为 <see langword="null"/>）。</param>
    public PendingWorkDescriptor(
        WorkId id,
        OperationToken operation,
        WorkOrderKey orderKey,
        WorkId? causeWorkId,
        WorkIssuer issuer,
        int attemptCount,
        bool isBlocked,
        WorkFailureInfo? lastFailure)
    {
        Id = id;
        Operation = operation;
        OrderKey = orderKey;
        CauseWorkId = causeWorkId;
        Issuer = issuer;
        AttemptCount = attemptCount;
        IsBlocked = isBlocked;
        LastFailure = lastFailure;
    }

    /// <summary>
    /// 获取永不复用的工作身份。
    /// </summary>
    public WorkId Id { get; }

    /// <summary>
    /// 获取目标命令操作令牌。
    /// </summary>
    public OperationToken Operation { get; }

    /// <summary>
    /// 获取逻辑排序键 <c>(EffectiveAt, Microstep, OrderSequence)</c>。
    /// </summary>
    public WorkOrderKey OrderKey { get; }

    /// <summary>
    /// 获取直接因果父工作身份；外部根输入为 <see langword="null"/>。
    /// </summary>
    public WorkId? CauseWorkId { get; }

    /// <summary>
    /// 获取发行主体（用于取消权限与审计追踪）。
    /// </summary>
    public WorkIssuer Issuer { get; }

    /// <summary>
    /// 获取已尝试执行次数。
    /// </summary>
    public int AttemptCount { get; }

    /// <summary>
    /// 获取一个值，指示该工作项是否处于阻塞待恢复集合中。
    /// </summary>
    public bool IsBlocked { get; }

    /// <summary>
    /// 获取最近一次失败的诊断信息；活跃未失败项为 <see langword="null"/>。
    /// </summary>
    public WorkFailureInfo? LastFailure { get; }
}

/// <summary>
/// 保存在 <see cref="PendingWorkIndex"/> 中的内部不可变工作记录，持有已冻结的载荷表示。
/// </summary>
internal sealed class PendingWorkEntry
{
    internal PendingWorkEntry(
        WorkId id,
        OperationToken operation,
        object? frozenPayload,
        WorkOrderKey orderKey,
        WorkId? causeWorkId,
        WorkIssuer issuer,
        ImmutableArray<StatePrecondition> preconditions,
        CommandRejectionDisposition defaultRejectionDisposition,
        bool allowManualExecutionWhenBlocked,
        int attemptCount = 0,
        WorkFailureInfo? lastFailure = null)
    {
        Id = id;
        Operation = operation;
        FrozenPayload = frozenPayload;
        OrderKey = orderKey;
        CauseWorkId = causeWorkId;
        Issuer = issuer;
        Preconditions = preconditions;
        DefaultRejectionDisposition = defaultRejectionDisposition;
        AllowManualExecutionWhenBlocked = allowManualExecutionWhenBlocked;
        AttemptCount = attemptCount;
        LastFailure = lastFailure;
    }

    /// <summary>永不复用的防 ABA 工作身份。</summary>
    internal WorkId Id { get; }

    /// <summary>目标命令操作令牌。</summary>
    internal OperationToken Operation { get; }

    /// <summary>已通过 Direct 或 Codec 冻结的载荷内部表示，运行期只读。</summary>
    internal object? FrozenPayload { get; }

    /// <summary>独立于 <see cref="Id"/> 的确定性逻辑排序键。</summary>
    internal WorkOrderKey OrderKey { get; }

    /// <summary>直接因果父工作身份（外部根输入为 <see langword="null"/>）。</summary>
    internal WorkId? CauseWorkId { get; }

    /// <summary>发行主体信息（决定取消权限）。</summary>
    internal WorkIssuer Issuer { get; }

    /// <summary>局部状态版本前提列表（空表示无局部版本前提）。</summary>
    internal ImmutableArray<StatePrecondition> Preconditions { get; }

    /// <summary>命令注册时的默认正常拒绝处置策略。</summary>
    internal CommandRejectionDisposition DefaultRejectionDisposition { get; }

    /// <summary>是否允许在运行时处于 Blocked 状态时由人工显式触发单步执行（用于纯状态修复）。</summary>
    internal bool AllowManualExecutionWhenBlocked { get; }

    /// <summary>累计尝试执行次数。</summary>
    internal int AttemptCount { get; }

    /// <summary>最近一次失败诊断。</summary>
    internal WorkFailureInfo? LastFailure { get; }

    /// <summary>返回更新了失败诊断与尝试次数的新不可变记录。</summary>
    internal PendingWorkEntry WithFailure(WorkFailureInfo failure) =>
        new(
            Id,
            Operation,
            FrozenPayload,
            OrderKey,
            CauseWorkId,
            Issuer,
            Preconditions,
            DefaultRejectionDisposition,
            AllowManualExecutionWhenBlocked,
            failure.AttemptCount,
            failure);

    /// <summary>生成不含内部载荷缓冲区的只读诊断投影。</summary>
    internal PendingWorkDescriptor ToDescriptor(bool isBlocked) =>
        new(Id, Operation, OrderKey, CauseWorkId, Issuer, AttemptCount, isBlocked, LastFailure);
}

/// <summary>
/// 事务化不可变持久化有序工作索引（对应 R08）。
/// </summary>
/// <remarks>
/// <para>
/// 同时维护两对严格一致的不可变映射：
/// 活跃集合 <c>(ById, OrderedActive)</c> 与阻塞集合 <c>(BlockedById, OrderedBlocked)</c>。
/// </para>
/// <para>
/// 不变量：
/// 1) <c>ById.Count == OrderedActive.Count</c>，且每个活跃项的 <c>(Id, OrderKey)</c> 在两张表中一一对应；
/// 2) <c>BlockedById.Count == OrderedBlocked.Count</c>，且活跃与阻塞集合键严格不相交；
/// 3) 新增、取消、消费、阻塞与窥视最早到期项均为 O(log N)，草稿分叉与合并为 O(1)，
///    不再于每次挑选下一项时对全量待处理集合重新排序。
/// </para>
/// </remarks>
internal sealed class PendingWorkIndex
{
    /// <summary>
    /// 共享的空索引实例（完全不可变，无任何可变状态）。
    /// </summary>
    internal static readonly PendingWorkIndex Empty = new(
        ImmutableDictionary<WorkId, PendingWorkEntry>.Empty,
        ImmutableSortedDictionary<WorkOrderKey, WorkId>.Empty,
        ImmutableDictionary<WorkId, PendingWorkEntry>.Empty,
        ImmutableSortedDictionary<WorkOrderKey, WorkId>.Empty);

    private readonly ImmutableDictionary<WorkId, PendingWorkEntry> _byId;
    private readonly ImmutableSortedDictionary<WorkOrderKey, WorkId> _orderedActive;
    private readonly ImmutableDictionary<WorkId, PendingWorkEntry> _blockedById;
    private readonly ImmutableSortedDictionary<WorkOrderKey, WorkId> _orderedBlocked;

    private PendingWorkIndex(
        ImmutableDictionary<WorkId, PendingWorkEntry> byId,
        ImmutableSortedDictionary<WorkOrderKey, WorkId> orderedActive,
        ImmutableDictionary<WorkId, PendingWorkEntry> blockedById,
        ImmutableSortedDictionary<WorkOrderKey, WorkId> orderedBlocked)
    {
        _byId = byId;
        _orderedActive = orderedActive;
        _blockedById = blockedById;
        _orderedBlocked = orderedBlocked;
    }

    /// <summary>当前活跃待处理工作数量。</summary>
    internal int ActiveCount => _byId.Count;

    /// <summary>当前阻塞待恢复工作数量。</summary>
    internal int BlockedCount => _blockedById.Count;

    /// <summary>活跃与阻塞工作总数量（共同计入 <c>MaxPendingWork</c> 防止阻塞项无界堆积）。</summary>
    internal int TotalCount => checked(_byId.Count + _blockedById.Count);

    /// <summary>按 <see cref="WorkId"/> 在 O(log N) 内查询活跃待处理项。</summary>
    internal bool TryGetActive(WorkId id, out PendingWorkEntry entry) => _byId.TryGetValue(id, out entry!);

    /// <summary>按 <see cref="WorkId"/> 在 O(log N) 内查询阻塞待恢复项。</summary>
    internal bool TryGetBlocked(WorkId id, out PendingWorkEntry entry) => _blockedById.TryGetValue(id, out entry!);

    /// <summary>
    /// 原子新增一条活跃待处理工作项到双索引中；若 <see cref="WorkId"/> 或 <see cref="WorkOrderKey"/> 冲突则抛出异常。
    /// </summary>
    internal PendingWorkIndex AddActive(PendingWorkEntry entry)
    {
        // 1. 防御性校验身份未在活跃或阻塞集合中重复出现（配合单调 IssuanceSerial 形成双保险）。
        if (_byId.ContainsKey(entry.Id) || _blockedById.ContainsKey(entry.Id))
        {
            throw new InvalidOperationException($"Duplicate WorkId detected in PendingWorkIndex: {entry.Id}.");
        }

        // 2. 同步写入主映射与有序索引，返回全新不可变实例，旧实例保持完整。
        var nextById = _byId.Add(entry.Id, entry);
        var nextOrdered = _orderedActive.Add(entry.OrderKey, entry.Id);
        return new PendingWorkIndex(nextById, nextOrdered, _blockedById, _orderedBlocked);
    }

    /// <summary>
    /// 尝试从活跃双索引中原子移除指定 <see cref="WorkId"/>；若不存在返回原索引与 <see langword="false"/>。
    /// </summary>
    internal bool TryRemoveActive(WorkId id, out PendingWorkEntry removed, out PendingWorkIndex updated)
    {
        if (!_byId.TryGetValue(id, out removed!))
        {
            updated = this;
            return false;
        }

        var nextById = _byId.Remove(id);
        var nextOrdered = _orderedActive.Remove(removed.OrderKey);
        updated = new PendingWorkIndex(nextById, nextOrdered, _blockedById, _orderedBlocked);
        return true;
    }

    /// <summary>
    /// 将指定活跃工作项原子迁入阻塞集合并附加最新失败诊断（用于故障或需恢复的拒绝结算）。
    /// </summary>
    internal PendingWorkIndex MoveActiveToBlocked(WorkId id, WorkFailureInfo failure)
    {
        if (!_byId.TryGetValue(id, out var existing))
        {
            throw new InvalidOperationException($"Cannot block work '{id}' because it is not in the active index.");
        }

        var blockedEntry = existing.WithFailure(failure);
        var nextById = _byId.Remove(id);
        var nextOrderedActive = _orderedActive.Remove(existing.OrderKey);
        var nextBlockedById = _blockedById.Add(id, blockedEntry);
        var nextOrderedBlocked = _orderedBlocked.Add(blockedEntry.OrderKey, id);
        return new PendingWorkIndex(nextById, nextOrderedActive, nextBlockedById, nextOrderedBlocked);
    }

    /// <summary>
    /// 更新阻塞集合中既有工作项的失败诊断与尝试次数（用于重试再次失败时）。
    /// </summary>
    internal PendingWorkIndex UpdateBlockedFailure(WorkId id, WorkFailureInfo failure)
    {
        if (!_blockedById.TryGetValue(id, out var existing))
        {
            throw new InvalidOperationException($"Cannot update blocked work '{id}' because it is not in the blocked index.");
        }

        var updatedEntry = existing.WithFailure(failure);
        var nextBlockedById = _blockedById.SetItem(id, updatedEntry);
        return new PendingWorkIndex(_byId, _orderedActive, nextBlockedById, _orderedBlocked);
    }

    /// <summary>
    /// 尝试从阻塞双索引中原子移除指定 <see cref="WorkId"/>（用于重试成功或授权终态处置）。
    /// </summary>
    internal bool TryRemoveBlocked(WorkId id, out PendingWorkEntry removed, out PendingWorkIndex updated)
    {
        if (!_blockedById.TryGetValue(id, out removed!))
        {
            updated = this;
            return false;
        }

        var nextBlockedById = _blockedById.Remove(id);
        var nextOrderedBlocked = _orderedBlocked.Remove(removed.OrderKey);
        updated = new PendingWorkIndex(_byId, _orderedActive, nextBlockedById, nextOrderedBlocked);
        return true;
    }

    /// <summary>
    /// 在 O(log N) 内窥视逻辑顺序最早的活跃待处理工作项（仅遍历有序树最左链，不触发全量排序或数组分配）。
    /// </summary>
    internal bool TryPeekEarliestActive(out PendingWorkEntry entry)
    {
        if (_orderedActive.IsEmpty)
        {
            entry = null!;
            return false;
        }

        using var enumerator = _orderedActive.GetEnumerator();
        if (enumerator.MoveNext())
        {
            entry = _byId[enumerator.Current.Value];
            return true;
        }

        entry = null!;
        return false;
    }

    /// <summary>
    /// 在 O(log N) 内窥视在 <paramref name="now"/> 时刻或之前到期的最早活跃工作项。
    /// </summary>
    internal bool TryPeekEarliestDueActive(LogicalInstant now, out PendingWorkEntry entry)
    {
        if (TryPeekEarliestActive(out var earliest) && earliest.OrderKey.EffectiveAt <= now)
        {
            entry = earliest;
            return true;
        }

        entry = null!;
        return false;
    }

    /// <summary>
    /// 收集所有在 <paramref name="instant"/> 恰好到期的不重复操作令牌（按确定性执行顺序）。
    /// 仅扫描树中最早且 <c>EffectiveAt == instant</c> 的前缀节点，避免扫描整个未来队列。
    /// </summary>
    internal ImmutableArray<OperationToken> CollectDueOperationsAtEarliest(LogicalInstant instant)
    {
        if (_orderedActive.IsEmpty)
        {
            return ImmutableArray<OperationToken>.Empty;
        }

        ImmutableArray<OperationToken>.Builder? builder = null;
        HashSet<OperationToken>? seen = null;

        foreach (var pair in _orderedActive)
        {
            if (pair.Key.EffectiveAt < instant)
            {
                continue;
            }

            if (pair.Key.EffectiveAt > instant)
            {
                break;
            }

            var op = _byId[pair.Value].Operation;
            seen ??= [];
            if (seen.Add(op))
            {
                builder ??= ImmutableArray.CreateBuilder<OperationToken>();
                builder.Add(op);
            }
        }

        return builder is null ? ImmutableArray<OperationToken>.Empty : builder.ToImmutable();
    }

    /// <summary>
    /// 生成活跃待处理工作的全量有序诊断投影（O(N)，与热路径 <see cref="TryPeekEarliestActive"/> 严格分离）。
    /// </summary>
    internal ImmutableArray<PendingWorkDescriptor> GetActiveOrderedProjection()
    {
        if (_orderedActive.IsEmpty)
        {
            return ImmutableArray<PendingWorkDescriptor>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<PendingWorkDescriptor>(_orderedActive.Count);
        foreach (var pair in _orderedActive)
        {
            builder.Add(_byId[pair.Value].ToDescriptor(isBlocked: false));
        }

        return builder.MoveToImmutable();
    }

    /// <summary>
    /// 生成阻塞待恢复工作的全量有序诊断投影。
    /// </summary>
    internal ImmutableArray<PendingWorkDescriptor> GetBlockedOrderedProjection()
    {
        if (_orderedBlocked.IsEmpty)
        {
            return ImmutableArray<PendingWorkDescriptor>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<PendingWorkDescriptor>(_orderedBlocked.Count);
        foreach (var pair in _orderedBlocked)
        {
            builder.Add(_blockedById[pair.Value].ToDescriptor(isBlocked: true));
        }

        return builder.MoveToImmutable();
    }

    /// <summary>
    /// 仅供内部验收测试核查双索引严格一致性不变式（活跃与阻塞表计数、键值双向匹配且互不相交）。
    /// </summary>
    internal bool VerifyConsistency(out string error)
    {
        if (_byId.Count != _orderedActive.Count)
        {
            error = $"Active count mismatch: ById={_byId.Count}, Ordered={_orderedActive.Count}.";
            return false;
        }

        foreach (var (id, entry) in _byId)
        {
            if (!_orderedActive.TryGetValue(entry.OrderKey, out var mappedId) || !mappedId.Equals(id))
            {
                error = $"Active entry '{id}' missing or mismatched in OrderedActive for key {entry.OrderKey}.";
                return false;
            }

            if (_blockedById.ContainsKey(id))
            {
                error = $"Work '{id}' appears in both active and blocked maps.";
                return false;
            }
        }

        if (_blockedById.Count != _orderedBlocked.Count)
        {
            error = $"Blocked count mismatch: BlockedById={_blockedById.Count}, OrderedBlocked={_orderedBlocked.Count}.";
            return false;
        }

        foreach (var (id, entry) in _blockedById)
        {
            if (!_orderedBlocked.TryGetValue(entry.OrderKey, out var mappedId) || !mappedId.Equals(id))
            {
                error = $"Blocked entry '{id}' missing or mismatched in OrderedBlocked for key {entry.OrderKey}.";
                return false;
            }
        }

        error = string.Empty;
        return true;
    }
}
