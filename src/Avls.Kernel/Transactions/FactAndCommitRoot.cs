// ============================================================================
// 模块分层：Layer 1 - Transactions（Avls.Kernel.Transactions）
// 文件职责：定义事实坐标 FactCoordinate、已提交隔离事实 CommittedFact、统一提交记录
//           CommitRecord（R10）以及内核唯一原子提交根 CommitRoot。
//           本文件不实现广播订阅、外部投递队列或持久化 Event Store。
// ============================================================================

using System.Collections.Immutable;
using System.Globalization;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;

namespace Avls.Kernel.Transactions;

/// <summary>
/// 表示单条已提交事实在所属运行实例中的唯一确定性坐标 <c>(RuntimeId, Revision, Ordinal)</c>（对应 R10）。
/// </summary>
[KernelProvenImmutable]
public readonly record struct FactCoordinate : IComparable<FactCoordinate>
{
    /// <summary>
    /// 构造事实坐标。
    /// </summary>
    /// <param name="runtimeId">所属运行实例的稳定标识。</param>
    /// <param name="revision">发布该事实的提交版本号。</param>
    /// <param name="ordinal">该事实在所属提交内的从 0 开始顺序编号。</param>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="ordinal"/> 为负时抛出。</exception>
    public FactCoordinate(RuntimeId runtimeId, Revision revision, int ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        RuntimeId = runtimeId;
        Revision = revision;
        Ordinal = ordinal;
    }

    /// <summary>
    /// 获取所属运行实例的诊断标识。
    /// </summary>
    public RuntimeId RuntimeId { get; }

    /// <summary>
    /// 获取发布该事实的提交版本号。
    /// </summary>
    public Revision Revision { get; }

    /// <summary>
    /// 获取该事实在所属提交内的 0 基顺序编号。
    /// </summary>
    public int Ordinal { get; }

    /// <summary>
    /// 按 <c>(RuntimeId, Revision, Ordinal)</c> 顺序比较两条事实坐标。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="FactCoordinate"/>。</param>
    /// <returns>小于 0 表示在前，0 表示相同，大于 0 表示在后。</returns>
    public int CompareTo(FactCoordinate other)
    {
        var runtimeCmp = RuntimeId.CompareTo(other.RuntimeId);
        if (runtimeCmp != 0)
        {
            return runtimeCmp;
        }

        var revCmp = Revision.CompareTo(other.Revision);
        return revCmp != 0 ? revCmp : Ordinal.CompareTo(other.Ordinal);
    }

    /// <summary>
    /// 返回诊断字符串表示。
    /// </summary>
    /// <returns>形如 <c>r{Revision}#{Ordinal}</c> 的文化无关字符串。</returns>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"r{Revision}#{Ordinal}");
}

/// <summary>
/// 保存在事务草稿中的未发布暂存事实；仅当顶层事务原子发布时才赋予 <see cref="FactCoordinate"/> 并对外可见。
/// </summary>
internal sealed class StagedFact
{
    internal StagedFact(
        int factKeyIndex,
        NamespaceId ns,
        SymbolName name,
        ParticipantId issuer,
        object? frozenPayload,
        ValueSlotIsolation isolation)
    {
        FactKeyIndex = factKeyIndex;
        Namespace = ns;
        Name = name;
        Issuer = issuer;
        FrozenPayload = frozenPayload;
        Isolation = isolation;
    }

    internal int FactKeyIndex { get; }
    internal NamespaceId Namespace { get; }
    internal SymbolName Name { get; }
    internal ParticipantId Issuer { get; }
    internal object? FrozenPayload { get; }
    internal ValueSlotIsolation Isolation { get; }

    /// <summary>
    /// 在顶层提交发布阶段分配确定性坐标并转为不可变 <see cref="CommittedFact"/>。
    /// </summary>
    internal CommittedFact ToCommitted(RuntimeId runtimeId, Revision revision, int ordinal) =>
        new(
            new FactCoordinate(runtimeId, revision, ordinal),
            Namespace,
            Name,
            Issuer,
            FrozenPayload,
            Isolation);
}

