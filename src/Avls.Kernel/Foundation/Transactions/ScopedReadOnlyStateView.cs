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
    // 局部错误标志在视图失效后已无人读取，须经运行实例通知当前线程仍然活跃的调用方。
    private readonly ICallbackScopeTracker? _tracker;
    private volatile bool _invalidated;
    private bool _suspended;
    private readonly LogicalInstant _now;
    private readonly Revision _revision;

    internal ScopedReadOnlyStateView(
        RuntimeScopeToken scope,
        LogicalInstant now,
        Revision revision,
        StateStore store,
        OwnerId? reader,
        int ownerThreadId,
        Action<string>? onViolation, ICallbackScopeTracker? tracker = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(store);

        _scope = scope;
        _now = now;
        _revision = revision;
        _store = store;
        _reader = reader;
        _ownerThreadId = ownerThreadId;
        _onViolation = onViolation;
        _tracker = tracker;
    }

    /// <inheritdoc/>
    public RuntimeId RuntimeId { get { EnsureActive(); return _scope.RuntimeId; } }

    /// <inheritdoc/>
    public LogicalInstant Now { get { EnsureActive(); return _now; } }

    /// <inheritdoc/>
    public Revision Revision { get { EnsureActive(); return _revision; } }

    internal RuntimeScopeToken Scope => _scope;

    // 查询切换所有者时暂停原视图，避免通过捕获的引用在内层继续借用外层读权。
    internal T SuspendFor<T>(Func<T> operation)
    {
        EnsureActive();
        _suspended = true;
        try
        {
            return operation();
        }
        finally
        {
            _suspended = false;
        }
    }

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
        _scope.EnsureOutsideValidation();
        if (_invalidated || _suspended)
        {
            const string error = "ReadOnlyStateView has been invalidated after its callback scope ended.";
            _onViolation?.Invoke(error);
            _tracker?.CheckCallbackReentrancyAndPoisonIfActive();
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
    public EncodedValue Read(StateHandle key)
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
    public bool TryRead(StateHandle key, out EncodedValue value)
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
    public bool TryRead(StateHandle key, out EncodedValue value, out Revision lastWriteRevision)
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
    public Revision GetLastWriteRevision(StateHandle key)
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

    /// <inheritdoc/>
    public bool CanRead(StateHandle key)
    {
        EnsureActive();
        try
        {
            return _store.CanRead(key, _reader);
        }
        catch (Exception ex)
        {
            _onViolation?.Invoke(ex.Message);
            throw;
        }
    }

    /// <inheritdoc/>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    public void FailProtocol(string message)
    {
        EnsureActive();
        var error = new InvalidOperationException(message);
        // 使用异常自身的非空说明，避免空消息清除调用方以 null 表示的「尚无违规」状态。
        _onViolation?.Invoke(error.Message);
        throw error;
    }
}
