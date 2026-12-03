// ============================================================================
// 模块分层：Layer 1 - 运行时不可变快照契约层 (Avls.Kernel.Hosting)
// 文件职责：定义 K0 冻结的 RuntimeSnapshot。快照一次性发布 Revision 与 UTC 逻辑
//           时间，取出后永不被协调器原地修改，供只读者无锁读取。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Common;
using Avls.Kernel.Operations;

namespace Avls.Kernel.Hosting;

/// <summary>
/// 表示某个已提交逻辑时间边界上的不可变运行时快照。
/// </summary>
/// <remarks>
/// <para>发布语义：</para>
/// <list type="bullet">
///   <item><description>快照由 <see cref="RuntimeCoordinator"/> 在锁内一次性构造并替换引用，外部只读者只会看到完整且自洽的版本对。</description></item>
///   <item><description><see cref="Now"/> 在构造期强制规范化为 UTC（<see cref="DateTimeOffset.Offset"/> 恒为 <see cref="TimeSpan.Zero"/>），不携带任何世界时区策略。</description></item>
///   <item><description>快照一经发布即不可变；协调器后续推进不会回写旧快照，因此关闭前取出的旧快照在关闭后仍然有效。</description></item>
/// </list>
/// </remarks>
public sealed record RuntimeSnapshot
{
    /// <summary>
    /// 初始化一个不可变运行时快照；仅允许同程序集内的协调器发布快照，防止外部伪造版本。
    /// </summary>
    /// <param name="revision">已提交的逻辑版本号，必须为非负整数。</param>
    /// <param name="now">该版本的逻辑时间点；构造期会规范化为 UTC 偏移。</param>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="revision"/> 小于零时抛出。</exception>
    /// <param name="states">不可变作用域状态；缺省没有模块状态。</param>
    /// <param name="timers">不可变一次性定时器；缺省为空。</param>
    /// <param name="timerSequence">最近一次合法注册序号，用于后续确定性排序。</param>
    /// <param name="ledger">与此边界共同提交的任务与资源账本。</param>
    internal RuntimeSnapshot(long revision, DateTimeOffset now,
        ImmutableDictionary<RuntimeStateKey, RuntimeStateEntry>? states = null,
        ImmutableDictionary<RuntimeStateKey, RuntimeTimer>? timers = null, long timerSequence = 0, OperationLedger? ledger = null)
    {
        if (revision < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(revision), revision, "运行时快照的 Revision 必须为非负整数。");
        }

        Revision = revision;
        Now = now.ToUniversalTime();
        States = states ?? ImmutableDictionary<RuntimeStateKey, RuntimeStateEntry>.Empty;
        Timers = timers ?? ImmutableDictionary<RuntimeStateKey, RuntimeTimer>.Empty;
        TimerSequence = timerSequence;
        Ledger = ledger ?? OperationLedger.Empty;
    }

    /// <summary>
    /// 获取该快照对应的已提交逻辑版本号。
    /// </summary>
    /// <remarks>
    /// 初始快照为 <c>0</c>；每次成功提交的逻辑边界或命令递增 <c>1</c>，同一 instant 的无操作推进不改变该值。
    /// 该字段只用于版本比较与线性化校验，内核不赋予其任何领域含义。
    /// </remarks>
    public long Revision { get; }

    /// <summary>
    /// 获取该快照对应的逻辑时间点，始终以 UTC 偏移（<see cref="TimeSpan.Zero"/>）表示。
    /// </summary>
    /// <remarks>
    /// 该时间只表示逻辑瞬时，不含时区、流速、默认分钟或生活日历语义；推进失败、取消或关闭都不会修改已发布快照中的值。
    /// </remarks>
    public DateTimeOffset Now { get; }

    internal ImmutableDictionary<RuntimeStateKey, RuntimeStateEntry> States { get; }
    internal ImmutableDictionary<RuntimeStateKey, RuntimeTimer> Timers { get; }
    internal long TimerSequence { get; }
    internal OperationLedger Ledger { get; }

    /// <summary>通过显式命名空间读取已提交的状态项，不包含任何暂存更新。</summary>
    /// <param name="owner">状态项所归属的命名空间。</param>
    /// <param name="key">本地稳定状态键。</param>
    /// <param name="entry">找到的不可变状态项；找不到时为空。</param>
    /// <returns>键存在时为 true。</returns>
    /// <exception cref="ArgumentException">命名空间未初始化或键不合法。</exception>
    public bool TryReadState(NamespaceId owner, string key, out RuntimeStateEntry? entry)
    {
        if (!owner.IsValid)
            throw new ArgumentException("状态的命名空间必须有效。", nameof(owner));
        return States.TryGetValue(new RuntimeStateKey(owner, RuntimeCommand.RequireKey(key, nameof(key))), out entry);
    }

    /// <summary>读取指定任务与其最近生命周期及进度状态。</summary>
    /// <param name="id">任务标识。</param>
    /// <returns>已提交任务；不存在时为空。</returns>
    public OperationSnapshot? FindOperation(OperationId id) => Ledger.Operations.GetValueOrDefault(id);

    /// <summary>读取已登记的资源类型、单位和当前容量。</summary>
    /// <param name="id">资源标识。</param>
    /// <returns>已提交资源；不存在时为空。</returns>
    public ResourceSnapshot? FindResource(ResourceId id) => Ledger.Resources.GetValueOrDefault(id);

    /// <summary>列出任务真实持有的资源，按资源 ID 排序。</summary>
    /// <param name="id">任务标识。</param>
    /// <returns>不可变分配集合，没有分配时为空集合。</returns>
    public ImmutableArray<ResourceAllocation> GetAllocations(OperationId id) => Ledger.GetAllocations(id);

    /// <summary>列出某资源在已提交账本中的持有者，按任务 ID 排序。</summary>
    /// <param name="id">资源标识。</param>
    /// <returns>不可变持有集合；未登记或未占用时为空。</returns>
    public ImmutableArray<ResourceAllocation> GetResourceAllocations(ResourceId id) => Ledger.GetResourceAllocations(id);

    /// <summary>计算从实际启动到当前或终结边界的自然逻辑时长，暂停也占自然时长。</summary>
    /// <param name="id">任务标识。</param>
    /// <returns>历史不明的任务返回空；已知但未曾开始的任务返回零。</returns>
    public TimeSpan? GetWallDuration(OperationId id) => FindOperation(id) switch
    {
        null => null,
        { StartedAt: { } startedAt } operation => (operation.EndedAt ?? Now) - startedAt,
        _ => TimeSpan.Zero
    };
}
