// ============================================================================
// 模块分层：Layer 1 - Runtime Coordination（Avls.Kernel.Runtime）
// 文件职责：实现单逻辑写者串行门控与有界 FIFO 外部接纳队列 IngressCoordinator（R09），
//           严格区分“到达缓冲区”与“正式接纳提交”，提供同线程重入拒绝、接纳前取消、
//           背压拒绝、关闭协同以及安全边界零饥饿排空机制。
//           本锁绝不持有期间执行任何用户回调或外部异步等待。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Runtime;

/// <summary>
/// 表示一条尚处于外部未接纳缓冲区中的待接纳命令请求。
/// </summary>
/// <remarks>
/// 状态转换严格在 <see cref="IngressCoordinator"/> 内部短锁下通过 <see cref="State"/> 保护：
/// <c>Queued (0) -&gt; ClaimedForAdmission (1)</c> 或 <c>Queued (0) -&gt; Cancelled (2)</c> 或 <c>Queued (0) -&gt; Closed (3)</c>。
/// 一旦转为 <c>ClaimedForAdmission</c>，后续取消 <see cref="CancellationToken"/> 不能撤销已经开始或完成的正式接纳提交。
/// </remarks>
internal sealed class PendingIngressRequest
{
    internal const int StateQueued = 0;
    internal const int StateClaimed = 1;
    internal const int StateCancelled = 2;
    internal const int StateClosed = 3;

    private int _state = StateQueued;
    private CancellationTokenRegistration _cancellationRegistration;

    internal PendingIngressRequest(
        OperationToken operation,
        object? frozenPayload,
        LogicalInstant? requestedEffectiveAt,
        ImmutableArray<StatePrecondition> preconditions,
        CommandRejectionDisposition defaultDisposition,
        bool allowManualWhenBlocked)
    {
        Operation = operation;
        FrozenPayload = frozenPayload;
        RequestedEffectiveAt = requestedEffectiveAt;
        Preconditions = preconditions;
        DefaultDisposition = defaultDisposition;
        AllowManualWhenBlocked = allowManualWhenBlocked;
        Completion = new TaskCompletionSource<AdmissionReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal OperationToken Operation { get; }
    internal object? FrozenPayload { get; }
    internal LogicalInstant? RequestedEffectiveAt { get; }
    internal ImmutableArray<StatePrecondition> Preconditions { get; }
    internal CommandRejectionDisposition DefaultDisposition { get; }
    internal bool AllowManualWhenBlocked { get; }
    internal TaskCompletionSource<AdmissionReceipt> Completion { get; }

    internal int State => Volatile.Read(ref _state);

    internal void AttachCancellationRegistration(CancellationTokenRegistration registration) =>
        _cancellationRegistration = registration;

    internal bool TryTransition(int expected, int next) =>
        Interlocked.CompareExchange(ref _state, next, expected) == expected;

    internal void DisposeCancellationRegistration() => _cancellationRegistration.Dispose();
}

/// <summary>
/// 管理单逻辑写者独占权、同线程重入守卫与有界 FIFO 外部接纳队列（对应 R09）。
/// </summary>
/// <remarks>
/// <para>
/// 并发不变量：
/// 1) 任意时刻最多只有一个线程拥有写者身份（<c>_writerActive == true</c> 且 <c>_writerThreadId == currentThread</c>）；
/// 2) 内部互斥锁 <c>_lock</c> 仅用于队列入队/出队与写者状态切换（纳秒级），绝不在持锁期间调用事务回调或完成 <see cref="TaskCompletionSource{TResult}"/>；
/// 3) 任何写者在释放写者身份前，或在 <c>AdvanceTo</c> 每个安全提交边界上，都会按 FIFO 排空等待中的外部请求，
///    从而不依赖 OS 锁公平性或调用方 <c>Sleep</c> 即可保证外部输入在有界步数内获得正式接纳机会。
/// </para>
/// </remarks>
internal sealed class IngressCoordinator
{
    private readonly Lock _lock = new();
    private readonly Queue<PendingIngressRequest> _ingressQueue = new();
    private readonly Queue<TaskCompletionSource<bool>> _writerWaiters = new();
    private readonly int _maxIngressQueueCapacity;
    private readonly int _maxAdmissionsPerDrain;
    private readonly Func<PendingIngressRequest, AdmissionReceipt> _admitOnWriter;
    private readonly Action _onCloseFinalized;

    /// <summary>当前仍处于 Queued 状态的精确计数（已取消但尚未从队头惰性跳过的节点不占用背压配额）。</summary>
    private int _queuedActiveCount;

    /// <summary>指示当前是否存在活跃的单逻辑写者。</summary>
    private bool _writerActive;

