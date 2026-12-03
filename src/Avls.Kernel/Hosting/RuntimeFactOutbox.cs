// ============================================================================
// 模块分层：Layer 2 - 进程内事实投递 (Avls.Kernel.Hosting)
// 文件职责：按提交顺序独立投递；事实失败与写队列互不传播。
// ============================================================================

using System.Threading.Channels;

namespace Avls.Kernel.Hosting;

internal sealed class RuntimeFactOutbox
{
    private static readonly AsyncLocal<int?> CallbackDepth = new();
    private readonly object _sync;
    private readonly RuntimeBoundaryOptions _options;
    private readonly Channel<Batch> _delivery = Channel.CreateUnbounded<Batch>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = true,
        AllowSynchronousContinuations = false
    });
    private readonly Task _reader;
    private int _pendingCount;
    private long _failureCount;

    internal RuntimeFactOutbox(object sync, RuntimeBoundaryOptions options)
    {
        _sync = sync;
        _options = options;
        _reader = Task.Run(DeliverAsync);
    }

    internal static bool IsInsideObserver => CallbackDepth.Value.HasValue;
    internal static int ChildDepth => CallbackDepth.Value is { } depth ? checked(depth + 1) : 0;
    internal long FailureCount => Interlocked.Read(ref _failureCount);

    internal void Commit(IReadOnlyList<RuntimeFact> facts, int depth, CancellationToken ct, Action publishSnapshot)
    {
        lock (_sync)
        {
            var enqueue = facts.Count > 0 && !_options.Observers.IsEmpty;
            if (enqueue && facts.Count > _options.OutboxCapacity - _pendingCount)
                throw new RuntimeOutboxFullException();

            ct.ThrowIfCancellationRequested();
            if (enqueue)
            {
                // 写端只由写队列关闭。读端在访问监听器前越过同一把锁，确保看得到已发布快照。
                if (!_delivery.Writer.TryWrite(new Batch(facts, depth)))
                    throw new InvalidOperationException("事实投递已关闭。");
                _pendingCount += facts.Count;
            }
            publishSnapshot();
        }
    }

    internal Task CompleteAsync()
    {
        _delivery.Writer.TryComplete();
        return _reader;
    }

    private async Task DeliverAsync()
    {
        await foreach (var batch in _delivery.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            // 批次可能在写者替换快照之前出队，锁的交接是提交后才能调用外部代码的屏障。
            lock (_sync) { }
            foreach (var fact in batch.Facts)
            {
                foreach (var subscriber in _options.Observers)
                {
                    var previous = CallbackDepth.Value;
                    CallbackDepth.Value = batch.Depth;
                    try
                    {
                        await subscriber(fact).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        Interlocked.Increment(ref _failureCount);
                    }
                    finally
                    {
                        CallbackDepth.Value = previous;
                    }
                }
                lock (_sync)
                    _pendingCount--;
            }
        }
    }

    private sealed record Batch(IReadOnlyList<RuntimeFact> Facts, int Depth);
}

internal sealed class RuntimeOutboxFullException() : InvalidOperationException("事实投递容量不足，事务未提交。");
