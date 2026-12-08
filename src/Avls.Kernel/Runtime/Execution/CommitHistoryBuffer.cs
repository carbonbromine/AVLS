// ============================================================================
// 模块分层：K1 - Runtime.Execution（Avls.Kernel.Runtime.Execution）
// 文件职责：实现线程安全的有界环形提交历史缓冲区 CommitHistoryBuffer，提供连续版本
//           读取与环形覆盖缺口（HasGap）显式报告，不充当无限持久化事件库。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;

namespace Avls.Kernel.Runtime.Execution;

/// <summary>
/// 有界环形提交历史缓冲区，仅保留最近 <c>Capacity</c> 条 <see cref="CommitRecord"/> 供诊断与缺口检测。
/// </summary>
internal sealed class CommitHistoryBuffer
{
    private readonly int _capacity;
    private readonly CommitRecord[] _buffer;
    private readonly object _sync = new();
    private int _head;
    private int _count;
    private Revision _latestRevision = Revision.Zero;

    internal CommitHistoryBuffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        _capacity = capacity;
        _buffer = capacity == 0 ? Array.Empty<CommitRecord>() : new CommitRecord[capacity];
    }

    /// <summary>
    /// 在提交根成功发布后记录对应的 <see cref="CommitRecord"/>；超出容量时覆写最旧槽位。
    /// </summary>
    internal void Append(CommitRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        lock (_sync)
        {
            _latestRevision = record.Revision;

            if (_capacity == 0)
            {
                return;
            }

            // 1. 当缓冲区未满时追加到逻辑尾部；已满时覆盖 _head 指向的最旧记录并前移头指针。
            if (_count < _capacity)
            {
                var tail = (_head + _count) % _capacity;
                _buffer[tail] = record;
                _count++;
            }
            else
            {
                _buffer[_head] = record;
                _head = (_head + 1) % _capacity;
            }
        }
    }

    /// <summary>
    /// 读取从 <paramref name="fromRevisionInclusive"/> 起的可用提交记录，并显式标明是否因环形覆盖存在缺口。
    /// </summary>
    internal CommitHistoryPage ReadFrom(Revision fromRevisionInclusive)
    {
        lock (_sync)
        {
            if (_latestRevision == Revision.Zero)
            {
                return new CommitHistoryPage(
                    fromRevisionInclusive,
                    Revision.Zero,
                    Revision.Zero,
                    HasGap: false,
                    Array.Empty<CommitRecord>());
            }

            if (_capacity == 0 || _count == 0)
            {
                // 容量为 0 但已有提交时，任何请求区间 <= LatestRevision 的查询均明确报告缺口。
                var hasGapWhenZeroCap = fromRevisionInclusive <= _latestRevision;
                return new CommitHistoryPage(
                    fromRevisionInclusive,
                    Revision.Zero,
                    _latestRevision,
                    hasGapWhenZeroCap,
                    Array.Empty<CommitRecord>());
            }

            var earliest = _buffer[_head].Revision;

            // 1. 提交记录自 Revision(1) 起生成（Revision(0) 为初始根无 CommitRecord）。
            //    仅当已覆盖掉 Revision(1)..(earliest - 1) 且请求起点早于当前保留起点时，才构成真实缺口。
            var hasGap = earliest.Value > 1 && fromRevisionInclusive < earliest;

            if (fromRevisionInclusive > _latestRevision)
            {
                return new CommitHistoryPage(
                    fromRevisionInclusive,
                    earliest,
                    _latestRevision,
                    HasGap: false,
                    Array.Empty<CommitRecord>());
            }

            var result = new List<CommitRecord>(_count);
            for (var i = 0; i < _count; i++)
            {
                var item = _buffer[(_head + i) % _capacity];
                if (item.Revision >= fromRevisionInclusive)
                {
                    result.Add(item);
                }
            }

            return new CommitHistoryPage(
                fromRevisionInclusive,
                earliest,
                _latestRevision,
                hasGap,
                result);
        }
    }
}