/// <summary>
/// 表示随权威提交根一并原子发布的不可变事实记录，支持隔离载荷读取。
/// </summary>
/// <remarks>
/// 若事实载荷采用 <see cref="ValueStorageMode.Codec"/> 路径，每次调用 <see cref="ReadPayload{T}"/>
/// 均会从运行时独占字节缓冲区解码出全新独立实例，防止消费者修改返回对象污染其他消费者或历史记录。
/// </remarks>
public sealed class CommittedFact
{
    private readonly object? _frozenPayload;
    private readonly ValueSlotIsolation _isolation;

    internal CommittedFact(
        FactCoordinate coordinate,
        NamespaceId ns,
        SymbolName name,
        ParticipantId issuer,
        object? frozenPayload,
        ValueSlotIsolation isolation)
    {
        Coordinate = coordinate;
        Namespace = ns;
        Name = name;
        Issuer = issuer;
        _frozenPayload = frozenPayload;
        _isolation = isolation;
    }

    /// <summary>
    /// 获取该事实在运行实例内的唯一确定性坐标 <c>(RuntimeId, Revision, Ordinal)</c>。
    /// </summary>
    public FactCoordinate Coordinate { get; }

    /// <summary>
    /// 获取事实键所属的命名空间名称。
    /// </summary>
    public NamespaceId Namespace { get; }

    /// <summary>
    /// 获取事实键的符号名。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取签发该事实的参与者身份句柄。
    /// </summary>
    public ParticipantId Issuer { get; }

    /// <summary>
    /// 获取该事实载荷绑定的准确 CLR 类型。
    /// </summary>
    public Type PayloadType => _isolation.ValueType;

    /// <summary>
    /// 获取该事实载荷采用的隔离存储模式。
    /// </summary>
    public ValueStorageMode StorageMode => _isolation.Mode;

    /// <summary>
    /// 按准确类型读取该事实的隔离载荷。
    /// </summary>
    /// <typeparam name="T">与 <see cref="PayloadType"/> 完全一致的目标 CLR 类型。</typeparam>
    /// <returns>隔离后的载荷实例。</returns>
    /// <exception cref="InvalidOperationException">当 <typeparamref name="T"/> 与注册载荷类型不匹配时抛出。</exception>
    public T ReadPayload<T>() => _isolation.MaterializeAs<T>(_frozenPayload);

    /// <summary>
    /// 尝试按准确类型读取该事实的隔离载荷；若类型不匹配返回 <see langword="false"/>。
    /// </summary>
    /// <typeparam name="T">期望的 CLR 类型。</typeparam>
    /// <param name="payload">匹配时输出隔离后的载荷实例；否则输出 <see langword="default"/>。</param>
    /// <returns>类型匹配则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool TryReadPayload<T>(out T payload)
    {
        if (_isolation is ValueSlotIsolation<T> typed)
        {
            payload = typed.Materialize(_frozenPayload);
            return true;
        }

        payload = default!;
        return false;
    }
}

/// <summary>
/// 标识产生一次权威提交根发布的路径类别，保证全部根发布路径具有统一的 <see cref="CommitRecord"/> 语义（对应 R10）。
/// </summary>
public enum CommitKind
{
    /// <summary>外部命令正式接纳并写入待处理工作索引。</summary>
    Admission = 0,

    /// <summary>到期或即时待处理工作项成功执行并原子结算。</summary>
    WorkExecution = 1,

    /// <summary>待处理工作项正常拒绝且允许终态结算（业务草稿已完整撤销，仅原子移除工作并记录原因）。</summary>
    WorkRejectionSettlement = 2,

    /// <summary>待处理工作项发生故障、冲突或不可自动结算的拒绝，原子迁入阻塞集合保留。</summary>
    WorkFaultBlock = 3,

    /// <summary>经授权的人工恢复入口终态处置并移除一条阻塞工作项。</summary>
    WorkDisposition = 4,

    /// <summary>外部取消入口原子移除一条尚未执行的外部待处理工作项。</summary>
    WorkCancellation = 5,

    /// <summary>逻辑时间正时长区间推进与边界内演化/强制协调原子提交。</summary>
    TimeAdvance = 6,

    /// <summary>阻塞状态下经授权人工单步执行指定修复命令。</summary>
    ManualRecoveryExecution = 7,
}

