// ============================================================================
// 模块分层：Layer 1 - Runtime Coordination（Avls.Kernel.Runtime）
// 文件职责：实现固定容量的有界提交历史环形缓冲区 CommitHistoryBuffer（R10），
//           支持按 Revision 范围导出连续提交记录并在旧记录已被覆盖时显式报告缺口。
//           本文件不占用单逻辑写者事务路径，也不构成永久 Event Store。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Primitives;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Runtime;

/// <summary>
/// 线程安全的固定容量提交历史环形缓冲区（对应 R10）。
/// </summary>
/// <remarks>
/// <para>
/// 写入仅在单逻辑写者成功发布新 <see cref="CommitRoot"/> 后执行，读取在独立的极短内部锁下复制
/// <see cref="CommitRecord"/> 引用切片，慢消费者对返回结果的处理完全在锁与写者之外进行，
/// 绝不阻塞根发布或事务执行。
/// </para>
/// <para>
/// 当保留条数达到 <see cref="Capacity"/> 后，最旧的记录会被覆盖；若消费者请求的起始版本早于
/// 当前缓冲区内最早可用版本（或 <see cref="Capacity"/> 为 0 且已有已发布提交），
/// 读取结果会显式标记 <c>HasGap = true</c>，绝不静默伪造无缺口历史。
/// </para>
/// </remarks>
internal sealed class CommitHistoryBuffer
{
    private readonly Lock _gate = new();
    private readonly CommitRecord[] _ring;
    private readonly Revision _initialRevision;

    /// <summary>缓冲区中最旧一条有效记录的槽位下标。</summary>
    private int _head;

    /// <summary>当前缓冲的有效记录数（0 .. _ring.Length）。</summary>
    private int _count;

    /// <summary>自运行实例创建以来是否已覆盖丢弃过至少一条提交记录。</summary>
    private bool _hasEvicted;

    /// <summary>最近一次追加记录的版本号（初始为实例起始版本）。</summary>
    private Revision _latestRevision;

    internal CommitHistoryBuffer(int capacity, Revision initialRevision)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        _ring = capacity == 0 ? [] : new CommitRecord[capacity];
        _initialRevision = initialRevision;
        _latestRevision = initialRevision;
    }

    /// <summary>获取环形缓冲区最大可保留提交条数。</summary>
    internal int Capacity => _ring.Length;

    /// <summary>
    /// 在根原子发布后追加一条 <see cref="CommitRecord"/>；超出容量时覆盖最旧槽位并标记发生过淘汰。
    /// </summary>
    internal void Append(CommitRecord record)
    {
        using (_gate.EnterScope())
        {
            _latestRevision = record.Revision;
            if (_ring.Length == 0)
            {
                _hasEvicted = true;
                return;
            }

            if (_count < _ring.Length)
            {
                var tail = (_head + _count) % _ring.Length;
                _ring[tail] = record;
                _count++;
            }
            else
            {
                _ring[_head] = record;
                _head = (_head + 1) % _ring.Length;
                _hasEvicted = true;
            }
        }
    }

    /// <summary>
    /// 读取从 <paramref name="fromRevisionInclusive"/> 起（含）至当前最新已记录版本的连续提交切片，
    /// 并精确报告是否存在已被覆盖的历史缺口。
    /// </summary>
    internal CommitHistoryPage ReadFrom(Revision fromRevisionInclusive)
    {
        using (_gate.EnterScope())
        {
            var currentRev = _latestRevision;
            var effectiveStart = fromRevisionInclusive <= _initialRevision
                ? (_initialRevision.Value == long.MaxValue ? _initialRevision : new Revision(checked(_initialRevision.Value + 1)))
                : fromRevisionInclusive;

            // 1. 若尚无任何新提交（currentRev == _initialRevision）或请求起点已晚于当前最新版本，则无记录且无缺口。
            if (currentRev <= _initialRevision || fromRevisionInclusive > currentRev)
            {
                var earliestWhenEmpty = _count > 0 ? _ring[_head].Revision : (Revision?)null;
                return new CommitHistoryPage(
                    fromRevisionInclusive,
                    currentRev,
                    earliestWhenEmpty,
                    hasGap: false,
                    ImmutableArray<CommitRecord>.Empty);
            }

            // 2. 若容量为 0（禁用缓冲）但存在已发布提交落在请求范围内，必须显式报告缺口。
            if (_ring.Length == 0 || _count == 0)
            {
                return new CommitHistoryPage(
                    fromRevisionInclusive,
                    currentRev,
                    earliestAvailableRevision: null,
                    hasGap: _hasEvicted && effectiveStart <= currentRev,
                    ImmutableArray<CommitRecord>.Empty);
            }

            // 3. 比较请求起点与当前缓冲最早版本：若请求更早且该版本曾真实发布，则标记 HasGap = true，
            //    并仍返回当前缓冲内所有可用的连续后缀记录以便诊断或重建。
            var earliest = _ring[_head].Revision;
            var hasGap = effectiveStart < earliest;

            var builder = ImmutableArray.CreateBuilder<CommitRecord>();
            for (var i = 0; i < _count; i++)
            {
                var rec = _ring[(_head + i) % _ring.Length];
                if (rec.Revision >= effectiveStart)
                {
                    builder.Add(rec);
                }
            }

            return new CommitHistoryPage(
                fromRevisionInclusive,
                currentRev,
                earliest,
                hasGap,
                builder.ToImmutable());
        }
    }
}
