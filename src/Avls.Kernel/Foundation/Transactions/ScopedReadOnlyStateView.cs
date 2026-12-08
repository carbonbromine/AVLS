// ============================================================================
// 模块分层：K0 - Foundation.Transactions（Avls.Kernel.Foundation.Transactions）
// 文件职责：实现带作用域失效与线程归属防线的受限只读状态视图 ScopedReadOnlyStateView，
//           用于纯预测器与纯最终约束视图，任何越界/失效/越权访问在抛出前即触发故障回调。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;

namespace Avls.Kernel.Foundation.Transactions;

/// <summary>
/// 绑定生命周期开关与创建线程 ID 的受限 <see cref="IReadOnlyStateView"/> 实现，防止回调保存并泄漏视图引用。
/// </summary>
internal sealed class ScopedReadOnlyStateView : IReadOnlyStateView
{
    private readonly RuntimeScopeToken _scope;
    private readonly StateStore _store;
    private readonly OwnerId? _reader;
    private readonly int _ownerThreadId;
    private readonly Action<string>? _onViolation;
    private bool _invalidated;

    internal ScopedReadOnlyStateView(
        RuntimeScopeToken scope,
        LogicalInstant now,
        Revision revision,
        StateStore store,
        OwnerId? reader,
        int ownerThreadId,
        Action<string>? onViolation)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(store);

        _scope = scope;
        Now = now;
        Revision = revision;
        _store = store;
        _reader = reader;
        _ownerThreadId = ownerThreadId;
        _onViolation = onViolation;
    }

    /// <inheritdoc/>
    public RuntimeId RuntimeId => _scope.RuntimeId;

    /// <inheritdoc/>
    public LogicalInstant Now { get; }

    /// <inheritdoc/>
    public Revision Revision { get; }

    internal RuntimeScopeToken Scope => _scope;

    /// <summary>
    /// 立即失效当前视图，此后任何读写访问都将触发违例回调并抛出异常。
    /// </summary>
    internal void Invalidate()
    {
        _invalidated = true;
    }

    /// <summary>
    /// 校验当前视图处于有效作用域且位于拥有者线程，否则先通知故障再抛出异常。
    /// </summary>
    internal void EnsureActive()
    {
        if (_invalidated)
        {
            const string error = "ReadOnlyStateView has been invalidated after its callback scope ended.";
            _onViolation?.Invoke(error);
            throw new InvalidOperationException(error);
        }

        if (Environment.CurrentManagedThreadId != _ownerThreadId)
        {
            var error =
                $"ReadOnlyStateView cannot be accessed from thread {Environment.CurrentManagedThreadId}; expected thread {_ownerThreadId}.";
            _onViolation?.Invoke(error);
            throw new InvalidOperationException(error);
        }
    }

    /// <inheritdoc/>
    public T Read<T>(StateKey<T> key)
    {
        EnsureActive();

        try
        {
            return _store.Read(key, _reader);
        }
        catch (Exception ex)
        {
            // 先触发违例/投毒通知再向外抛出，防止调用方捕获异常后把故障视图当正常结果继续提交。
            _onViolation?.Invoke(ex.Message);
            throw;
        }
    }

    /// <inheritdoc/>
    public bool TryRead<T>(StateKey<T> key, out T value)
    {
        EnsureActive();

        try
        {
            return _store.TryRead(key, _reader, out value, out _);
        }
        catch (Exception ex)
        {
            _onViolation?.Invoke(ex.Message);
            throw;
        }
    }

    /// <inheritdoc/>
    public bool TryRead<T>(StateKey<T> key, out T value, out Revision lastWriteRevision)
    {
        EnsureActive();

        try
        {
            return _store.TryRead(key, _reader, out value, out lastWriteRevision);
        }
        catch (Exception ex)
        {
            _onViolation?.Invoke(ex.Message);
            throw;
        }
    }

    /// <inheritdoc/>
    public Revision GetLastWriteRevision<T>(StateKey<T> key)
    {
        EnsureActive();

        try
        {
            return _store.GetLastWriteRevision(key, _reader);
        }
        catch (Exception ex)
        {
            _onViolation?.Invoke(ex.Message);
            throw;
        }
    }
}
