// ============================================================================
// 模块分层：Layer 2 - 单写者运行时 (Avls.Kernel.Hosting)
// 文件职责：排队处理通用命令与逻辑时间推进，原子发布不可变状态，不解释载荷。
// ============================================================================

using System.Threading.Channels;
using Avls.Kernel.Common;

namespace Avls.Kernel.Hosting;

/// <summary>单个运行时实例中的唯一写入协调者。</summary>
/// <remarks>
/// 工作按接纳顺序由单读者处理；发布锁只保护快照引用和关闭/接纳边界，不执行模块回调。
/// 本类型不定义任何默认领域对象、时区、计时脉冲或外部服务。
/// </remarks>
public sealed class RuntimeCoordinator : IAsyncDisposable
{
    private static readonly AsyncLocal<bool> InWriteCallback = new();
    internal static bool IsInsideWriteCallback => InWriteCallback.Value;
    private readonly object _sync = new();
    private readonly Channel<IWork> _queue;
    private readonly Task _writer;
    private readonly RuntimeBoundaryOptions _boundaries;
    private readonly RuntimeFactOutbox _outbox;
    private readonly Dictionary<(NamespaceId Owner, string Name), RuntimeCommandRegistration> _registrations = [];
    private readonly HashSet<NamespaceId> _registeredOwners = [];
    private readonly Dictionary<(NamespaceId Owner, Guid Id), (RuntimeCommand Command, RuntimeCommandResult Result)> _processed = [];
    private readonly Queue<(NamespaceId Owner, Guid Id)> _processedOrder = [];
    private readonly int _deduplicationCapacity;
    private RuntimeSnapshot _snapshot;
    private bool _closed;

    /// <summary>初始化没有模块、无默认领域行为的运行时。</summary>
    /// <param name="initialTime">显式初始逻辑时刻；快照以 UTC 规范化，版本从 0 开始。</param>
    public RuntimeCoordinator(DateTimeOffset initialTime) : this(initialTime, []) { }

    /// <summary>初始化一个具有固定可信命令注册和有界写队列的运行时。</summary>
    /// <param name="initialTime">显式初始逻辑时刻。</param>
    /// <param name="registrations">复制到运行时的固定注册项；同一模块的命令名称不能重复。</param>
    /// <param name="queueCapacity">等待工作的容量（不含在途），必须为正。</param>
    /// <param name="deduplicationCapacity">保留的成功命令数，必须为正；超界先移除最早的成功回执。</param>
    /// <exception cref="ArgumentNullException">注册集合或集合项为空。</exception>
    /// <exception cref="ArgumentOutOfRangeException">容量不是正数。</exception>
    /// <exception cref="ArgumentException">注册键重复。</exception>
    public RuntimeCoordinator(DateTimeOffset initialTime, IEnumerable<RuntimeCommandRegistration> registrations,
        int queueCapacity = 256, int deduplicationCapacity = 4096)
        : this(initialTime, registrations, new RuntimeBoundaryOptions(), queueCapacity, deduplicationCapacity) { }

