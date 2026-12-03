// ============================================================================
// 模块分层：Layer 2 - 进程内通用执行组 (Avls.Kernel.Execution)
// 文件职责：管理有界排队和物理租约；结果命令交给原单写者作最新状态校验。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Common;
using Avls.Kernel.Hosting;

namespace Avls.Kernel.Execution;

/// <summary>由可信宿主创建的有界执行组。组内状态不替代运行时或模块的已提交状态。</summary>
/// <remarks>调用方轮询领取和驱动到期；没有后台计时器、内置执行器或外部 I/O。禁止在写事务中调用。</remarks>
public sealed class RuntimeExecutionQueue : IDisposable
{
    private readonly object _sync = new();
    private readonly RuntimeClient _client;
    private readonly string _resultCommand;
    private readonly RuntimeExecutionOptions _options;
    private readonly TimeProvider _clock;
    private readonly LinkedList<Entry> _pending = [];
    private readonly HashSet<Entry> _physical = [];
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly Dictionary<string, Entry> _idempotency = new(StringComparer.Ordinal);
    private readonly Queue<Entry> _history = [];
    private bool _closed;

    /// <summary>结果只能以这个宿主绑定的模块身份进入原运行时。</summary>
    public NamespaceId Owner => _client.Owner;

    /// <summary>创建一个可选、独立的执行组。</summary>
    /// <param name="client">运行时颁发的模块身份；必须属于结果处理器。</param>
    /// <param name="resultCommand">宿主注册的结果命令名；缺失时会正常拒绝交付。</param>
    /// <param name="options">组的并发和单调时长预算。</param>
    /// <param name="timeProvider">用于比较单调时间；缺省使用系统单调时间。</param>
    /// <exception cref="ArgumentNullException">没有提供客户端。</exception>
    /// <exception cref="ArgumentException">结果命令名非法。</exception>
    public RuntimeExecutionQueue(RuntimeClient client, string resultCommand, RuntimeExecutionOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        _resultCommand = RuntimeCommand.RequireKey(resultCommand, nameof(resultCommand));
        _options = options ?? new RuntimeExecutionOptions();
        _clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>接纳不可变请求或返回重放、冲突及饱和结果，从不隐式替换业务请求。</summary>
    /// <param name="request">待排队的稳定请求信封。</param>
    /// <returns>接纳结果与可用状态。</returns>
    /// <exception cref="ArgumentNullException">信封为空。</exception>
    /// <exception cref="ObjectDisposedException">组已关闭。</exception>
    /// <exception cref="InvalidOperationException">在写入事务中调用。</exception>
    public RuntimeExecutionAdmission Enqueue(RuntimeExecutionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        RejectWriteCallback();
        lock (_sync)
        {
            ThrowIfClosed();
            var now = _clock.GetTimestamp();
            Sweep(now);
            var old = _entries.GetValueOrDefault(request.Id);
            if (old is null && request.IdempotencyKey is { } key)
                old = _idempotency.GetValueOrDefault(key);
            if (old is not null)
                return old.Request.SameRequest(request)
                    ? new(ExecutionAdmission.Duplicate, Receipt(old))
                    : new(ExecutionAdmission.Conflict, null);
            if (_pending.Count >= _options.PendingCapacity)
                return new(ExecutionAdmission.QueueFull, null);

            var entry = new Entry(request, now);
            entry.Pending = _pending.AddLast(entry);
            _entries.Add(request.Id, entry);
            if (request.IdempotencyKey is { } dedup)
                _idempotency.Add(dedup, entry);
            return new(ExecutionAdmission.Enqueued, Receipt(entry));
        }
    }

    /// <summary>按稳定 FIFO 尝试占有一个空的物理槽，不代表实际操作已获得领域授权。</summary>
    /// <returns>空表示无可领请求、尚在防抖或物理槽被占用。</returns>
    /// <exception cref="ObjectDisposedException">组已关闭。</exception>
    /// <exception cref="InvalidOperationException">在写入事务中调用。</exception>
    public RuntimeExecutionLease? TryClaim()
    {
        RejectWriteCallback();
        lock (_sync)
        {
            ThrowIfClosed();
            var now = _clock.GetTimestamp();
            Sweep(now);
            if (_physical.Count >= _options.Parallelism || _pending.First?.Value is not { } entry ||
                _clock.GetElapsedTime(entry.EnqueuedAt, now) < _options.Debounce)
                return null;

            RemovePending(entry);
            entry.ClaimedAt = now;
            entry.Status = ExecutionStatus.Leased;
            var signaller = new CancellationTokenSource();
            entry.Signal = signaller;
            entry.Lease = new RuntimeExecutionLease(this, entry.Request, signaller.Token);
            _physical.Add(entry);
            return entry.Lease;
        }
    }

    /// <summary>撤销尚未开始交付结果的请求；已领取工作在确认释放前仍占物理槽。</summary>
    /// <param name="id">请求标识。</param>
    /// <returns>在线且确实从 Queued 或 Leased 转为 Cancelled 时为 true。</returns>
    /// <exception cref="InvalidOperationException">在写入事务中调用。</exception>
    public bool Cancel(Guid id)
    {
        RejectWriteCallback();
        lock (_sync)
        {
            if (_closed) return false;
            Sweep(_clock.GetTimestamp());
            if (!_entries.TryGetValue(id, out var entry) ||
                entry.Status is not (ExecutionStatus.Queued or ExecutionStatus.Leased))
                return false;
            Revoke(entry, ExecutionStatus.Cancelled, "cancelled");
            return true;
        }
    }

    /// <summary>在当前单调时刻观测过期请求和租约；不等待工作者。</summary>
    /// <exception cref="InvalidOperationException">在写入事务中调用。</exception>
    public void Poll()
    {
        RejectWriteCallback();
        lock (_sync)
        {
            if (!_closed) Sweep(_clock.GetTimestamp());
        }
    }

    /// <summary>查询当前组可见的技术回执，同时观测单调时间到期。</summary>
    /// <param name="id">请求标识。</param>
    /// <returns>不可变状态视图；未知或已逐出时为空。</returns>
    /// <exception cref="InvalidOperationException">在写入事务中调用。</exception>
    public RuntimeExecutionReceipt? Find(Guid id)
    {
        RejectWriteCallback();
        lock (_sync)
        {
            if (!_closed) Sweep(_clock.GetTimestamp());
            return _entries.TryGetValue(id, out var entry) ? Receipt(entry) : null;
        }
    }

    /// <summary>幂等停止接纳、撤销待领和已领工作；已进入写队列的交付继续裁决。</summary>
    /// <remarks>不阻塞外部执行；工作者仍必须确认释放。宿主先撤销工作，再关闭对应协调器。</remarks>
    /// <exception cref="InvalidOperationException">在写入事务中调用。</exception>
    public void Dispose()
    {
        RejectWriteCallback();
        lock (_sync)
        {
            if (_closed) return;
            _closed = true;
            while (_pending.First is { } first)
                Revoke(first.Value, ExecutionStatus.Cancelled, "group_closed");
            foreach (var entry in _physical)
                if (entry.Status == ExecutionStatus.Leased)
                    Revoke(entry, ExecutionStatus.Cancelled, "group_closed");
        }
    }

    internal RuntimeExecutionReceipt Fail(RuntimeExecutionLease lease, string reason)
    {
        RejectWriteCallback();
        var code = RuntimeCommand.RequireKey(reason, nameof(reason));
        lock (_sync)
        {
            if (!_closed) Sweep(_clock.GetTimestamp());
            if (!OwnsLease(lease, out var entry)) return Stale(lease);
            if (entry.Status == ExecutionStatus.Completing) return Receipt(entry);
            if (entry.Status == ExecutionStatus.Leased)
            {
                entry.Status = ExecutionStatus.Failed;
                entry.Code = code;
            }
            Release(entry);
            return Receipt(entry);
        }
    }

    internal async ValueTask<RuntimeExecutionReceipt> CompleteAsync(RuntimeExecutionLease lease, JsonElement? result)
    {
        RejectWriteCallback();
        JsonElement? payloadResult = result is { } json ? RuntimeCommand.CloneJson(json, nameof(result)) : null;
        Entry entry;
        lock (_sync)
        {
            if (!_closed) Sweep(_clock.GetTimestamp());
            if (!OwnsLease(lease, out entry)) return Stale(lease);
            if (entry.Status == ExecutionStatus.Completing) return Receipt(entry);
            if (entry.Status != ExecutionStatus.Leased)
            {
                Release(entry);
                return Receipt(entry);
            }
            // 这一步赢得一次性交付权。领域撤回仍走同一个协调器，在最新快照重验。
            entry.Status = ExecutionStatus.Completing;
        }

        RuntimeCommandResult? commandResult = null;
        string? failure = null;
        try
        {
            var envelope = JsonSerializer.SerializeToElement(new
            {
                requestId = lease.Request.Id,
                idempotencyKey = lease.Request.IdempotencyKey,
                relatedRevision = lease.Request.RelatedRevision,
                request = lease.Request.Payload,
                result = payloadResult
            });
            commandResult = await _client.ExecuteAsync(new RuntimeCommand(entry.DeliveryId, _resultCommand, payload: envelope))
                .ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            failure = "runtime_closed";
        }
        catch (Exception)
        {
            failure = "delivery_fault";
        }

        lock (_sync)
        {
            entry.Command = commandResult;
            entry.Code = failure ?? commandResult?.Code;
            entry.Status = commandResult switch
            {
                { Status: RuntimeCommandStatus.Success } => ExecutionStatus.Succeeded,
                { Status: RuntimeCommandStatus.Fault } or null => ExecutionStatus.Failed,
                _ => ExecutionStatus.ResultRejected
            };
            Release(entry);
            return Receipt(entry);
        }
    }

    private void Sweep(long now)
    {
        // 单项有效期可能比 FIFO 队首更短；扫描受待领容量约束。
        for (var node = _pending.First; node is not null;)
        {
            var entry = node.Value;
            node = node.Next;
            if (RequestExpired(entry, now))
                Revoke(entry, ExecutionStatus.Expired, "request_expired");
            else if (_clock.GetElapsedTime(entry.EnqueuedAt, now) >= _options.MaxQueueWait)
                Revoke(entry, ExecutionStatus.Expired, "queue_expired");
        }
        foreach (var lease in _physical)
        {
            if (lease.Status != ExecutionStatus.Leased) continue;
            if (RequestExpired(lease, now))
                Revoke(lease, ExecutionStatus.Expired, "request_expired");
            else if (_clock.GetElapsedTime(lease.ClaimedAt, now) >= _options.LeaseTimeout)
                Revoke(lease, ExecutionStatus.Expired, "lease_expired");
        }
    }

    private bool RequestExpired(Entry entry, long now) => entry.Request.ValidFor is { } duration &&
        _clock.GetElapsedTime(entry.EnqueuedAt, now) >= duration;

    private void Revoke(Entry entry, ExecutionStatus status, string code)
    {
        entry.Status = status;
        entry.Code = code;
        RemovePending(entry);
        if (entry.Signal is { } signal)
        {
            // CancelAsync 设置请求状态，但不在此锁内同步调用工作者的注册代码。
            entry.SignalCallbacks = ObserveSignalAsync(signal.CancelAsync());
        }
        else
            RememberTerminal(entry);
    }

    private void Release(Entry entry)
    {
        if (!_physical.Remove(entry)) return;
        if (entry.Signal is { } signal)
        {
            if (entry.SignalCallbacks is { } callbacks && !callbacks.IsCompleted)
                _ = DisposeSignalAfterCallbacksAsync(signal, callbacks);
            else
                signal.Dispose();
        }
        entry.Signal = null;
        RememberTerminal(entry);
    }

    private static async Task ObserveSignalAsync(Task callbacks)
    {
        try { await callbacks.ConfigureAwait(false); }
        catch (AggregateException) { /* 外部取消回调不改写执行组状态。 */ }
    }

    private static async Task DisposeSignalAfterCallbacksAsync(CancellationTokenSource signal, Task callbacks)
    {
        await callbacks.ConfigureAwait(false);
        signal.Dispose();
    }

    private void RemovePending(Entry entry)
    {
        if (entry.Pending is not { } link) return;
        _pending.Remove(link);
        entry.Pending = null;
    }

    private void RememberTerminal(Entry entry)
    {
        _history.Enqueue(entry);
        if (_history.Count <= _options.HistoryCapacity) return;
        var old = _history.Dequeue();
        _entries.Remove(old.Request.Id);
        if (old.Request.IdempotencyKey is { } key) _idempotency.Remove(key);
    }

    private bool OwnsLease(RuntimeExecutionLease lease, out Entry entry)
    {
        if (_entries.TryGetValue(lease.Request.Id, out var candidate) && ReferenceEquals(candidate.Lease, lease))
        {
            entry = candidate;
            return true;
        }
        entry = null!;
        return false;
    }

    private static RuntimeExecutionReceipt Receipt(Entry entry) =>
        new(entry.Request.Id, entry.Status, entry.Signal is not null, entry.Command, entry.Code);

    private static RuntimeExecutionReceipt Stale(RuntimeExecutionLease lease) =>
        new(lease.Request.Id, ExecutionStatus.Cancelled, false, Code: "stale_lease");

    private static void RejectWriteCallback()
    {
        if (RuntimeCoordinator.IsInsideWriteCallback)
            throw new InvalidOperationException("执行队列操作必须在写事务之外进行。");
    }

    private void ThrowIfClosed() => ObjectDisposedException.ThrowIf(_closed, this);

    private sealed class Entry(RuntimeExecutionRequest request, long enqueuedAt)
    {
        internal RuntimeExecutionRequest Request { get; } = request;
        internal long EnqueuedAt { get; } = enqueuedAt;
        internal Guid DeliveryId { get; } = Guid.NewGuid();
        internal long ClaimedAt { get; set; }
        internal ExecutionStatus Status { get; set; }
        internal LinkedListNode<Entry>? Pending { get; set; }
        internal CancellationTokenSource? Signal { get; set; }
        internal Task? SignalCallbacks { get; set; }
        internal RuntimeExecutionLease? Lease { get; set; }
        internal RuntimeCommandResult? Command { get; set; }
        internal string? Code { get; set; }
    }
}

/// <summary>一次领取的物理槽与结果交付能力。工作者完成、失败或放弃时必须结清。</summary>
public sealed class RuntimeExecutionLease : IDisposable
{
    private readonly RuntimeExecutionQueue _queue;

