// ============================================================================
// 模块分层：Layer 1 - 运行时不可变快照契约层 (Avls.Kernel.Hosting)
// 文件职责：定义 K0 冻结的 RuntimeSnapshot。快照一次性发布 Revision 与 UTC 逻辑
//           时间，取出后永不被协调器原地修改，供只读者无锁读取。
// ============================================================================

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
    internal RuntimeSnapshot(long revision, DateTimeOffset now)
    {
        if (revision < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(revision), revision, "运行时快照的 Revision 必须为非负整数。");
        }

        Revision = revision;
        Now = now.ToUniversalTime();
    }

    /// <summary>
    /// 获取该快照对应的已提交逻辑版本号。
    /// </summary>
    /// <remarks>
    /// 初始快照为 <c>0</c>；每一次成功的逻辑时间推进恰好原子递增 <c>1</c>，同一 instant 的无操作推进不改变该值。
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
}