    /// <summary>初始化固定命令、逻辑区间、事实监听和预算。</summary>
    /// <param name="initialTime">显式初始逻辑时刻。</param>
    /// <param name="registrations">固定可信命令注册。</param>
    /// <param name="boundaries">宿主冻结的区间、事实与预算配置。</param>
    /// <param name="queueCapacity">等待工作的最大数量，必须为正。</param>
    /// <param name="deduplicationCapacity">保留的成功命令回执上限，必须为正。</param>
    /// <exception cref="ArgumentNullException">注册、配置或集合项为空。</exception>
    /// <exception cref="ArgumentOutOfRangeException">容量不是正数。</exception>
    /// <exception cref="ArgumentException">注册键重复。</exception>
    public RuntimeCoordinator(DateTimeOffset initialTime, IEnumerable<RuntimeCommandRegistration> registrations,
        RuntimeBoundaryOptions boundaries, int queueCapacity = 256, int deduplicationCapacity = 4096)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        ArgumentNullException.ThrowIfNull(boundaries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(queueCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(deduplicationCapacity);
        foreach (var registration in registrations)
        {
            ArgumentNullException.ThrowIfNull(registration);
            if (!_registrations.TryAdd((registration.Owner, registration.Name), registration))
                throw new ArgumentException("同一模块的命令名称重复。", nameof(registrations));
            _registeredOwners.Add(registration.Owner);
        }

        _snapshot = new RuntimeSnapshot(0, initialTime);
        _deduplicationCapacity = deduplicationCapacity;
        _boundaries = boundaries;
        foreach (var registration in boundaries.Intervals)
            _registeredOwners.Add(registration.Owner);
        _outbox = new RuntimeFactOutbox(_sync, boundaries);
        _queue = Channel.CreateBounded<IWork>(new BoundedChannelOptions(queueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });
        _writer = Task.Run(ProcessQueueAsync);
    }

    /// <summary>累计失败的事实监听回调次数；计数不修改运行时数据 revision。</summary>
    public long FactDeliveryFailureCount => _outbox.FailureCount;

    /// <summary>由宿主取得一个绑定到既有模块的调用入口；不要将协调器本身交给模块。</summary>
    /// <param name="owner">启动时已登记的模块标识。</param>
    /// <returns>不能覆盖调用身份的窄入口。</returns>
    /// <exception cref="ArgumentException">命名空间未登记。</exception>
    /// <exception cref="ObjectDisposedException">运行时已关闭。</exception>
    public RuntimeClient Bind(NamespaceId owner)
    {
        lock (_sync)
        {
            ThrowIfClosed();
            if (!_registeredOwners.Contains(owner))
                throw new ArgumentException("模块未注册。", nameof(owner));
            return new RuntimeClient(this, owner);
        }
    }

    /// <summary>获取不可变的已提交快照，不会读到正在执行的草稿。</summary>
    /// <returns>一个可以在协调器关闭之后继续使用的只读视图。</returns>
    /// <exception cref="ObjectDisposedException">运行时已关闭。</exception>
    public RuntimeSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            ThrowIfClosed();
            return _snapshot;
        }
    }

    /// <summary>通过同一写队列推进逻辑时钟，成功后整体发布快照。</summary>
    /// <param name="target">目标逻辑时刻；同一瞬时无操作，倒退不合法。</param>
    /// <param name="cancellationToken">提交前取消令牌。</param>
    /// <returns>表示本次推进已完成；无默认脉冲或墙钟补时。</returns>
    /// <exception cref="ObjectDisposedException">运行时已关闭。</exception>
    /// <exception cref="OperationCanceledException">提交前取消。</exception>
    /// <exception cref="ArgumentOutOfRangeException">目标早于当前逻辑时刻。</exception>
    /// <exception cref="InvalidOperationException">重入、队列饱和、预算耗尽或边界无法提交。</exception>
    /// <remarks>途中每个一次性定时器边界独立提交；若后续边界失败，早先已提交边界不会回滚。</remarks>
    public ValueTask AdvanceToAsync(DateTimeOffset target, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            ThrowIfClosed();
            cancellationToken.ThrowIfCancellationRequested();
            if (InWriteCallback.Value)
                throw new InvalidOperationException("事务回调不得等待写队列。");

            var depth = RuntimeFactOutbox.ChildDepth;
            if (depth > _boundaries.MaxCausalDepth)
                throw new InvalidOperationException("已达到事实因果深度上限。");
            var work = new Work<bool>(ct => AdvanceTime(target, depth, ct), cancellationToken);
            if (!_queue.Writer.TryWrite(work))
                throw new InvalidOperationException("运行时写队列已满。");
            return new ValueTask(work.Task);
        }
    }

    /// <summary>幂等关闭接纳并等待已接纳工作及事实投递退出，不再返回新快照。</summary>
    /// <returns>写队列和事实投递排空后完成。</returns>
    /// <exception cref="InvalidOperationException">写入或事实回调不得等待关闭自身所在的队列。</exception>
    public ValueTask DisposeAsync()
    {
        if (InWriteCallback.Value || RuntimeFactOutbox.IsInsideObserver)
            throw new InvalidOperationException("运行时回调不得等待关闭队列。");

        lock (_sync)
        {
            if (!_closed)
            {
                _closed = true;
                _queue.Writer.TryComplete();
            }
            return new ValueTask(_writer);
        }
    }

    internal ValueTask<RuntimeCommandResult> SubmitCommand(NamespaceId owner, RuntimeCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        lock (_sync)
        {
            ThrowIfClosed();
            cancellationToken.ThrowIfCancellationRequested();
            if (InWriteCallback.Value)
                return ValueTask.FromResult(new RuntimeCommandResult(RuntimeCommandStatus.Rejected, _snapshot.Revision, "reentrant_write"));

            var depth = RuntimeFactOutbox.ChildDepth;
            if (depth > _boundaries.MaxCausalDepth)
                return ValueTask.FromResult(new RuntimeCommandResult(RuntimeCommandStatus.Rejected, _snapshot.Revision, "causality_limit"));
            var work = new Work<RuntimeCommandResult>(ct => ExecuteCommand(owner, command, depth, ct), cancellationToken);
            return _queue.Writer.TryWrite(work)
                ? new ValueTask<RuntimeCommandResult>(work.Task)
                : ValueTask.FromResult(new RuntimeCommandResult(RuntimeCommandStatus.Rejected, _snapshot.Revision, "queue_full"));
        }
    }

    private RuntimeCommandResult ExecuteCommand(NamespaceId owner, RuntimeCommand command, int depth, CancellationToken ct)
    {
        var before = _snapshot;
        var key = (owner, command.Id);
        if (_processed.TryGetValue(key, out var processed))
            return processed.Command.SameRequest(command) ? processed.Result : Conflicted("command_id_reused");
        if (command.ExpectedRevision is { } expected && expected != before.Revision)
            return Conflicted("revision_mismatch");
        if (!_registrations.TryGetValue((owner, command.Name), out var registration))
            return new(RuntimeCommandStatus.Rejected, before.Revision, "handler_missing");

        RuntimeDraft draft;
        try
        {
            draft = CreateDraft(before, before.Now, depth);
            var accepted = RunHandler(registration, command, draft, ct);
            if (draft.RejectedPlan is { } rejected)
                return new(RuntimeCommandStatus.Rejected, before.Revision, "plan_" + rejected.Code);
            if (!accepted)
                return new(RuntimeCommandStatus.Rejected, before.Revision, "handler_rejected");
            Publish(draft, ct);
        }
        catch (RuntimeOutboxFullException)
        {
            ct.ThrowIfCancellationRequested();
            return new(RuntimeCommandStatus.Rejected, before.Revision, "outbox_full");
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            return new(RuntimeCommandStatus.Fault, before.Revision, "handler_fault");
        }

        // 同一写队列在回执记入之前不处理下一项；提交之后不改报 Fault 或取消。
        var result = new RuntimeCommandResult(RuntimeCommandStatus.Success, draft.Revision);
        _processed.Add(key, (command, result));
        _processedOrder.Enqueue(key);
        if (_processedOrder.Count > _deduplicationCapacity)
            _processed.Remove(_processedOrder.Dequeue());
        return result;

        RuntimeCommandResult Conflicted(string code) => new(RuntimeCommandStatus.Conflict, before.Revision, code);
    }

    private static bool RunHandler(RuntimeCommandRegistration registration, RuntimeCommand command,
        RuntimeDraft draft, CancellationToken ct)
    {
        var previous = InWriteCallback.Value;
        InWriteCallback.Value = true;
        try
        {
            var vetoed = registration.Veto?.Invoke(draft.Before, command) == true;
            ct.ThrowIfCancellationRequested();
            if (vetoed)
                return false;

            var scope = new RuntimeTransaction(draft, registration.Owner, command.Id);
            try
            {
                var accepted = registration.Handle(scope, command);
                ct.ThrowIfCancellationRequested();
                return accepted;
            }
            finally
            {
                scope.End();
            }
        }
        finally
        {
            InWriteCallback.Value = previous;
        }
    }

    private RuntimeDraft CreateDraft(RuntimeSnapshot before, DateTimeOffset now, int depth) =>
        new(before, now, depth, _boundaries.OutboxCapacity, HasHandler, _boundaries.PlanGrants);

    private bool HasHandler(NamespaceId owner, string name) => _registrations.ContainsKey((owner, name));

    private bool AdvanceTime(DateTimeOffset target, int depth, CancellationToken ct)
    {
        var utc = target.ToUniversalTime();
        if (utc < _snapshot.Now)
            throw new ArgumentOutOfRangeException(nameof(target), "逻辑时间不得倒退。");
        ct.ThrowIfCancellationRequested();

        var segments = 0;
        while (_snapshot.Now < utc)
        {
            ct.ThrowIfCancellationRequested();
            if (segments == _boundaries.MaxBoundariesPerAdvance)
                throw new InvalidOperationException("单次推进已达到边界预算，早先边界已保留。");
            segments++;

            // 1. 只从已提交视图确定下一个边界；不允许新区间使用 t1 的决定回填 t0。
            var before = _snapshot;
            var next = before.Ledger.CutAtExpiry(utc);
            foreach (var timer in before.Timers.Values)
                if (timer.DueAt < next)
                    next = timer.DueAt;
            var draft = CreateDraft(before, next, depth);
            draft.Ledger = before.Ledger.Advance(before.Now, next, draft.Revision);
            RunIntervals(draft, ct);

            // 2. 到期处理器共享该草稿；前一个处理器可能取消同边界后续项。
            var due = draft.Timers.Where(item => item.Value.DueAt == next)
                .OrderBy(item => item.Value.Sequence).ToArray();
            foreach (var (key, timer) in due)
            {
                ct.ThrowIfCancellationRequested();
                // 同一键可能已被取消并为未来重新注册；不能把替换项当作原到期项。
                if (!draft.Timers.TryGetValue(key, out var current) || current.Sequence != timer.Sequence)
                    continue;
                draft.Timers = draft.Timers.Remove(key);
                if (!RunHandler(_registrations[(key.Owner, timer.Command.Name)], timer.Command, draft, ct))
                    throw new InvalidOperationException("定时处理被拒绝，当前边界未提交。");
                CheckPlan(draft);
            }

            // 3. 时间、状态、计时器和事实一次生效；失败不会移动这个边界。
            Publish(draft, ct);
        }
        return true;
    }

    private void RunIntervals(RuntimeDraft draft, CancellationToken ct)
    {
        var interval = new RuntimeInterval(draft.Before.Now, draft.Now);
        var previous = InWriteCallback.Value;
        InWriteCallback.Value = true;
        try
        {
            foreach (var registration in _boundaries.Intervals)
            {
                ct.ThrowIfCancellationRequested();
                var scope = new RuntimeTransaction(draft, registration.Owner);
                try
                {
                    if (!registration.Handle(scope, interval))
                    {
                        ct.ThrowIfCancellationRequested();
                        throw new InvalidOperationException("区间推进被拒绝，当前边界未提交。");
                    }
                    CheckPlan(draft);
                }
                finally
                {
                    scope.End();
                }
            }
        }
        finally
        {
            InWriteCallback.Value = previous;
        }
    }

    private void Publish(RuntimeDraft draft, CancellationToken ct)
    {
        CheckPlan(draft);
        var next = new RuntimeSnapshot(draft.Revision, draft.Now, draft.States, draft.Timers, draft.TimerSequence, draft.Ledger);
        _outbox.Commit(draft.Facts, draft.Depth, ct, () => _snapshot = next);
    }

    private static void CheckPlan(RuntimeDraft draft)
    {
        if (draft.RejectedPlan is { } invalid)
            throw new InvalidOperationException($"执行计划被拒绝，边界未提交：{invalid.Code}。");
    }

    private async Task ProcessQueueAsync()
    {
        try
        {
            await foreach (var work in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
                work.Run();
        }
        finally
        {
            await _outbox.CompleteAsync().ConfigureAwait(false);
        }
    }

    private void ThrowIfClosed() => ObjectDisposedException.ThrowIf(_closed, this);

    private interface IWork { void Run(); }

    private sealed class Work<T>(Func<CancellationToken, T> execute, CancellationToken token) : IWork
    {
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<T> Task => _completion.Task;

        public void Run()
        {
            try
            {
                token.ThrowIfCancellationRequested();
                _completion.SetResult(execute(token));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _completion.SetCanceled(token);
            }
            catch (Exception e)
            {
                _completion.SetException(e);
            }
        }
    }
}
