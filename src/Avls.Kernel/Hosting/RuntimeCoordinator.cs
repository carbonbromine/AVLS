// ============================================================================
// 模块分层：Layer 2 - 运行时协调器实现层 (Avls.Kernel.Hosting)
// 文件职责：实现 K0 冻结的最小运行时门面 RuntimeCoordinator：单写者锁内原子发布
//           UTC 逻辑时间快照，支持推进、无操作、取消、幂等关闭，且不含任何领域
//           事件、命令、定时器、默认时区或默认人物机制。
// ============================================================================

namespace Avls.Kernel.Hosting;

/// <summary>
/// 表示单个运行时实例内的最小逻辑时间协调者，是 K0 冻结的 V2 运行时门面。
/// </summary>
/// <remarks>
/// <para>架构红线：</para>
/// <list type="bullet">
///   <item><description>本门面只承担逻辑时间的原子发布，不产生领域事件、命令、定时器或默认人物/资源；空宿主可不注册任何插件直接启动、推进与关闭。</description></item>
///   <item><description>所有状态变更都在同一私有锁内完成，<see cref="GetSnapshot"/>、<see cref="AdvanceToAsync"/> 与 <see cref="DisposeAsync"/> 的并发调用可按锁获取顺序线性化。</description></item>
///   <item><description>逻辑时间以 UTC 偏移规范化并只允许单调前进；内核不定义时区、流速、默认分钟或任何生活业务规则。</description></item>
/// </list>
/// <para>本类型延续到 K1；K1 将在此协调器上增加状态、命令、事务与 outbox，而不是另建平行时钟。</para>
/// </remarks>
public sealed class RuntimeCoordinator : IAsyncDisposable
{
    private readonly object _sync = new();
    private RuntimeSnapshot _snapshot;
    private bool _disposed;

    /// <summary>
    /// 初始化逻辑时钟位于 <paramref name="initialTime"/> 的运行时协调者，初始版本号为 <c>0</c>。
    /// </summary>
    /// <param name="initialTime">初始逻辑时间点；允许任意 UTC 偏移，内部统一规范化为 UTC 表示。</param>
    public RuntimeCoordinator(DateTimeOffset initialTime)
    {
        _snapshot = new RuntimeSnapshot(0, initialTime);
    }

    /// <summary>
    /// 获取当前已提交的不可变运行时快照。
    /// </summary>
    /// <returns>当前已提交快照；调用方获得的是不可变引用，可在任意线程长期持有。</returns>
    /// <exception cref="ObjectDisposedException">协调器已关闭时抛出；关闭前已取出的快照仍保持有效。</exception>
    public RuntimeSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            return _snapshot;
        }
    }

    /// <summary>
    /// 将逻辑时间原子推进到 <paramref name="target"/> 并发布新的快照版本。
    /// </summary>
    /// <remarks>
    /// <para>提交语义：</para>
    /// <list type="bullet">
    ///   <item><description>目标 instant 与当前 <see cref="RuntimeSnapshot.Now"/> 相同时为无操作：不递增 <see cref="RuntimeSnapshot.Revision"/>，也不替换快照。</description></item>
    ///   <item><description>目标 instant 早于当前时间时拒绝提交并抛出 <see cref="ArgumentOutOfRangeException"/>，版本保持不变。</description></item>
    ///   <item><description>成功推进恰好发布一次新快照并递增一次版本；该发布在私有锁内完成，因此并发调用可按提交顺序线性化。</description></item>
    ///   <item><description>取消检查位于提交点之前：令牌已取消时抛出 <see cref="OperationCanceledException"/>，不改变版本或时间；取消发生在提交点之后不影响已成功的推进。</description></item>
    /// </list>
    /// </remarks>
    /// <param name="target">目标逻辑时间点；任意 UTC 偏移都会被规范化后按 instant 比较。</param>
    /// <param name="cancellationToken">提交前取消令牌；默认 <see langword="default"/> 表示不取消。</param>
    /// <returns>完成时表示本次推进已提交或无操作；本实现同步完成且不执行外部 I/O。</returns>
    /// <exception cref="ArgumentOutOfRangeException">目标 instant 早于当前逻辑时间时抛出。</exception>
    /// <exception cref="OperationCanceledException">令牌在提交前已请求取消时抛出。</exception>
    /// <exception cref="ObjectDisposedException">协调器已关闭时抛出。</exception>
    public ValueTask AdvanceToAsync(DateTimeOffset target, CancellationToken cancellationToken = default)
    {
        // 1. 所有写入、关闭与版本读取共用同一把私有锁，保证单写者与快照发布的原子性。
        lock (_sync)
        {
            ThrowIfDisposed();

            // 2. 先检查取消再比较时间；已取消的调用不得进入提交分支。
            cancellationToken.ThrowIfCancellationRequested();

            var targetUtc = target.ToUniversalTime();
            var current = _snapshot;

            // 3. 倒退不是无操作：拒绝并保持旧版本，避免用异常输入掩盖单调性破坏。
            if (targetUtc < current.Now)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(target),
                    target,
                    "逻辑时间不允许倒退：目标 instant 早于当前已提交逻辑时间。");
            }

            // 4. 同一 instant 复核取消但不替换快照。其余情况先完整构造新快照。
            if (targetUtc == current.Now)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.CompletedTask;
            }

            var next = new RuntimeSnapshot(checked(current.Revision + 1), targetUtc);

            // 5. 锁内最后一次取消检查是接受提交的边界；通过后立即整体发布。
            cancellationToken.ThrowIfCancellationRequested();
            _snapshot = next;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// 幂等关闭协调者；关闭后查询与推进均被拒绝，但已取出的旧快照仍然有效。
    /// </summary>
    /// <returns>完成时表示协调者已进入关闭状态；重复调用不会抛出异常。</returns>
    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            _disposed = true;
        }

        return ValueTask.CompletedTask;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(RuntimeCoordinator));
        }
    }
}
