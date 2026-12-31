// ============================================================================
// 模块分层：Domain / Mind 框架接入
// 文件职责：维护每条通道独立的最新观测与最近回执，完整历史仅在旧号重试时读取。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind.Perception;
using Avls.Life.Mind.Runtime;

namespace Avls.Life.Mind.Framework;

// 只共享状态符号和不可变契约。快照、回执与写入位置一律经当前角色的事务帧读写。
internal sealed class ChannelJournal
{
    private sealed record Head(SenseReceipt? Last, int Next, int Baseline, int Peak, bool Armed,
        long Cursor, long From, long Until, bool Gap);

    private static readonly Lazy<ChannelJournal>[] Symbols = Enumerable.Range(0, Scheduler.MaxOrdinary)
        .Select(i => new Lazy<ChannelJournal>(() => new(i))).ToArray();
    private readonly StateRef<Head> _head;
    private readonly StateRef<SenseReceipt[]>[] _previous;

    private ChannelJournal(int index)
    {
        _head = StateRef.Define($"channel_{index}", new Head(null, 0, -1, 0, true, 0, -1, -1, false));
        _previous = Enumerable.Range(0, SenseGate.ReceiptCapacity - 1)
            .Select(i => StateRef.Define<SenseReceipt[]>($"receipt_{index}_{i}", [])).ToArray();
    }

    internal static ChannelJournal For(int index) => Symbols[index].Value;

    internal void Register(PluginBuilder builder)
    {
        builder.RegisterState(_head);
        foreach (var slot in _previous) builder.RegisterState(slot);
    }

    internal long Version(ReadStates states) => states.Get(_head).Last?.Input.Version ?? 0;

    internal SenseState Read(ReadStates states, SensePolicy policy, long sequence, out int next)
    {
        var head = states.Get(_head);
        next = head.Next;
        if (head.Last is not { } last) return SenseState.Empty;
        var input = last.Input;
        // 新号只可能与最新版本冲突。旧号沿接纳顺序还原窗口，跳号不会占槽。
        SenseReceipt[] receipts = sequence < input.Sequence ? History(states, last, next) : [last];
        return new(policy.Source, policy.Channel, policy.Subject, input.Epoch, input.Sequence, input.Version,
            input.At, input.ExpiresAt, input.Value, input.Kind, head.Baseline, head.Peak, head.Armed,
            head.Cursor, head.From, head.Until, head.Gap, receipts);
    }

    private SenseReceipt[] History(ReadStates states, SenseReceipt last, int next)
    {
        var items = new List<SenseReceipt>(SenseGate.ReceiptCapacity) { last };
        for (int step = 1; step <= _previous.Length; step++)
        {
            int index = (next + _previous.Length - step) % _previous.Length;
            var entry = states.Get(_previous[index]);
            if (entry.Length == 0) break;
            items.Add(entry[0]);
        }
        return items.ToArray();
    }

    internal void Save(TransactionStates states, SenseState prior, int next, SenseState current)
    {
        // 门控和排队均通过后才移动一格。确认、历史覆盖和预约随外层根共同回滚。
        if (prior.Receipts.Length > 0)
        {
            states.Set(_previous[next], prior.Receipts);
            next = (next + 1) % _previous.Length;
        }
        states.Set(_head, new(current.Receipts[0], next, current.Baseline, current.Peak,
            current.Armed, current.Cursor, current.CoverageFrom, current.CoveredUntil, current.Gap));
    }
}