    internal RuntimeExecutionLease(RuntimeExecutionQueue queue, RuntimeExecutionRequest request, CancellationToken signal)
    {
        _queue = queue;
        Request = request;
        CancellationToken = signal;
    }

    /// <summary>稳定请求信封；不是互斥或领域行为权限。</summary>
    public RuntimeExecutionRequest Request { get; }

    /// <summary>撤销或超时的尽力通知；拒绝迟到结果不依赖工作者是否观察到它。</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>尝试提交一次不可变结果，然后释放物理槽；若已撤销则只释放、不提交。</summary>
    /// <param name="result">可选不透明 JSON；必须是已初始化的值。</param>
    /// <returns>运行时返回的结果；重复完成或迟到不会提交新的命令。</returns>
    public ValueTask<RuntimeExecutionReceipt> CompleteAsync(JsonElement? result = null) => _queue.CompleteAsync(this, result);

    /// <summary>标记执行失败并确认释放；已撤销时保留撤销结果。</summary>
    /// <param name="reason">非空本地技术原因码。</param>
    /// <returns>受影响请求的真实状态。</returns>
    public RuntimeExecutionReceipt Fail(string reason) => _queue.Fail(this, reason);

    /// <summary>放弃未结清租约并确认释放，不会把放弃当成成功；可幂等重复调用。</summary>
    public void Dispose() => _queue.Fail(this, "worker_abandoned");
}
