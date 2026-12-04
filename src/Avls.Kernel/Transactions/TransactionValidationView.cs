// ============================================================================
// 模块分层：Layer 1 - Transactions（Avls.Kernel.Transactions）
// 文件职责：提供带生命周期与线程守卫的只读状态视图 ScopedReadOnlyStateView 及
//           事务校验视图 TransactionValidationView，供局部候选校验器、全局最终约束
//           与 R06 状态变化规则纯只读访问，防止视图逃逸或跨线程误用。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;

namespace Avls.Kernel.Transactions;

/// <summary>
/// 带同步线程与作用域失效守卫的内部只读状态视图，用于约束、查询、预测提供者及状态变化规则。
/// </summary>
/// <remarks>
/// 离开对应同步回调后调用 <see cref="Invalidate"/>；若回调将视图引用逃逸到异步任务或后续回调中并尝试读取，
/// 将触发违规回调（毒化活跃事务）并抛出 <see cref="InvalidOperationException"/>。
/// </remarks>
internal sealed class ScopedReadOnlyStateView : IReadOnlyStateView
{
    private readonly StateStore _store;
    private readonly ParticipantId? _reader;
    private readonly int _ownerThreadId;
    private readonly Action<Exception>? _onViolation;
    private volatile bool _active = true;

    internal ScopedReadOnlyStateView(
        StateStore store,
        LogicalInstant instant,
        Revision revision,
        ParticipantId? reader,
        int ownerThreadId,
        Action<Exception>? onViolation)
    {
        _store = store;
        Instant = instant;
        Revision = revision;
        _reader = reader;
        _ownerThreadId = ownerThreadId;
        _onViolation = onViolation;
    }

    /// <inheritdoc />
    public RuntimeId RuntimeId => _store.Scope.Id;

    /// <inheritdoc />
    public LogicalInstant Instant { get; }

    /// <inheritdoc />
    public Revision Revision { get; }

    /// <summary>使当前临时视图永久失效（仅由所有者线程在 finally 块中调用）。</summary>
    internal void Invalidate() => _active = false;

    private void Guard()
    {
        if (!_active || Environment.CurrentManagedThreadId != _ownerThreadId)
        {
            var error = new InvalidOperationException(
                "Scoped read-only state view is no longer active or was accessed from a different thread.");
            _onViolation?.Invoke(error);
            throw error;
        }
    }

    /// <inheritdoc />
    public T Read<T>(StateKey<T> key)
    {
        Guard();
        return _store.Read(key, _reader);
    }

    /// <inheritdoc />
    public bool TryRead<T>(StateKey<T> key, out T value)
    {
        Guard();
        return _store.TryRead(key, _reader, out value, out _);
    }

    /// <inheritdoc />
    public bool TryRead<T>(StateKey<T> key, out T value, out Revision lastWriteRevision)
    {
        Guard();
        return _store.TryRead(key, _reader, out value, out lastWriteRevision);
    }

    /// <inheritdoc />
    public Revision GetLastWriteRevision<T>(StateKey<T> key)
    {
        Guard();
        if (!_store.TryGetLastWriteRevision(key.Id, _reader, out var revision))
        {
            throw new KeyNotFoundException($"State '{key}' has not been initialized with a value.");
        }

        return revision;
    }

    /// <inheritdoc />
    public bool TryGetLastWriteRevision(StateKeyId key, out Revision revision)
    {
        Guard();
        return _store.TryGetLastWriteRevision(key, _reader, out revision);
    }
}

/// <summary>
/// 提供给局部候选校验器、全局最终约束函数与 R06 状态变化规则的纯只读双版本视图。
/// </summary>
/// <remarks>
/// 本视图只暴露 <see cref="Before"/> 与 <see cref="Current"/> 的隔离只读读取接口及本次草稿显式写入的状态键集合，
/// 不提供任何写入、调度、参与者调用或提交入口；离开对应校验回调后立即失效。
/// </remarks>
public sealed class TransactionValidationView
{
    private readonly ScopedReadOnlyStateView _beforeView;
    private readonly ScopedReadOnlyStateView _currentView;
    private readonly ImmutableSortedSet<int> _writtenSlots;
    private readonly ImmutableArray<StateKeyId> _writtenStates;
    private readonly RuntimeScopeToken _scope;
    private readonly int _ownerThreadId;
    private readonly Action<Exception>? _onViolation;
    private volatile bool _active = true;

    internal TransactionValidationView(
        RuntimeScopeToken scope,
        StateStore beforeStore,
        LogicalInstant beforeInstant,
        Revision beforeRevision,
        StateStore currentStore,
        LogicalInstant currentInstant,
        Revision pendingRevision,
        ImmutableSortedSet<int> writtenSlots,
        int ownerThreadId,
        Action<Exception>? onViolation)
    {
        _scope = scope;
        _writtenSlots = writtenSlots;
        _ownerThreadId = ownerThreadId;
        _onViolation = onViolation;
        BeforeInstant = beforeInstant;
        CurrentInstant = currentInstant;
        PendingRevision = pendingRevision;

        _beforeView = new ScopedReadOnlyStateView(beforeStore, beforeInstant, beforeRevision, reader: null, ownerThreadId, onViolation);
        _currentView = new ScopedReadOnlyStateView(currentStore, currentInstant, pendingRevision, reader: null, ownerThreadId, onViolation);

        if (writtenSlots.IsEmpty)
        {
            _writtenStates = ImmutableArray<StateKeyId>.Empty;
        }
        else
        {
            var builder = ImmutableArray.CreateBuilder<StateKeyId>(writtenSlots.Count);
            foreach (var slot in writtenSlots)
            {
                builder.Add(currentStore.Registry.GetByIndex(slot).KeyId);
            }

            _writtenStates = builder.MoveToImmutable();
        }
    }