    /// <summary>当前持有单逻辑写者身份的托管线程 ID；无写者时为 -1。</summary>
    private int _writerThreadId = -1;

    /// <summary>指示是否已收到关闭请求（新提交立即拒绝，活跃写者在下一安全边界退出）。</summary>
    private volatile bool _closing;

    /// <summary>指示关闭流程是否已彻底完成（所有未接纳请求已拒绝且无活跃写者）。</summary>
    private volatile bool _closed;

    /// <summary>用于通知并发调用 <see cref="Close"/> 的线程等待活跃写者安全退出。</summary>
    private readonly TaskCompletionSource<bool> _closedCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal IngressCoordinator(
        int maxIngressQueueCapacity,
        int maxAdmissionsPerDrain,
        Func<PendingIngressRequest, AdmissionReceipt> admitOnWriter,
        Action onCloseFinalized)
    {
        _maxIngressQueueCapacity = maxIngressQueueCapacity;
        _maxAdmissionsPerDrain = maxAdmissionsPerDrain;
        _admitOnWriter = admitOnWriter;
        _onCloseFinalized = onCloseFinalized;
    }

    /// <summary>指示是否已请求关闭或已完成关闭。</summary>
    internal bool IsClosingOrClosed => _closing || _closed;

    /// <summary>指示是否已彻底关闭。</summary>
    internal bool IsClosed => _closed;

    /// <summary>指示当前调用线程是否正持有该运行实例的单逻辑写者身份。</summary>
    internal bool IsCurrentThreadWriter => Volatile.Read(ref _writerThreadId) == Environment.CurrentManagedThreadId;

    /// <summary>获取当前外部未接纳缓冲区中仍处于等待状态的请求数。</summary>
    internal int BufferedCount
    {
        get
        {
            using (_lock.EnterScope())
            {
                return _queuedActiveCount;
            }
        }
    }

    /// <summary>指示外部缓冲区中是否存在待接纳的有效请求（供安全边界检查）。</summary>
    internal bool HasWaitingIngress
    {
        get
        {
            using (_lock.EnterScope())
            {
                return _queuedActiveCount > 0;
            }
        }
    }

    /// <summary>
    /// 拒绝从同一运行实例的活动写者回调内部重入任何写/控制入口，避免自死锁并维护事务原子性。
    /// </summary>
    internal void ThrowIfReentrant(Action<Exception>? onReentryPoison = null)
    {
        if (IsCurrentThreadWriter)
        {
            var error = new InvalidOperationException(
                "Reentrant invocation of runtime writer entry point from inside an active transaction, query, constraint, or callback is prohibited.");
            onReentryPoison?.Invoke(error);
            throw error;
        }
    }

    /// <summary>
    /// 将已冻结的外部命令放入有界 FIFO 接纳队列；若当前无活跃写者，则当前线程立即担任写者完成排空接纳。
    /// </summary>
    internal Task<AdmissionReceipt> EnqueueSubmissionAsync(
        PendingIngressRequest request,
        CancellationToken cancellationToken,
        Action<Exception>? onReentryPoison = null)
    {
        // 1. 严禁写者线程在同步回调内向自身排队或同步等待，否则必导致死锁或破坏事务隔离。
        ThrowIfReentrant(onReentryPoison);

        // 2. 若令牌在入队前已取消，直接返回 Cancelled（绝不触碰权威根）。
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(new AdmissionReceipt(
                AdmissionStatus.Cancelled,
                null,
                null,
                null,
                null,
                null,
                "Submission was cancelled prior to ingress buffering."));
        }

        var becameWriter = false;

        using (_lock.EnterScope())
        {
            // 3. 关闭中的实例立即拒绝所有新外部提交。
            if (_closing || _closed)
            {
                return Task.FromResult(new AdmissionReceipt(
                    AdmissionStatus.Closed,
                    null,
                    null,
                    null,
                    null,
                    null,
                    "Runtime is closing or closed."));
            }

            // 4. 校验未接纳缓冲区背压上限；满载时立即返回 Backpressure，不丢弃既有等待请求。
            if (_queuedActiveCount >= _maxIngressQueueCapacity)
            {
                return Task.FromResult(new AdmissionReceipt(
                    AdmissionStatus.Backpressure,
                    null,
                    null,
                    null,
                    null,
                    null,
                    $"Ingress buffer capacity ({_maxIngressQueueCapacity}) reached."));
            }

            _ingressQueue.Enqueue(request);
            _queuedActiveCount++;

            // 5. 若当前无活跃写者，直接由本线程接管写者角色立即完成接纳，避免额外线程切换延迟。
            if (!_writerActive)
            {
                _writerActive = true;
                Volatile.Write(ref _writerThreadId, Environment.CurrentManagedThreadId);
                becameWriter = true;
            }
        }

