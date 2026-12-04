// ============================================================================
// 模块分层：Layer 1 - State（Avls.Kernel.State）
// 文件职责：定义外部只读状态视图接口 IReadOnlyStateView 与不可变已提交快照 StateSnapshot，
//           保证外部读者仅观察原子发布的完整提交根，且无法通过返回引用污染历史状态。
//           本文件不提供任何状态写入或事务开启入口。
// ============================================================================

using Avls.Kernel.Primitives;

namespace Avls.Kernel.State;

/// <summary>
/// 表示绑定到固定逻辑时刻与提交版本的只读状态视图契约。
/// </summary>
/// <remarks>
/// 该接口同时用于外部已提交 <see cref="StateSnapshot"/>、只读查询处理者、边界预测提供者以及事务校验视图。
/// 对于事务内临时视图，视图生命周期仅限于对应同步回调期间，回调结束后继续访问将抛出 <see cref="InvalidOperationException"/>。
/// </remarks>
public interface IReadOnlyStateView
{
    /// <summary>
    /// 获取该视图所属运行实例的稳定标识。
    /// </summary>
    RuntimeId RuntimeId { get; }

    /// <summary>
    /// 获取该视图所对应的逻辑时刻。
    /// </summary>
    LogicalInstant Instant { get; }

    /// <summary>
    /// 获取该视图所对应的提交版本号。
    /// </summary>
    Revision Revision { get; }

    /// <summary>
    /// 读取指定强类型状态键的隔离值。
    /// </summary>
    /// <typeparam name="T">状态的准确 CLR 类型。</typeparam>
    /// <param name="key">属于当前运行实例的有效状态键。</param>
    /// <returns>Direct 路径返回深度不可变值；Codec 路径返回全新物化的独立实例。</returns>
    /// <exception cref="InvalidOperationException">当状态键未初始化、属于其他运行实例、类型不匹配或临时视图已失效时抛出。</exception>
    /// <exception cref="KeyNotFoundException">当状态键已注册但尚未初始化赋值时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前受限视图无权读取该状态键时抛出。</exception>
    T Read<T>(StateKey<T> key);

    /// <summary>
    /// 尝试读取指定强类型状态键的隔离值，区分“缺失”与“已赋值（含显式允许的 <see langword="null"/>）”。
    /// </summary>
    /// <typeparam name="T">状态的准确 CLR 类型。</typeparam>
    /// <param name="key">属于当前运行实例的有效状态键。</param>
    /// <param name="value">若状态存在则输出隔离后的值；否则输出 <see langword="default"/>。</param>
    /// <returns>若该状态槽位已赋值则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    /// <exception cref="InvalidOperationException">当状态键未初始化、属于其他运行实例、类型不匹配或临时视图已失效时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前受限视图无权读取该状态键时抛出。</exception>
    bool TryRead<T>(StateKey<T> key, out T value);

    /// <summary>
    /// 尝试读取指定强类型状态键的隔离值及其最后一次写入提交版本。
    /// </summary>
    /// <typeparam name="T">状态的准确 CLR 类型。</typeparam>
    /// <param name="key">属于当前运行实例的有效状态键。</param>
    /// <param name="value">若状态存在则输出隔离后的值；否则输出 <see langword="default"/>。</param>
    /// <param name="lastWriteRevision">若状态存在则输出该槽位最后一次写入时的版本号；否则输出 <see cref="Revision.Zero"/>。</param>
    /// <returns>若该状态槽位已赋值则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    /// <exception cref="InvalidOperationException">当状态键未初始化、属于其他运行实例、类型不匹配或临时视图已失效时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前受限视图无权读取该状态键时抛出。</exception>
    bool TryRead<T>(StateKey<T> key, out T value, out Revision lastWriteRevision);

