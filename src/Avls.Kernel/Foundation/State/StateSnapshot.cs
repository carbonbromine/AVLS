// ============================================================================
// 模块分层：K0 - Foundation.State（Avls.Kernel.Foundation.State）
// 文件职责：实现外部可并发只读的不可变已提交快照 StateSnapshot，确保旧快照永不被
//           后续事务提交或外部可变对象修改所影响。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Foundation.State;

/// <summary>
/// 表示运行实例在某一提交时刻冻结的不可变权威状态快照。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="StateSnapshot"/> 支持无锁跨线程安全读取，仅供可信管理员使用，不授予普通外部主体。
/// 后续事务提交只会发布新的提交根，绝不会回溯修改已获取的历史 <see cref="StateSnapshot"/>。
/// </para>
/// <para>
/// 快照与持久树共享不可变字节值，调用方如需可变缓冲区应调用 <see cref="EncodedValue.ToArray"/>。
/// </para>
/// </remarks>
public sealed class StateSnapshot : IReadOnlyStateView
{
    private readonly StateStore _store;

    internal StateSnapshot(
        RuntimeScopeToken scope,
        LogicalInstant now,
        Revision revision,
        StateStore store)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(store);

        RuntimeId = scope.RuntimeId;
        Now = now;
        Revision = revision;
        _store = store;
    }

    /// <inheritdoc/>
    public RuntimeId RuntimeId { get; }

    /// <inheritdoc/>
    public LogicalInstant Now { get; }

    /// <inheritdoc/>
    public Revision Revision { get; }

    /// <inheritdoc/>
    public EncodedValue Read(StateHandle key) => _store.Read(key, reader: null);

    /// <inheritdoc/>
    public bool TryRead(StateHandle key, out EncodedValue value) =>
        _store.TryRead(key, reader: null, out value, out _);

    /// <inheritdoc/>
    public bool TryRead(StateHandle key, out EncodedValue value, out Revision lastWriteRevision) =>
        _store.TryRead(key, reader: null, out value, out lastWriteRevision);

    /// <inheritdoc/>
    public Revision GetLastWriteRevision(StateHandle key) =>
        _store.GetLastWriteRevision(key, reader: null);

    /// <inheritdoc/>
    public bool CanRead(StateHandle key) => _store.CanRead(key, reader: null);
}