/// <summary>
/// 描述单次权威提交根发布的完整不可变交接记录（对应 R10）。
/// </summary>
/// <remarks>
/// 每次使 <see cref="Revision"/> 严格递增 1 的根发布都会产生一条 <see cref="CommitRecord"/>。
/// 失败候选与未发布变更（如纯查询、未接纳请求、回滚的边界事务）不会产生提交记录。
/// </remarks>
public sealed class CommitRecord
{
    internal CommitRecord(
        RuntimeId runtimeId,
        Revision revision,
        LogicalInstant previousInstant,
        LogicalInstant instant,
        CommitKind kind,
        WorkId? causeWorkId,
        ImmutableArray<StateKeyId> writtenStates,
        ImmutableArray<WorkId> scheduledWorkIds,
        ImmutableArray<WorkId> cancelledWorkIds,
        ImmutableArray<WorkId> consumedWorkIds,
        ImmutableArray<WorkId> blockedWorkIds,
        ImmutableArray<WorkId> disposedWorkIds,
        ImmutableArray<CommittedFact> facts,
        RejectionReason? rejection = null,
        WorkFailureInfo? failure = null,
        string? dispositionReason = null,
        bool isPureTruncationBoundary = false,
        ImmutableArray<string> boundarySourceTags = default)
    {
        RuntimeId = runtimeId;
        Revision = revision;
        PreviousInstant = previousInstant;
        Instant = instant;
        Kind = kind;
        CauseWorkId = causeWorkId;
        WrittenStates = writtenStates;
        ScheduledWorkIds = scheduledWorkIds;
        CancelledWorkIds = cancelledWorkIds;
        ConsumedWorkIds = consumedWorkIds;
        BlockedWorkIds = blockedWorkIds;
        DisposedWorkIds = disposedWorkIds;
        Facts = facts;
        Rejection = rejection;
        Failure = failure;
        DispositionReason = dispositionReason;
        IsPureTruncationBoundary = isPureTruncationBoundary;
        BoundarySourceTags = boundarySourceTags.IsDefault ? ImmutableArray<string>.Empty : boundarySourceTags;
    }

    /// <summary>获取所属运行实例标识。</summary>
    public RuntimeId RuntimeId { get; }

    /// <summary>获取本次提交发布后的权威版本号。</summary>
    public Revision Revision { get; }

    /// <summary>获取本次提交前的逻辑时刻。</summary>
    public LogicalInstant PreviousInstant { get; }

    /// <summary>获取本次提交发布后的逻辑时刻。</summary>
    public LogicalInstant Instant { get; }

    /// <summary>获取本次根发布的路径类别。</summary>
    public CommitKind Kind { get; }

    /// <summary>获取触发本次提交的直接因果工作身份（时间推进或纯外部根可能为 <see langword="null"/>）。</summary>
    public WorkId? CauseWorkId { get; }

    /// <summary>获取本次提交显式写入的状态键标识列表（按槽位索引升序确定性排列）。</summary>
    public ImmutableArray<StateKeyId> WrittenStates { get; }

    /// <summary>获取本次提交新增的待处理工作身份列表（含外部接纳、事务 <c>Defer</c> 与 R06 派生工作）。</summary>
    public ImmutableArray<WorkId> ScheduledWorkIds { get; }

    /// <summary>获取本次提交取消的待处理工作身份列表。</summary>
    public ImmutableArray<WorkId> CancelledWorkIds { get; }

    /// <summary>获取本次提交成功消费或终态拒绝结算的工作身份列表。</summary>
    public ImmutableArray<WorkId> ConsumedWorkIds { get; }

    /// <summary>获取本次提交转入阻塞集合或更新失败诊断的工作身份列表。</summary>
    public ImmutableArray<WorkId> BlockedWorkIds { get; }

    /// <summary>获取本次提交经人工终态处置移除的阻塞工作身份列表。</summary>
    public ImmutableArray<WorkId> DisposedWorkIds { get; }

    /// <summary>获取本次提交发布的不可变事实记录列表（按 <see cref="FactCoordinate.Ordinal"/> 升序）。</summary>
    public ImmutableArray<CommittedFact> Facts { get; }