    /// <summary>
    /// 获取指定状态键最后一次写入的提交版本号（不触发 Codec 解码）。
    /// </summary>
    /// <typeparam name="T">状态的准确 CLR 类型。</typeparam>
    /// <param name="key">属于当前运行实例的有效状态键。</param>
    /// <returns>该槽位最后一次写入的提交版本号。</returns>
    /// <exception cref="InvalidOperationException">当状态键未初始化、属于其他运行实例、类型不匹配或临时视图已失效时抛出。</exception>
    /// <exception cref="KeyNotFoundException">当状态键尚未初始化赋值时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前受限视图无权访问该状态键时抛出。</exception>
    Revision GetLastWriteRevision<T>(StateKey<T> key);

    /// <summary>
    /// 尝试按非泛型 <see cref="StateKeyId"/> 获取状态槽位最后一次写入的提交版本号（不触发 Codec 解码）。
    /// </summary>
    /// <param name="key">属于当前运行实例的有效非泛型状态键标识。</param>
    /// <param name="revision">若槽位已赋值则输出其最后写入版本号；否则输出 <see cref="Revision.Zero"/>。</param>
    /// <returns>若槽位已赋值则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    /// <exception cref="InvalidOperationException">当键未初始化、属于其他运行实例、类型不匹配或临时视图已失效时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前受限视图无权访问该状态键时抛出。</exception>
    bool TryGetLastWriteRevision(StateKeyId key, out Revision revision);
}

/// <summary>
/// 表示运行实例在某一已提交根版本的不可变外部只读快照。
/// </summary>
/// <remarks>
/// <see cref="StateSnapshot"/> 一经发布永不随后续提交改变；多个线程可同时无锁读取同一份或不同版本快照。
/// 运行时不在内部永久缓存历史快照，仅由调用方显式持有其需要保留的快照引用。
/// </remarks>
public sealed class StateSnapshot : IReadOnlyStateView
{
    private readonly StateStore _store;

    /// <summary>
    /// 基于冻结的 <see cref="StateStore"/> 与根坐标构造不可变外部快照。
    /// </summary>
    internal StateSnapshot(
        StateStore store,
        LogicalInstant instant,
        Revision revision,
        int activePendingWorkCount,
        int blockedWorkCount)
    {
        _store = store;
        RuntimeId = store.Scope.Id;
        Instant = instant;
        Revision = revision;
        ActivePendingWorkCount = activePendingWorkCount;
        BlockedWorkCount = blockedWorkCount;
    }

    /// <inheritdoc />
    public RuntimeId RuntimeId { get; }

    /// <inheritdoc />
    public LogicalInstant Instant { get; }

    /// <inheritdoc />
    public Revision Revision { get; }

    /// <summary>
    /// 获取该提交根时刻处于活跃待处理状态的工作项数量。
    /// </summary>
    public int ActivePendingWorkCount { get; }

    /// <summary>
    /// 获取该提交根时刻因故障或拒绝保留、等待显式恢复的阻塞工作项数量。
    /// </summary>
    public int BlockedWorkCount { get; }

    /// <inheritdoc />
    public T Read<T>(StateKey<T> key) => _store.Read(key, reader: null);

    /// <inheritdoc />
    public bool TryRead<T>(StateKey<T> key, out T value) => _store.TryRead(key, reader: null, out value, out _);

    /// <inheritdoc />
    public bool TryRead<T>(StateKey<T> key, out T value, out Revision lastWriteRevision) =>
        _store.TryRead(key, reader: null, out value, out lastWriteRevision);

    /// <inheritdoc />
    public Revision GetLastWriteRevision<T>(StateKey<T> key)
    {
        if (!_store.TryGetLastWriteRevision(key.Id, reader: null, out var revision))
        {
            throw new KeyNotFoundException($"State '{key}' has not been initialized with a value.");
        }

        return revision;
    }

    /// <inheritdoc />
    public bool TryGetLastWriteRevision(StateKeyId key, out Revision revision) =>
        _store.TryGetLastWriteRevision(key, reader: null, out revision);
}