        // 6. 仅对未立即成为写者且可取消的令牌注册“接纳前取消”回调；
        //    若写者已先一步将请求转为 StateClaimed，则取消回调为空操作，不撤销正式接纳。
        if (!becameWriter && cancellationToken.CanBeCanceled)
        {
            var reg = cancellationToken.Register(static state =>
            {
                var (coord, req) = ((IngressCoordinator, PendingIngressRequest))state!;
                coord.TryCancelQueuedRequest(req);
            }, (this, request));
            request.AttachCancellationRegistration(reg);
        }

        if (becameWriter)
        {
            try
            {
                DrainIngressOnWriter(maxCount: int.MaxValue);
            }
            finally
            {
                ReleaseWriter();
            }
        }

        return request.Completion.Task;
    }

    /// <summary>
    /// 同步获取单逻辑写者独占权并执行 <paramref name="action"/>；
    /// 获取前会先排空一批等待接纳的外部请求以防连续控制调用饿死外部输入（R09）。
    /// </summary>
    internal T ExecuteExclusive<T>(Func<T> action, bool drainBeforeAction = true, Action<Exception>? onReentryPoison = null)
    {
        ThrowIfReentrant(onReentryPoison);
        AcquireWriter();
        try
        {
            if (drainBeforeAction && !_closing && !_closed)
            {
                DrainIngressOnWriter(_maxAdmissionsPerDrain);
            }

            return action();
        }
        finally
        {
            ReleaseWriter();
        }
    }

    /// <summary>
    /// 仅限当前活跃单逻辑写者在安全提交边界（无打开事务草稿时）调用，按 FIFO 排空至多 <paramref name="maxCount"/> 条等待请求。
    /// </summary>
    /// <returns>本轮实际尝试正式接纳（进入 <see cref="AdmissionStatus.Admitted"/>）的请求数。</returns>
    internal int DrainIngressOnWriter(int? maxCount = null)
    {
        var limit = maxCount ?? _maxAdmissionsPerDrain;
        var admittedCount = 0;
        var processed = 0;
        List<(PendingIngressRequest Req, AdmissionReceipt Receipt)>? completed = null;

        while (processed < limit)
        {
            PendingIngressRequest? next = null;
            var rejectAsClosed = false;

            using (_lock.EnterScope())
            {
                while (_ingressQueue.Count > 0)
                {
                    var candidate = _ingressQueue.Dequeue();
                    if (candidate.State != PendingIngressRequest.StateQueued)
                    {
                        // 惰性跳过已在入队期间取消的占位项。
                        continue;
                    }

                    if (_closing || _closed)
                    {
                        if (candidate.TryTransition(PendingIngressRequest.StateQueued, PendingIngressRequest.StateClosed))
                        {
                            _queuedActiveCount--;
                            next = candidate;
                            rejectAsClosed = true;
                            break;
                        }

                        continue;
                    }

                    if (candidate.TryTransition(PendingIngressRequest.StateQueued, PendingIngressRequest.StateClaimed))
                    {
                        _queuedActiveCount--;
                        next = candidate;
                        break;
                    }
                }
            }

            if (next is null)
            {
                break;
            }

            next.DisposeCancellationRegistration();

            AdmissionReceipt receipt;
            if (rejectAsClosed)
            {
                receipt = new AdmissionReceipt(
                    AdmissionStatus.Closed,
                    null,
                    null,
                    null,
                    null,
                    null,
                    "Runtime closed before buffered request could be admitted.");
            }
            else
            {
                // 在释放 _lock 后以单逻辑写者身份执行正式接纳提交，绝不在队列锁内发布 CommitRoot。
                receipt = _admitOnWriter(next);
                if (receipt.IsAdmitted)
                {
                    admittedCount++;
                }
            }

            processed++;
            completed ??= [];
            completed.Add((next, receipt));
        }

        // 所有回执通知均在锁外异步延续完成，防止外部 await 延续抢占写者栈。
        if (completed is not null)
        {
            foreach (var (req, receipt) in completed)
            {
                req.Completion.TrySetResult(receipt);
            }
        }

        return admittedCount;
    }

