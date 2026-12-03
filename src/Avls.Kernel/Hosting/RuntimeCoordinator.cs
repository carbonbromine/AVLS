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
    private readonly object _sync = new();
    private readonly Channel<IWork> _queue;
    private readonly Task _writer;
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
    {
        ArgumentNullException.ThrowIfNull(registrations);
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
        _queue = Channel.CreateBounded<IWork>(new BoundedChannelOptions(queueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });
        _writer = Task.Run(ProcessQueueAsync);
    }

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
    /// <exception cref="InvalidOperationException">写回调重入或队列已满。</exception>
    public ValueTask AdvanceToAsync(DateTimeOffset target, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            ThrowIfClosed();
            cancellationToken.ThrowIfCancellationRequested();
            if (InWriteCallback.Value)
                throw new InvalidOperationException("事务回调不得等待写队列。");

            var work = new Work<bool>(ct => AdvanceTime(target, ct), cancellationToken);
            if (!_queue.Writer.TryWrite(work))
                throw new InvalidOperationException("运行时写队列已满。");
            return new ValueTask(work.Task);
        }
    }

    /// <summary>幂等关闭接纳并等待已接纳工作退出；不再返回新的查询快照。</summary>
    /// <returns>写队列排空后完成。</returns>
    /// <exception cref="InvalidOperationException">写回调不得关闭协调器并等待自身。</exception>
    public ValueTask DisposeAsync()
    {
        if (InWriteCallback.Value)
            throw new InvalidOperationException("事务回调不得关闭写队列。");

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

            var work = new Work<RuntimeCommandResult>(ct => ExecuteCommand(owner, command, ct), cancellationToken);
            return _queue.Writer.TryWrite(work)
                ? new ValueTask<RuntimeCommandResult>(work.Task)
                : ValueTask.FromResult(new RuntimeCommandResult(RuntimeCommandStatus.Rejected, _snapshot.Revision, "queue_full"));
        }
    }

    private RuntimeCommandResult ExecuteCommand(NamespaceId owner, RuntimeCommand command, CancellationToken ct)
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
            draft = new RuntimeDraft(before, before.Now);
            if (!RunHandler(registration, command, draft, ct))
                return new(RuntimeCommandStatus.Rejected, before.Revision, "handler_rejected");
            Publish(draft, ct);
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

            var scope = new RuntimeTransaction(draft, registration.Owner);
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

    private bool AdvanceTime(DateTimeOffset target, CancellationToken ct)
    {
        var before = _snapshot;
        var utc = target.ToUniversalTime();
        if (utc < before.Now)
            throw new ArgumentOutOfRangeException(nameof(target), "逻辑时间不得倒退。");
        if (utc == before.Now)
            ct.ThrowIfCancellationRequested();
        else
            Publish(new RuntimeDraft(before, utc), ct);
        return true;
    }

    private void Publish(RuntimeDraft draft, CancellationToken ct)
    {
        var next = new RuntimeSnapshot(draft.Revision, draft.Now, draft.States);
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            _snapshot = next;
        }
    }

    private async Task ProcessQueueAsync()
    {
        await foreach (var work in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            work.Run();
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
