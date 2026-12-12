// ============================================================================
// 模块分层：K0 - Foundation.Transactions（Avls.Kernel.Foundation.Transactions）
// 文件职责：定义纯最终约束视图 TransactionValidationView 及约束注册项 FinalConstraintEntry，
//           仅暴露 Before / Current 只读状态对比与 WrittenKeys，不提供任何写/调度/调用入口。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;

namespace Avls.Kernel.Foundation.Transactions;

/// <summary>
/// 表示装配期注册的纯最终约束条目，在完整草稿提交前执行整根不变式验证。
/// </summary>
/// <param name="Name">约束诊断名称。</param>
/// <param name="Validator">接收纯只读对比视图并验证领域不变式的委托；违背时应抛出异常。</param>
/// <param name="Reader">受限约束读取方；仅可信全局约束使用空身份。</param>
internal sealed record FinalConstraintEntry(string Name, Action<TransactionValidationView> Validator, OwnerId? Reader = null)
{
    internal void Validate(CommitRoot before, StateStore current, LogicalInstant now, Revision revision,
        ImmutableSortedSet<StateHandle> writtenKeys, Action<string> onViolation, ICallbackScopeTracker? tracker = null)
    {
        // 1. 独立创建视图并按约束身份过滤已写集合，防止借元数据读到其他所有者的私有槽位名。
        var threadId = Environment.CurrentManagedThreadId;
        var oldView = new ScopedReadOnlyStateView(before.Scope, before.Now, before.Revision,
            before.State, Reader, threadId, onViolation, tracker);
        var newView = new ScopedReadOnlyStateView(before.Scope, now, revision, current, Reader, threadId, onViolation, tracker);
        try
        {
            var visible = Reader is null ? writtenKeys : writtenKeys.Where(newView.CanRead).ToImmutableSortedSet();
            Validator(new TransactionValidationView(oldView, newView, visible, before.Scope, onViolation));
        }
        finally
        {
            // 2. 在执行下一项约束前立刻失效，禁止两个不同身份通过捕获互相借权。
            oldView.Invalidate();
            newView.Invalidate();
        }
    }
}

/// <summary>
/// 提供给纯最终约束回调的只读提交前后对比视图（无任何写、调度或子事务调用能力）。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Before"/> 与 <see cref="Current"/> 均受作用域和线程归属保护；
/// 若约束回调保存视图并于作用域外访问，或在内部抛出任何异常，当前顶层草稿将被强制投毒并完整回滚。
/// </para>
/// </remarks>
public sealed class TransactionValidationView
{
    private readonly ScopedReadOnlyStateView _before;
    private readonly ScopedReadOnlyStateView _current;
    private readonly RuntimeScopeToken _scope;
    private readonly Action<string>? _onViolation;

    internal TransactionValidationView(
        ScopedReadOnlyStateView before,
        ScopedReadOnlyStateView current,
        ImmutableSortedSet<StateHandle> writtenKeys,
        RuntimeScopeToken scope,
        Action<string>? onViolation)
    {
        _before = before;
        _current = current;
        _writtenKeys = writtenKeys;
        _scope = scope;
        _onViolation = onViolation;
    }

    /// <summary>
    /// 获取事务执行前已提交基线根的只读状态视图。
    /// </summary>
    public IReadOnlyStateView Before { get { _before.EnsureActive(); return _before; } }

    /// <summary>
    /// 获取本次事务草稿全部修改完成后的拟提交只读状态视图。
    /// </summary>
    public IReadOnlyStateView Current { get { _current.EnsureActive(); return _current; } }

    /// <summary>
    /// 获取本次草稿中被写入过的全部状态槽位非泛型标识集合（按确定性序排列）。
    /// </summary>
    public ImmutableSortedSet<StateHandle> WrittenKeys { get { _current.EnsureActive(); return _writtenKeys; } }

    private readonly ImmutableSortedSet<StateHandle> _writtenKeys;

    /// <summary>
    /// 判断指定状态键在本次事务草稿中是否曾被写入。
    /// </summary>
    /// <param name="key">待查询的状态键，必须属于当前运行实例。</param>
    /// <returns>若本次草稿至少对该槽位执行过一次 <c>Write</c>，返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或属于其他运行实例时抛出。</exception>
    /// <exception cref="InvalidOperationException">当约束视图已失效或发生跨线程访问时抛出。</exception>
    public bool HasWritten(StateHandle key)
    {
        _before.EnsureActive();
        _current.EnsureActive();

        if (!key.IsValid || !ReferenceEquals(key.Scope, _scope))
        {
            const string error = "Invalid state handle.";
            _onViolation?.Invoke(error);
            throw new ArgumentException(error, nameof(key));
        }

        return WrittenKeys.Contains(key);
    }
}