    /// <summary>
    /// 幂等发起关闭：拒绝所有尚未正式接纳的缓冲请求，并等待当前活跃写者在下一安全提交边界退出。
    /// </summary>
    internal void Close(Action<Exception>? onReentryPoison = null)
    {
        ThrowIfReentrant(onReentryPoison);

        List<PendingIngressRequest>? toReject = null;
        var finalizeImmediately = false;

        using (_lock.EnterScope())
        {
            if (_closed)
            {
                return;
            }

            _closing = true;
            toReject = DrainAllQueuedForCloseLocked();

            if (!_writerActive)
            {
                _writerActive = true;
                Volatile.Write(ref _writerThreadId, Environment.CurrentManagedThreadId);
                finalizeImmediately = true;
            }
        }

        CompleteRejectedForClose(toReject);

        if (finalizeImmediately)
        {
            try
            {
                FinalizeCloseOnWriter();
            }
            finally
            {
                ReleaseWriter();
            }
        }
        else
        {
            // 等待当前活跃写者在安全提交边界退出并完成关闭收尾。
            _closedCompletion.Task.GetAwaiter().GetResult();
        }
    }

    private void TryCancelQueuedRequest(PendingIngressRequest request)
    {
        var cancelled = false;
        using (_lock.EnterScope())
        {
            if (request.TryTransition(PendingIngressRequest.StateQueued, PendingIngressRequest.StateCancelled))
            {
                _queuedActiveCount--;
                cancelled = true;
            }
        }

        if (cancelled)
        {
            request.DisposeCancellationRegistration();
            request.Completion.TrySetResult(new AdmissionReceipt(
                AdmissionStatus.Cancelled,
                null,
                null,
                null,
                null,
                null,
                "Submission was cancelled before formal admission into CommitRoot."));
        }
    }

    private void AcquireWriter()
    {
        TaskCompletionSource<bool>? waiter = null;
        using (_lock.EnterScope())
        {
            if (!_writerActive)
            {
                _writerActive = true;
                Volatile.Write(ref _writerThreadId, Environment.CurrentManagedThreadId);
                return;
            }

            waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _writerWaiters.Enqueue(waiter);
        }

        waiter.Task.GetAwaiter().GetResult();
        Volatile.Write(ref _writerThreadId, Environment.CurrentManagedThreadId);
    }

    private void ReleaseWriter()
    {
        // 在真正交出写者身份之前，若无其他控制等待者且仍有等待接纳的请求（或待收尾的关闭），
        // 由当前线程原地收口，彻底杜绝“最后入队者无人唤醒”的竞态窗口。
        while (true)
        {
            List<PendingIngressRequest>? closeRejects = null;
            var shouldFinalizeClose = false;
            var shouldDrainIngress = false;
            TaskCompletionSource<bool>? nextWaiter = null;

            using (_lock.EnterScope())
            {
                if (_closing && !_closed)
                {
                    closeRejects = DrainAllQueuedForCloseLocked();
                    shouldFinalizeClose = true;
                }
                else if (!_closing && !_closed && _queuedActiveCount > 0)
                {
                    shouldDrainIngress = true;
                }
                else if (_writerWaiters.Count > 0)
                {
                    // 直接将 _writerActive 接力移交给队列头部的下一个控制等待者（FIFO 公平）。
                    nextWaiter = _writerWaiters.Dequeue();
                    Volatile.Write(ref _writerThreadId, -1);
                }
                else
                {
                    _writerActive = false;
                    Volatile.Write(ref _writerThreadId, -1);
                    return;
                }
            }

            if (closeRejects is not null)
            {
                CompleteRejectedForClose(closeRejects);
            }

            if (shouldFinalizeClose)
            {
                FinalizeCloseOnWriter();
                continue;
            }

            if (shouldDrainIngress)
            {
                DrainIngressOnWriter(_maxAdmissionsPerDrain);
                continue;
            }

            if (nextWaiter is not null)
            {
                nextWaiter.TrySetResult(true);
                return;
            }
        }
    }

    private void FinalizeCloseOnWriter()
    {
        if (!_closed)
        {
            _onCloseFinalized();
            _closed = true;
            _closedCompletion.TrySetResult(true);
        }
    }

    private List<PendingIngressRequest>? DrainAllQueuedForCloseLocked()
    {
        List<PendingIngressRequest>? rejected = null;
        while (_ingressQueue.Count > 0)
        {
            var req = _ingressQueue.Dequeue();
            if (req.TryTransition(PendingIngressRequest.StateQueued, PendingIngressRequest.StateClosed))
            {
                _queuedActiveCount--;
                rejected ??= [];
                rejected.Add(req);
            }
        }

        return rejected;
    }

    private static void CompleteRejectedForClose(List<PendingIngressRequest>? rejected)
    {
        if (rejected is null)
        {
            return;
        }

        foreach (var req in rejected)
        {
            req.DisposeCancellationRegistration();
            req.Completion.TrySetResult(new AdmissionReceipt(
                AdmissionStatus.Closed,
                null,
                null,
                null,
                null,
                null,
                "Runtime closed before buffered request could be admitted."));
        }
    }
}
