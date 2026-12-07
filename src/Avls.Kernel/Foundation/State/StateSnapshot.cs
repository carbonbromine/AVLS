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
/// <see cref="StateSnapshot"/> 支持无锁跨线程安全读取，是外部宿主、UI 展示或异步适配器观察内核权威状态的唯一只读入口。
/// 后续事务提交只会发布新的提交根，绝不会回溯修改已获取的历史 <see cref="StateSnapshot"/>。
/// </para>
/// <para>
/// 对所有受编解码隔离保护的槽位，每次调用读取方法都会重新物化独立副本，
/// 因此外部调用方修改返回的可变对象也不会污染快照本身。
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
    public T Read<T>(StateKey<T> key) => _store.Read(key, reader: null);

    /// <inheritdoc/>
    public bool TryRead<T>(StateKey<T> key, out T value) =>
        _store.TryRead(key, reader: null, out value, out _);

    /// <inheritdoc/>
    public bool TryRead<T>(StateKey<T> key, out T value, out Revision lastWriteRevision) =>
        _store.TryRead(key, reader: null, out value, out lastWriteRevision);

    /// <inheritdoc/>
    public Revision GetLastWriteRevision<T>(StateKey<T> key) =>
        _store.GetLastWriteRevision(key, reader: null);
}