    /// <summary>当 <see cref="Kind"/> 为 <see cref="CommitKind.WorkRejectionSettlement"/> 时记录拒绝原因。</summary>
    public RejectionReason? Rejection { get; }

    /// <summary>当 <see cref="Kind"/> 为 <see cref="CommitKind.WorkFaultBlock"/> 时记录失败诊断。</summary>
    public WorkFailureInfo? Failure { get; }

    /// <summary>当 <see cref="Kind"/> 为 <see cref="CommitKind.WorkDisposition"/> 时记录人工处置说明。</summary>
    public string? DispositionReason { get; }

    /// <summary>当 <see cref="Kind"/> 为 <see cref="CommitKind.TimeAdvance"/> 时，指示该边界是否为纯调用目标截断边界。</summary>
    public bool IsPureTruncationBoundary { get; }

    /// <summary>当 <see cref="Kind"/> 为 <see cref="CommitKind.TimeAdvance"/> 时，记录触发该边界的全部确定性来源标签。</summary>
    public ImmutableArray<string> BoundarySourceTags { get; }
}

/// <summary>
/// 内核唯一权威提交根 <c>R = (scope, logicalTime, revision, ownedState, pendingWork, sequenceMetadata, latestFacts)</c>。
/// </summary>
/// <remarks>
/// 本对象一经构造彻底不可变；单逻辑写者通过 <see cref="System.Threading.Volatile.Write{T}(ref T, T)"/> 原子替换当前根引用，
/// 任意外部读者通过 <see cref="System.Threading.Volatile.Read{T}(ref readonly T)"/> 无锁获取一致快照，
/// 保证外部永远只能观察到完整的旧根或完整的新根（不变量 I02、I04、I15）。
/// </remarks>
internal sealed class CommitRoot
{
    internal CommitRoot(
        RuntimeScopeToken scope,
        LogicalInstant now,
        Revision revision,
        long currentMicrostep,
        long sameInstantWorkCount,
        long lastOrderSequence,
        StateStore state,
        PendingWorkIndex pendingWork,
        ImmutableArray<CommittedFact> latestFacts,
        CommitRecord? lastCommit)
    {
        Scope = scope;
        Now = now;
        Revision = revision;
        CurrentMicrostep = currentMicrostep;
        SameInstantWorkCount = sameInstantWorkCount;
        LastOrderSequence = lastOrderSequence;
        State = state;
        PendingWork = pendingWork;
        LatestFacts = latestFacts;
        LastCommit = lastCommit;
    }

    /// <summary>所属运行实例的不可伪造作用域令牌。</summary>
    internal RuntimeScopeToken Scope { get; }

    /// <summary>当前已提交的逻辑时刻。</summary>
    internal LogicalInstant Now { get; }

    /// <summary>当前已提交的权威版本号（初始为 0，每次根变更严格 +1）。</summary>
    internal Revision Revision { get; }

    /// <summary>当前逻辑时刻已进入的微步骤游标（时间严格前进时重置为 0）。</summary>
    internal long CurrentMicrostep { get; }

    /// <summary>当前逻辑时刻已累计执行的工作项数量（跨批次保留，时间严格前进时重置为 0）。</summary>
    internal long SameInstantWorkCount { get; }

    /// <summary>当前已提交的最大逻辑安排序号（候选撤销不产生空洞，始终 checked 递增）。</summary>
    internal long LastOrderSequence { get; }

    /// <summary>不可变持久化状态存储。</summary>
    internal StateStore State { get; }

    /// <summary>不可变持久化有序待处理/阻塞工作索引。</summary>
    internal PendingWorkIndex PendingWork { get; }

    /// <summary>最近一次提交发布的事实投影（仅作便捷读取，不可作为可靠消费唯一来源）。</summary>
    internal ImmutableArray<CommittedFact> LatestFacts { get; }

    /// <summary>最近一次根发布的统一提交记录（初始 Revision 0 时为 <see langword="null"/>）。</summary>
    internal CommitRecord? LastCommit { get; }

    /// <summary>基于当前不可变根创建外部只读 <see cref="StateSnapshot"/>。</summary>
    internal StateSnapshot CreateSnapshot() =>
        new(State, Now, Revision, PendingWork.ActiveCount, PendingWork.BlockedCount);
}