    /// <summary>获取所属运行实例标识。</summary>
    public RuntimeId RuntimeId => _scope.Id;

    /// <summary>获取事务开始时的逻辑时刻。</summary>
    public LogicalInstant BeforeInstant { get; }

    /// <summary>获取当前待校验草稿对应的逻辑时刻。</summary>
    public LogicalInstant CurrentInstant { get; }

    /// <summary>获取本次提交若成功将发布的版本号（初始化校验时为 <see cref="Revision.Zero"/>）。</summary>
    public Revision PendingRevision { get; }

    /// <summary>获取事务开始时固定的已提交基线只读视图。</summary>
    /// <exception cref="InvalidOperationException">当视图已失效或跨线程访问时抛出。</exception>
    public IReadOnlyStateView Before
    {
        get
        {
            Guard();
            return _beforeView;
        }
    }

    /// <summary>获取当前待校验草稿的最新暂存只读视图。</summary>
    /// <exception cref="InvalidOperationException">当视图已失效或跨线程访问时抛出。</exception>
    public IReadOnlyStateView Current
    {
        get
        {
            Guard();
            return _currentView;
        }
    }

    /// <summary>获取当前草稿内显式写入过的状态键标识列表（按槽位索引升序确定性排列）。</summary>
    /// <exception cref="InvalidOperationException">当视图已失效或跨线程访问时抛出。</exception>
    public IReadOnlyList<StateKeyId> WrittenStates
    {
        get
        {
            Guard();
            return _writtenStates;
        }
    }

    /// <summary>
    /// 判断指定强类型状态键在当前草稿中是否被显式写入过（含同值写入）。
    /// </summary>
    /// <typeparam name="T">状态的准确 CLR 类型。</typeparam>
    /// <param name="key">属于当前运行实例的有效状态键。</param>
    /// <returns>若在当前草稿中执行过显式写入则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    /// <exception cref="InvalidOperationException">当视图已失效、跨线程访问或状态键无效/跨实例时抛出。</exception>
    public bool WasWritten<T>(StateKey<T> key)
    {
        Guard();
        if (!key.BelongsTo(_scope))
        {
            throw new InvalidOperationException($"StateKey '{key}' is uninitialized or belongs to another runtime.");
        }

        return _writtenSlots.Contains(key.SlotIndex);
    }

    /// <summary>使当前校验视图及其内嵌的 Before/Current 视图永久失效。</summary>
    internal void Invalidate()
    {
        _active = false;
        _beforeView.Invalidate();
        _currentView.Invalidate();
    }

    private void Guard()
    {
        if (!_active || Environment.CurrentManagedThreadId != _ownerThreadId)
        {
            var error = new InvalidOperationException(
                "TransactionValidationView is no longer active or was accessed from a different thread.");
            _onViolation?.Invoke(error);
            throw error;
        }
    }
}

/// <summary>
/// 表示在运行时装配期注册的全局最终约束校验委托（纯只读、短时、确定性顺序执行）。
/// </summary>
/// <param name="view">仅在本次约束调用期间有效的双版本只读视图。</param>
/// <returns>满足约束时返回 <see cref="ValidationResult.Valid"/>；否则返回携带诊断原因的拒绝结果。</returns>
public delegate ValidationResult FinalConstraintHandler(TransactionValidationView view);

/// <summary>
/// 表示由调用方在显式试探候选（<c>TryCandidate</c>）中提供的可选纯局部校验委托（对应 R03）。
/// </summary>
/// <param name="view">仅在本次局部校验期间有效的双版本只读视图。</param>
/// <returns>满足局部条件时返回 <see cref="ValidationResult.Valid"/>；否则返回携带诊断原因的拒绝结果。</returns>
public delegate ValidationResult LocalCandidateValidator(TransactionValidationView view);

/// <summary>
/// 封装已注册全局最终约束的确定性排序元数据与委托引用。
/// </summary>
internal sealed class FinalConstraintEntry
{
    internal FinalConstraintEntry(int order, int registrationIndex, SymbolName name, FinalConstraintHandler handler)
    {
        Order = order;
        RegistrationIndex = registrationIndex;
        Name = name;
        Handler = handler;
    }

    /// <summary>显式声明的校验阶段顺序（升序执行）。</summary>
    internal int Order { get; }

    /// <summary>装配期注册序号（用于打破相同 <see cref="Order"/> 的平局）。</summary>
    internal int RegistrationIndex { get; }

    /// <summary>约束的可读诊断符号名。</summary>
    internal SymbolName Name { get; }

    /// <summary>纯只读约束委托。</summary>
    internal FinalConstraintHandler Handler { get; }
}
