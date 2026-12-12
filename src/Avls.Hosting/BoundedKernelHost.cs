// ============================================================================
// 模块分层：Host / Adapter - 独立内核外并发有界宿主（Avls.Hosting）
// 文件职责：实现位于独立程序集 Avls.Hosting 中的并发有界宿主 BoundedKernelHost，仅通过
//           KernelDriverLease 独占窄边界驱动 KernelRuntime，保障安全点优先接纳（R31-F02）、
//           异步推进步数与提交记录双预算（R31-F03）、物理槽位 O(1) 取消回收及无死锁优雅关闭。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;

namespace Avls.Hosting;

/// <summary>
/// 位于独立宿主程序集 <c>Avls.Hosting</c> 中的并发接入与有界驱动宿主，隔离多线程外部请求与单逻辑驱动内核。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="BoundedKernelHost"/> 独占持有 <see cref="KernelDriverLease"/>，在每个安全点交替执行：
/// 1) 阶段 A：至多排空 <see cref="BoundedKernelHostOptions.MaxIngressAdmissionsPerBatch"/> 条物理排队请求；
/// 2) 阶段 B：执行步进与工作结算，并在每次单步结束后立即检查外部接纳队列——若新输入已到达则立即结束当前步进段，
///    确保外部命令或模型决策结果在紧邻的下一个逻辑安全点被接纳，而不跨越多个后续步进（R31-F02）。
/// </para>
/// <para>
/// 单次 <see cref="AdvanceToAsync(LogicalInstant, int?, int?, CancellationToken)"/> 请求受总步数与总提交记录数双预算约束（R31-F03），
/// 保证返回的 <see cref="AdvanceReceipt.Commits"/> 连续覆盖 <c>(StartRevision, EndRevision]</c> 且绝不无界增长。
/// </para>
/// </remarks>
public sealed partial class BoundedKernelHost : IDisposable
{
    private enum IngressRequestState
    {
        Queued = 0,
        Claimed = 1,
        Cancelled = 2,
        Closed = 3
    }

    private abstract class PendingIngressRequest
    {
        private readonly BoundedKernelHost _host;
        private CancellationTokenRegistration _ctRegistration;
        private bool _registrationDisposed;

        protected PendingIngressRequest(BoundedKernelHost host)
        {
            _host = host;
        }

        internal IngressRequestState State { get; set; } = IngressRequestState.Queued;

        internal LinkedListNode<PendingIngressRequest>? Node { get; set; }

        internal void AttachRegistration(CancellationTokenRegistration registration)
        {
            var disposeImmediately = false;
            lock (_host._queueSync)
            {
                if (_registrationDisposed || State != IngressRequestState.Queued)
                {
                    disposeImmediately = true;
                }
                else
                {
                    _ctRegistration = registration;
                }
            }

            if (disposeImmediately)
            {
                registration.Dispose();
            }
        }

        internal CancellationTokenRegistration DetachRegistrationLocked()
        {
            var reg = _ctRegistration;
            _ctRegistration = default;
            _registrationDisposed = true;
            return reg;
        }

        internal void CancelFromToken()
        {
            _host.CancelQueuedRequest(this);
        }

        internal abstract void ClearPayload();

        internal abstract void CompleteCancelled();

        internal abstract void CompleteClosed(LogicalInstant now, Revision revision);

        internal abstract void ProcessAdmissionInSlice(
            BoundedKernelHost host,
            ref ActiveAdvanceRequest? activeAdvance,
            List<Action> postSliceCompletions);
    }

    private sealed class ExecuteIngressRequest : PendingIngressRequest
    {
        private PreparedWorkRequest? _prepared;
        private readonly TaskCompletionSource<ExecuteReceipt> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ExecuteIngressRequest(BoundedKernelHost host, PreparedWorkRequest prepared)
            : base(host)
        {
            _prepared = prepared;
        }

        internal Task<ExecuteReceipt> Task => _tcs.Task;

        internal override void ClearPayload()
        {
            _prepared = null;
        }

        internal override void CompleteCancelled()
        {
            _tcs.TrySetResult(new ExecuteReceipt(
                ExecuteStatus.Cancelled,
                WorkId: null,
                LogicalInstant.Zero,
                Revision.Zero,
                Revision.Zero,
                HasResult: false,
                Result: default,
                Rejection: null,
                Diagnostic: "Queued Execute request was cancelled via CancellationToken before admission."));
        }

        internal override void CompleteClosed(LogicalInstant now, Revision revision)
        {
            _tcs.TrySetResult(new ExecuteReceipt(
                ExecuteStatus.Closed,
                WorkId: null,
                now,
                revision,
                revision,
                HasResult: false,
                Result: default,
                Rejection: null,
                Diagnostic: "Host closed before queued Execute request was admitted."));
        }

        internal override void ProcessAdmissionInSlice(
            BoundedKernelHost host,
            ref ActiveAdvanceRequest? activeAdvance,
            List<Action> postSliceCompletions)
        {
            host.CompleteActiveAdvanceIfCommitBudgetExhausted(ref activeAdvance, postSliceCompletions);

            var prepared = _prepared!;
            var admission = host._lease.AdmitPrepared(prepared);
            ClearPayload();
            host.RecordCommitOnActiveAdvance(activeAdvance, admission.Commit);

            if (admission.Status == AdmissionStatus.Accepted && admission.WorkId is WorkId workId)
            {
                var waiter = new ExecuteWaiter(workId, admission.Revision, _tcs);
                lock (host._queueSync)
                {
                    host._inFlightExecuteWaiters.Add(workId, waiter);
                }

                return;
            }

            postSliceCompletions.Add(() => CompleteAdmissionFailure(admission));
        }

        private void CompleteAdmissionFailure(AdmissionReceipt admission)
        {
            var status = MapAdmissionFailure(admission.Status);
            _tcs.TrySetResult(new ExecuteReceipt(
                status,
                WorkId: null,
                admission.Now,
                admission.Revision,
                admission.Revision,
                HasResult: false,
                Result: default,
                Rejection: null,
                Diagnostic: admission.Diagnostic) { Limit = admission.Limit });
        }
    }

    private sealed class ScheduleIngressRequest : PendingIngressRequest
    {
        private PreparedWorkRequest? _prepared;
        private readonly TaskCompletionSource<AdmissionReceipt> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ScheduleIngressRequest(BoundedKernelHost host, PreparedWorkRequest prepared)
            : base(host)
        {
            _prepared = prepared;
        }

        internal Task<AdmissionReceipt> Task => _tcs.Task;

        internal override void ClearPayload()
        {
            _prepared = null;
        }

        internal override void CompleteCancelled()
        {
            _tcs.TrySetResult(new AdmissionReceipt(
                AdmissionStatus.Cancelled,
                WorkId: null,
                LogicalInstant.Zero,
                Revision.Zero,
                Commit: null,
                Diagnostic: "Queued Schedule request was cancelled via CancellationToken before admission."));
        }

        internal override void CompleteClosed(LogicalInstant now, Revision revision)
        {
            _tcs.TrySetResult(new AdmissionReceipt(
                AdmissionStatus.Closed,
                WorkId: null,
                now,
                revision,
                Commit: null,
                Diagnostic: "Host closed before queued Schedule request was admitted."));
        }

        internal override void ProcessAdmissionInSlice(
            BoundedKernelHost host,
            ref ActiveAdvanceRequest? activeAdvance,
            List<Action> postSliceCompletions)
        {
            host.CompleteActiveAdvanceIfCommitBudgetExhausted(ref activeAdvance, postSliceCompletions);

            var prepared = _prepared!;
            var admission = host._lease.AdmitPrepared(prepared);
            ClearPayload();
            host.RecordCommitOnActiveAdvance(activeAdvance, admission.Commit);
            postSliceCompletions.Add(() => _tcs.TrySetResult(admission));
        }
    }

    private sealed class CancelIngressRequest : PendingIngressRequest
    {
        private readonly WorkId _workId;
        private readonly RuntimeClient? _client;
        private readonly bool _isAdmin;
        private readonly TaskCompletionSource<CancelReceipt> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal CancelIngressRequest(BoundedKernelHost host, WorkId workId, RuntimeClient? client, bool isAdmin)
            : base(host)
        {
            _workId = workId;
            _client = client;
            _isAdmin = isAdmin;
        }

        internal Task<CancelReceipt> Task => _tcs.Task;

        internal override void ClearPayload()
        {
        }

        internal override void CompleteCancelled()
        {
            _tcs.TrySetCanceled();
        }

        internal override void CompleteClosed(LogicalInstant now, Revision revision)
        {
            _tcs.TrySetResult(new CancelReceipt(
                CancelStatus.Closed,
                _workId,
                now,
                revision,
                Commit: null,
                Diagnostic: "Host closed before queued Cancel request was admitted."));
        }

        internal override void ProcessAdmissionInSlice(
            BoundedKernelHost host,
            ref ActiveAdvanceRequest? activeAdvance,
            List<Action> postSliceCompletions)
        {
            host.CompleteActiveAdvanceIfCommitBudgetExhausted(ref activeAdvance, postSliceCompletions);

            var cancelReceipt = _isAdmin
                ? host._lease.CancelAsAdmin(_workId)
                : host._lease.Cancel(_client!, _workId);
            host.RecordCommitOnActiveAdvance(activeAdvance, cancelReceipt.Commit);

            if (cancelReceipt.Status == CancelStatus.Cancelled)
            {
                if (!host._lease.HasDueWorkAtNow()) host.EndBlock();
                ExecuteWaiter? cancelledWaiter;
                lock (host._queueSync)
                {
                    host._inFlightExecuteWaiters.Remove(_workId, out cancelledWaiter);
                }

                if (cancelledWaiter is not null)
                {
                    var waiter = cancelledWaiter;
                    postSliceCompletions.Add(() => waiter.CompleteNonSettled(
                        ExecuteStatus.Cancelled,
                        cancelReceipt.Now,
                        cancelReceipt.Revision,
                        "Admitted Execute work item was cancelled before execution."));
                }
            }

            postSliceCompletions.Add(() => _tcs.TrySetResult(cancelReceipt));
        }
    }

    // 只有一种执行结果。接纳后保留关联身份和版本，不再持有入参或任何业务类型信息。
    private sealed class ExecuteWaiter(WorkId workId, Revision admissionRevision, TaskCompletionSource<ExecuteReceipt> completion)
    {
        internal WorkId WorkId { get; } = workId;

        internal void CompleteSettled(DriverStepResult stepResult) =>
            completion.TrySetResult(stepResult.ToExecuteReceipt(admissionRevision));

        internal void CompleteNonSettled(
            ExecuteStatus status,
            LogicalInstant now,
            Revision settlementRevision,
            string? diagnostic,
            BudgetLimit limit = BudgetLimit.None)
        {
            completion.TrySetResult(new ExecuteReceipt(
                status,
                WorkId,
                now,
                admissionRevision,
                settlementRevision,
                HasResult: false,
                Result: default,
                Rejection: null,
                Diagnostic: diagnostic) { Limit = limit });
        }
    }

    private sealed class ActiveAdvanceRequest
    {
        private readonly BoundedKernelHost _host;
        private readonly LogicalInstant _target;
        private readonly int _maxSteps;
        private readonly int _maxCommits;
        private readonly TaskCompletionSource<AdvanceReceipt> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<CommitRecord> _commits;
        private CancellationTokenRegistration _ctRegistration;
        private bool _registrationDisposed;
        private bool _initialized;
        private LogicalInstant _startNow;
        private Revision _startRevision;
        private int _stepsExecuted;
        private bool _completed;

        internal ActiveAdvanceRequest(
            BoundedKernelHost host,
            LogicalInstant target,
            int maxSteps,
            int maxCommits)
        {
            _host = host;
            _target = target;
            _maxSteps = maxSteps;
            _maxCommits = maxCommits;
            _commits = new List<CommitRecord>(Math.Min(maxCommits, 64));
        }

        internal LogicalInstant Target => _target;

        internal int MaxSteps => _maxSteps;

        internal int MaxCommits => _maxCommits;

        internal int StepsExecuted => _stepsExecuted;

        internal int CommitsCount => _commits.Count;

        internal Task<AdvanceReceipt> Task => _tcs.Task;

        internal void AttachRegistration(CancellationTokenRegistration registration)
        {
            var disposeImmediately = false;
            lock (_host._queueSync)
            {
                if (_registrationDisposed || _completed)
                {
                    disposeImmediately = true;
                }
                else
                {
                    _ctRegistration = registration;
                }
            }

            if (disposeImmediately)
            {
                registration.Dispose();
            }
        }

        internal CancellationTokenRegistration DetachRegistrationLocked()
        {
            var reg = _ctRegistration;
            _ctRegistration = default;
            _registrationDisposed = true;
            return reg;
        }

        internal void EnsureInitialized(LogicalInstant now, Revision revision)
        {
            if (!_initialized)
            {
                _initialized = true;
                _startNow = now;
                _startRevision = revision;
            }
        }

        internal void RecordCommit(CommitRecord? commit)
        {
            if (_initialized && commit is not null)
            {
                _commits.Add(commit);
            }
        }

        internal void IncrementSteps()
        {
            _stepsExecuted++;
        }

        internal AdvanceReceipt BuildReceipt(
            ExecutionStopReason stopReason,
            LogicalInstant currentNow,
            Revision currentRevision,
            string? diagnostic)
        {
            EnsureInitialized(currentNow, currentRevision);
            return new AdvanceReceipt(
                stopReason,
                _startNow,
                currentNow,
                _startRevision,
                currentRevision,
                _stepsExecuted,
                _commits.ToArray(),
                diagnostic);
        }

        internal void Complete(AdvanceReceipt receipt)
        {
            _completed = true;
            _tcs.TrySetResult(receipt);
        }

        internal void Cancel()
        {
            _completed = true;
            _tcs.TrySetCanceled();
        }
    }

    private readonly KernelDriverLease _lease;
    private readonly BoundedKernelHostOptions _options;
    private readonly bool _autoDrive;
    private readonly object _queueSync = new();
    private readonly LinkedList<PendingIngressRequest> _ingressQueue = new();
    private readonly Dictionary<WorkId, ExecuteWaiter> _inFlightExecuteWaiters = [];
    private readonly SemaphoreSlim _sliceGate = new(1, 1);
    private readonly SemaphoreSlim _driverSignal = new(0);
    private readonly Task? _driverTask;
    private ActiveAdvanceRequest? _activeAdvance;
    private int _signalPending;
    private bool _closing;
    private bool _closed;
    private Task? _closeTask;

    /// <summary>
    /// 使用已获取的独占驱动租约 <see cref="KernelDriverLease"/> 构造并发接入与有界驱动宿主。
    /// </summary>
    /// <param name="driverLease">由运行实例签发的排他驱动租约；宿主关闭时将自动关闭底层运行实例并释放本租约。</param>
    /// <param name="options">宿主队列、切片与异步推进预算配置；为 <see langword="null"/> 时采用默认配置。</param>
    /// <param name="autoDrive">
    /// 为 <see langword="true"/> 时启动后台协作驱动循环；为 <see langword="false"/> 时关闭后台循环，
    /// 供测试或外部主循环通过 <see cref="PumpOnce"/> 进行确定性单切片步进。
    /// </param>
    public BoundedKernelHost(
        KernelDriverLease driverLease,
        BoundedKernelHostOptions? options = null,
        bool autoDrive = true)
    {
        ArgumentNullException.ThrowIfNull(driverLease);
        if (driverLease.IsDisposed)
        {
            throw new ObjectDisposedException(nameof(driverLease), "Cannot construct BoundedKernelHost from a disposed KernelDriverLease.");
        }

        _lease = driverLease;
        _options = options ?? new BoundedKernelHostOptions();
        _options.Validate();
        _autoDrive = autoDrive;

        if (_autoDrive)
        {
            _driverTask = Task.Run(DriverLoopAsync);
        }
    }

    /// <summary>
    /// 便捷构造函数：直接从 <see cref="KernelRuntime"/> 获取独占驱动租约并启动宿主。
    /// </summary>
    /// <param name="runtime">目标运行实例（当前不得已被其他驱动租约占用）。</param>
    /// <param name="options">宿主配置项。</param>
    /// <param name="autoDrive">是否自动启用后台驱动循环。</param>
    public BoundedKernelHost(
        KernelRuntime runtime,
        BoundedKernelHostOptions? options = null,
        bool autoDrive = true)
        : this(AcquireOrThrow(runtime, options), options, autoDrive)
    {
    }

    private static KernelDriverLease AcquireOrThrow(KernelRuntime runtime, BoundedKernelHostOptions? options)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        // 先检查配置。构造失败时不能遗留无人持有的活跃租约。
        options?.Validate();
        return runtime.AcquireDriverLease();
    }

    /// <summary>获取宿主当前配置项快照。</summary>
    public BoundedKernelHostOptions Options => _options;

    /// <summary>获取宿主所驱动运行实例的诊断标识。</summary>
    public RuntimeId Id => _lease.Id;

    /// <summary>获取底层运行实例当前的生命周期状态（线程安全无锁读取）。</summary>
    public RuntimeStatus Status => _lease.Status;

    /// <summary>获取当前外部接纳队列中处于 <c>Queued</c> 状态的物理排队请求数量（线程安全）。</summary>
    public int PendingIngressCount
    {
        get
        {
            lock (_queueSync)
            {
                return _ingressQueue.Count;
            }
        }
    }

    /// <summary>获取当前已提交权威根的不可变只读状态快照（无锁并发读取）。</summary>
    /// <returns>冻结的不可变 <see cref="StateSnapshot"/>。</returns>
    public StateSnapshot GetSnapshot() => _lease.GetSnapshot();

    /// <summary>导出当前待处理工作表按确定性执行顺序排列的只读摘要列表。</summary>
    /// <returns>待处理工作摘要集合。</returns>
    public IReadOnlyList<PendingWorkDescriptor> GetPendingWorkSnapshot() => _lease.GetPendingWorkSnapshot();

    /// <summary>从有界提交历史缓冲区读取指定起始版本号之后的提交记录。</summary>
    /// <param name="fromRevisionInclusive">请求读取的起始提交版本号（包含）。</param>
    /// <returns>历史页摘要。</returns>
    public CommitHistoryPage ReadCommitHistory(Revision fromRevisionInclusive) =>
        _lease.ReadCommitHistory(fromRevisionInclusive);

    /// <summary>
    /// 以绑定客户端身份异步提交一项编码立即执行事务请求至宿主有界接纳队列，并在下一安全点接纳后追踪至结算完成。
    /// </summary>
    /// <param name="client">发起请求的绑定能力客户端。</param>
    /// <param name="handle">目标事务句柄，必须对本主体开放 <see cref="TransactionPermissions.ExternalExecutable"/>。</param>
    /// <param name="args">事务入参，入队前预检权限与长度，安全点完整验证。</param>
    /// <param name="ct">可选取消令牌；未接纳前取消将 O(1) 物理移除队列节点并释放载荷。</param>
    /// <returns>编码执行回执任务。</returns>
    public Task<ExecuteReceipt> SubmitExecuteAsync(
        RuntimeClient client,
        TransactionHandle handle,
        EncodedValue args,
        CancellationToken ct = default)
    {
        if (IsHostOrRuntimeClosed())
        {
            var snap = _lease.GetSnapshot();
            return Task.FromResult(new ExecuteReceipt(
                ExecuteStatus.Closed, null, snap.Now, snap.Revision, snap.Revision, false, default, null, "Host or runtime is closed."));
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromResult(new ExecuteReceipt(
                ExecuteStatus.Cancelled, null, LogicalInstant.Zero, Revision.Zero, Revision.Zero, false, default, null, "Execute request was cancelled before queueing."));
        }

        if (!_lease.TryPrepareExecute(client, handle, args, out var prepared, out var validationError))
        {
            var snap = _lease.GetSnapshot();
            return Task.FromResult(new ExecuteReceipt(
                ExecuteStatus.Rejected, null, snap.Now, snap.Revision, snap.Revision, false, default, null, validationError));
        }

        var request = new ExecuteIngressRequest(this, prepared!);
        if (!TryEnqueueRequest(request, out var rejectedForClosing, out var rejectedForCapacity))
        {
            request.ClearPayload();
            var snap = _lease.GetSnapshot();
            if (rejectedForClosing)
            {
                return Task.FromResult(new ExecuteReceipt(
                    ExecuteStatus.Closed, null, snap.Now, snap.Revision, snap.Revision, false, default, null, "Host or runtime is closed."));
            }

            if (rejectedForCapacity)
            {
                return Task.FromResult(new ExecuteReceipt(
                    ExecuteStatus.BudgetExhausted, null, snap.Now, snap.Revision, snap.Revision, false, default, null,
                    $"Host ingress queue reached MaxIngressQueueCapacity ({_options.MaxIngressQueueCapacity}).") { Limit = BudgetLimit.Ingress });
            }
        }

        AttachCancellationIfNeeded(request, ct);
        SignalDriver();
        return request.Task;
    }

    /// <summary>
    /// 以绑定客户端身份异步提交一项编码定时调度工作请求至宿主有界接纳队列。
    /// </summary>
    /// <param name="client">发起请求的绑定能力客户端。</param>
    /// <param name="handle">目标事务句柄。</param>
    /// <param name="args">事务入参。</param>
    /// <param name="dueAt">预定执行逻辑时刻。</param>
    /// <param name="rejectionPolicyOverride">可选拒绝策略覆盖（仅限目标所有者调度自身定义）。</param>
    /// <param name="ct">可选取消令牌。</param>
    /// <returns>接纳提交回执任务。</returns>
    public Task<AdmissionReceipt> SubmitScheduleAsync(
        RuntimeClient client,
        TransactionHandle handle,
        EncodedValue args,
        LogicalInstant dueAt,
        RejectionPolicy? rejectionPolicyOverride = null,
        CancellationToken ct = default)
    {
        if (IsHostOrRuntimeClosed())
        {
            var snap = _lease.GetSnapshot();
            return Task.FromResult(new AdmissionReceipt(
                AdmissionStatus.Closed, null, snap.Now, snap.Revision, null, "Host or runtime is closed."));
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromResult(new AdmissionReceipt(
                AdmissionStatus.Cancelled, null, LogicalInstant.Zero, Revision.Zero, null, "Schedule request was cancelled before queueing."));
        }

        if (!_lease.TryPrepareSchedule(client, handle, args, dueAt, rejectionPolicyOverride, out var prepared, out var validationError))
        {
            var snap = _lease.GetSnapshot();
            return Task.FromResult(new AdmissionReceipt(
                AdmissionStatus.Rejected, null, snap.Now, snap.Revision, null, validationError));
        }

        return EnqueueSchedulePrepared(prepared!, ct);
    }

    /// <summary>
    /// 以绑定客户端身份异步提交待处理工作取消请求至宿主有界接纳队列。
    /// </summary>
    /// <param name="client">发起取消的绑定能力客户端（须为原签发者或目标事务所有者）。</param>
    /// <param name="workId">目标待处理工作身份。</param>
    /// <param name="ct">可选取消令牌（仅取消本排队请求本身）。</param>
    /// <returns>取消提交回执任务。</returns>
    public Task<CancelReceipt> SubmitCancelAsync(
        RuntimeClient client,
        WorkId workId,
        CancellationToken ct = default) =>
        SubmitCancelCoreAsync(workId, client, isAdmin: false, ct);

    /// <summary>
    /// 以受信宿主管理员身份异步提交待处理工作取消请求（不可暴露给普通外部客户端）。
    /// </summary>
    /// <param name="workId">目标待处理工作身份。</param>
    /// <param name="ct">可选取消令牌。</param>
    /// <returns>取消提交回执任务。</returns>
    public Task<CancelReceipt> SubmitCancelAsAdminAsync(
        WorkId workId,
        CancellationToken ct = default) =>
        SubmitCancelCoreAsync(workId, client: null, isAdmin: true, ct);

    /// <summary>
    /// 异步请求将逻辑时间推进至目标时刻 <paramref name="target"/>，全程受总步数与总提交记录数双预算约束（R31-F03）。
    /// </summary>
    /// <param name="target">推进目标上限时刻（不得早于当前 <c>Now</c>）。</param>
    /// <param name="maxSteps">可选的本请求总步数上限（必须大于 0；默认采用配置值）。</param>
    /// <param name="maxCommits">可选的本请求总提交记录上限（必须大于 0；默认采用配置值）。</param>
    /// <param name="ct">可选取消令牌。</param>
    /// <returns>包含连续有界提交记录的 <see cref="AdvanceReceipt"/> 异步任务。</returns>
    public Task<AdvanceReceipt> AdvanceToAsync(
        LogicalInstant target,
        int? maxSteps = null,
        int? maxCommits = null,
        CancellationToken ct = default)
    {
        _lease.EnsureOutsideCallback();
        if (maxSteps.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSteps.Value);
        }

        if (maxCommits.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCommits.Value);
        }

        if (IsHostOrRuntimeClosed())
        {
            var snap = _lease.GetSnapshot();
            return Task.FromResult(new AdvanceReceipt(
                ExecutionStopReason.Closed,
                snap.Now,
                snap.Now,
                snap.Revision,
                snap.Revision,
                StepsExecuted: 0,
                Array.Empty<CommitRecord>(),
                Diagnostic: "Host or runtime is closed."));
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<AdvanceReceipt>(ct);
        }

        var effectiveMaxSteps = maxSteps ?? _options.DefaultMaxStepsPerAdvanceRequest;
        var effectiveMaxCommits = maxCommits ?? _options.DefaultMaxCommitsPerAdvanceRequest;

        ActiveAdvanceRequest activeRequest;
        lock (_queueSync)
        {
            if (_closing || _closed || _lease.Status == RuntimeStatus.Closed)
            {
                var snap = _lease.GetSnapshot();
                return Task.FromResult(new AdvanceReceipt(
                    ExecutionStopReason.Closed,
                    snap.Now,
                    snap.Now,
                    snap.Revision,
                    snap.Revision,
                    StepsExecuted: 0,
                    Array.Empty<CommitRecord>(),
                    Diagnostic: "Host or runtime is closed."));
            }

            if (_lease.Status == RuntimeStatus.Faulted)
            {
                var snap = _lease.GetSnapshot();
                return Task.FromResult(new AdvanceReceipt(
                    ExecutionStopReason.Faulted,
                    snap.Now,
                    snap.Now,
                    snap.Revision,
                    snap.Revision,
                    StepsExecuted: 0,
                    Array.Empty<CommitRecord>(),
                    Diagnostic: "Runtime is faulted."));
            }

            if (_activeAdvance is not null)
            {
                throw new InvalidOperationException("Another AdvanceToAsync operation is already active on this BoundedKernelHost.");
            }

            var currentNow = _lease.Now;
            if (target < currentNow)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(target),
                    target,
                    $"AdvanceToAsync target ({target}) cannot be earlier than current Now ({currentNow}).");
            }

            activeRequest = new ActiveAdvanceRequest(this, target, effectiveMaxSteps, effectiveMaxCommits);
            _activeAdvance = activeRequest;
        }

        if (ct.CanBeCanceled)
        {
            var reg = ct.Register(
                static state =>
                {
                    var (host, req) = ((BoundedKernelHost Host, ActiveAdvanceRequest Req))state!;
                    host.CancelActiveAdvance(req);
                },
                (this, activeRequest));
            activeRequest.AttachRegistration(reg);
        }

        SignalDriver();
        return activeRequest.Task;
    }

    /// <summary>
    /// 便捷重载：使用配置默认双预算异步推进至目标时刻。
    /// </summary>
    /// <param name="target">推进目标上限时刻。</param>
    /// <param name="ct">可选取消令牌。</param>
    /// <returns>包含连续有界提交记录的 <see cref="AdvanceReceipt"/> 异步任务。</returns>
    public Task<AdvanceReceipt> AdvanceToAsync(LogicalInstant target, CancellationToken ct) =>
        AdvanceToAsync(target, maxSteps: null, maxCommits: null, ct);

    /// <summary>
    /// 在调用线程上确定性地执行单个宿主调度切片（先有界排空外部请求，再步进并在每步后检测新输入），
    /// 主要用于 <c>autoDrive: false</c> 模式下的确定性时序验证。
    /// </summary>
    /// <returns>若本切片实际处理了任何外部接纳、步进或结算则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool PumpOnce()
    {
        // 切片可同步执行用户代码，若先等待同一个门再让内核检查重入，会形成自等待。
        _lease.EnsureOutsideCallback();
        _sliceGate.Wait();
        try
        {
            return RunSingleSliceUnderGate();
        }
        finally
        {
            _sliceGate.Release();
        }
    }

    /// <summary>
    /// 在宿主切片门锁保护下尝试将底层运行实例从 <see cref="RuntimeStatus.Faulted"/> 恢复为 <see cref="RuntimeStatus.Running"/>。
    /// </summary>
    /// <param name="diagnostic">恢复成功时输出原故障诊断文本；未处于故障状态或宿主已关闭时为 <see langword="null"/>。</param>
    /// <returns>若成功清除故障状态则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool TryClearFault(out string? diagnostic)
    {
        _lease.EnsureOutsideCallback();
        if (IsHostOrRuntimeClosed())
        {
            diagnostic = null;
            return false;
        }

        _sliceGate.Wait();
        try
        {
            if (IsHostOrRuntimeClosed() || _lease.IsDisposed)
            {
                diagnostic = null;
                return false;
            }

            return _lease.TryClearFault(out diagnostic);
        }
        finally
        {
            _sliceGate.Release();
        }
    }

    /// <summary>
    /// 在宿主切片门锁保护下为底层运行实例追加额外的同刻连续工作执行额度。
    /// </summary>
    /// <param name="additionalAllowance">要追加的同刻工作额度（必须严格大于 0）。</param>
    public void GrantExtraSameInstantWork(int additionalAllowance)
    {
        _lease.EnsureOutsideCallback();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(additionalAllowance);

        _sliceGate.Wait();
        try
        {
            if (IsHostOrRuntimeClosed() || _lease.IsDisposed)
            {
                throw new InvalidOperationException("Cannot grant extra same-instant work allowance on a closed host.");
            }

            if (!GrantUnderGate(additionalAllowance))
                throw new InvalidOperationException("本时刻追加额度或次数已达上限。");
        }
        finally
        {
            _sliceGate.Release();
        }
    }

    /// <summary>
    /// 优雅关闭宿主、底层运行实例并释放独占驱动租约（全程无锁内 Dispose 竞态死锁）。
    /// </summary>
    /// <returns>表示异步关闭流程完成且所有在途任务均已明确结算的任务。</returns>
    public Task CloseAsync()
    {
        _lease.EnsureOutsideCallback();
        TaskCompletionSource? closeTcsToRun = null;
        Task closeTask;
        lock (_queueSync)
        {
            if (_closeTask is not null)
            {
                return _closeTask;
            }

            _closing = true;
            closeTcsToRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            closeTask = _closeTask = closeTcsToRun.Task;
        }

        _ = ExecuteCloseAsync(closeTcsToRun);
        return closeTask;
    }

    /// <summary>同步释放宿主资源并阻塞等待优雅关闭完成。</summary>
    public void Dispose()
    {
        CloseAsync().GetAwaiter().GetResult();
    }

    private Task<AdmissionReceipt> EnqueueSchedulePrepared(PreparedWorkRequest prepared, CancellationToken ct)
    {
        var request = new ScheduleIngressRequest(this, prepared);
        if (!TryEnqueueRequest(request, out var rejectedForClosing, out var rejectedForCapacity))
        {
            request.ClearPayload();
            var snap = _lease.GetSnapshot();
            if (rejectedForClosing)
            {
                return Task.FromResult(new AdmissionReceipt(
                    AdmissionStatus.Closed, null, snap.Now, snap.Revision, null, "Host or runtime is closed."));
            }

            if (rejectedForCapacity)
            {
                return Task.FromResult(new AdmissionReceipt(
                    AdmissionStatus.BudgetExhausted, null, snap.Now, snap.Revision, null,
                    $"Host ingress queue reached MaxIngressQueueCapacity ({_options.MaxIngressQueueCapacity}).") { Limit = BudgetLimit.Ingress });
            }
        }

        AttachCancellationIfNeeded(request, ct);
        SignalDriver();
        return request.Task;
    }

    private Task<CancelReceipt> SubmitCancelCoreAsync(
        WorkId workId,
        RuntimeClient? client,
        bool isAdmin,
        CancellationToken ct)
    {
        _lease.EnsureOutsideCallback();
        if (IsHostOrRuntimeClosed())
        {
            var snap = _lease.GetSnapshot();
            return Task.FromResult(new CancelReceipt(
                CancelStatus.Closed, workId, snap.Now, snap.Revision, null, "Host or runtime is closed."));
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<CancelReceipt>(ct);
        }

        var request = new CancelIngressRequest(this, workId, client, isAdmin);
        if (!TryEnqueueRequest(request, out var rejectedForClosing, out var rejectedForCapacity))
        {
            var snap = _lease.GetSnapshot();
            if (rejectedForClosing)
            {
                return Task.FromResult(new CancelReceipt(
                    CancelStatus.Closed, workId, snap.Now, snap.Revision, null, "Host or runtime is closed."));
            }

            if (rejectedForCapacity)
            {
                return Task.FromResult(new CancelReceipt(
                    CancelStatus.BudgetExhausted, workId, snap.Now, snap.Revision, null,
                    $"Host ingress queue reached MaxIngressQueueCapacity ({_options.MaxIngressQueueCapacity}).") { Limit = BudgetLimit.Ingress });
            }
        }

        AttachCancellationIfNeeded(request, ct);
        SignalDriver();
        return request.Task;
    }

    private static void AttachCancellationIfNeeded(PendingIngressRequest request, CancellationToken ct)
    {
        if (ct.CanBeCanceled)
        {
            var reg = ct.Register(static state => ((PendingIngressRequest)state!).CancelFromToken(), request);
            request.AttachRegistration(reg);
        }
    }

    private async Task ExecuteCloseAsync(TaskCompletionSource closeTcs)
    {
        try
        {
            await CloseCoreAsync().ConfigureAwait(false);
            closeTcs.TrySetResult();
        }
        catch (Exception ex)
        {
            closeTcs.TrySetException(ex);
        }
    }

    private async Task CloseCoreAsync()
    {
        var queuedSnapshot = new List<PendingIngressRequest>();
        var registrationsToDispose = new List<CancellationTokenRegistration>();
        lock (_queueSync)
        {
            while (_ingressQueue.First is not null)
            {
                var req = _ingressQueue.First.Value;
                _ingressQueue.RemoveFirst();
                req.Node = null;
                req.State = IngressRequestState.Closed;
                req.ClearPayload();
                registrationsToDispose.Add(req.DetachRegistrationLocked());
                queuedSnapshot.Add(req);
            }
        }

        for (var i = 0; i < registrationsToDispose.Count; i++)
        {
            registrationsToDispose[i].Dispose();
        }

        var preCloseSnap = _lease.GetSnapshot();
        for (var i = 0; i < queuedSnapshot.Count; i++)
        {
            queuedSnapshot[i].CompleteClosed(preCloseSnap.Now, preCloseSnap.Revision);
        }

        SignalDriver();
        if (_driverTask is not null)
        {
            await _driverTask.ConfigureAwait(false);
        }

        await _sliceGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_lease.IsDisposed)
            {
                _lease.Close();
            }
        }
        finally
        {
            _sliceGate.Release();
        }

        List<ExecuteWaiter> remainingWaiters;
        ActiveAdvanceRequest? activeAdvance;
        CancellationTokenRegistration advanceReg = default;

        lock (_queueSync)
        {
            _closed = true;
            remainingWaiters = [.. _inFlightExecuteWaiters.Values];
            _inFlightExecuteWaiters.Clear();
            activeAdvance = _activeAdvance;
            _activeAdvance = null;
            if (activeAdvance is not null)
            {
                advanceReg = activeAdvance.DetachRegistrationLocked();
            }
        }

        advanceReg.Dispose();

        var postCloseSnap = _lease.GetSnapshot();
        for (var i = 0; i < remainingWaiters.Count; i++)
        {
            remainingWaiters[i].CompleteNonSettled(
                ExecuteStatus.Closed,
                postCloseSnap.Now,
                postCloseSnap.Revision,
                "Runtime closed before admitted Execute work settled.");
        }

        if (activeAdvance is not null)
        {
            var receipt = activeAdvance.BuildReceipt(
                ExecutionStopReason.Closed,
                postCloseSnap.Now,
                postCloseSnap.Revision,
                "Runtime closed during AdvanceToAsync.");
            activeAdvance.Complete(receipt);
        }

        EndBlock();
        _lease.Dispose();
    }

    private async Task DriverLoopAsync()
    {
        while (true)
        {
            await _driverSignal.WaitAsync().ConfigureAwait(false);

            while (true)
            {
                Volatile.Write(ref _signalPending, 0);

                if (!HasWorkOrClosing(out var isClosing))
                {
                    break;
                }

                if (isClosing)
                {
                    return;
                }

                await _sliceGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    RunSingleSliceUnderGate();
                }
                finally
                {
                    _sliceGate.Release();
                }
            }
        }
    }

    private bool RunSingleSliceUnderGate()
    {
        var postSliceCompletions = new List<Action>();
        var didAnyWork = false;

        try
        {
            ActiveAdvanceRequest? activeAdvance;
            var batch = new List<PendingIngressRequest>(_options.MaxIngressAdmissionsPerBatch);
            var registrationsToDispose = new List<CancellationTokenRegistration>();

            // 1. 阶段 A（安全点有界接纳）：在短锁内摘取至多 MaxIngressAdmissionsPerBatch 条排队请求，
            //    并在接纳前初始化活跃 AdvanceToAsync 的起始版本号，确保 Commits 连续覆盖本批提交。
            lock (_queueSync)
            {
                if (_closing || _closed)
                {
                    return false;
                }

                activeAdvance = _activeAdvance;
                activeAdvance?.EnsureInitialized(_lease.Now, _lease.Revision);

                var limit = _options.MaxIngressAdmissionsPerBatch;
                while (batch.Count < limit && _ingressQueue.First is not null)
                {
                    var req = _ingressQueue.First.Value;
                    _ingressQueue.RemoveFirst();
                    req.Node = null;
                    req.State = IngressRequestState.Claimed;
                    registrationsToDispose.Add(req.DetachRegistrationLocked());
                    batch.Add(req);
                }
            }

            for (var i = 0; i < registrationsToDispose.Count; i++)
            {
                registrationsToDispose[i].Dispose();
            }

            for (var i = 0; i < batch.Count; i++)
            {
                didAnyWork = true;
                batch[i].ProcessAdmissionInSlice(this, ref activeAdvance, postSliceCompletions);
            }

            // 接纳本身也可能触发协议故障。唤醒受阻时钟，让其观察真实故障而非永久等候授额。
            if (Blocked is not null && _lease.Status != RuntimeStatus.Running) EndBlock();

            // 2. 阶段 B（有界步进 + 每步后立即检测 ingress）：
            //    在有活跃推进或待结算 Execute 时至少给予一次 Step 机会（防持续输入饿死推进）；
            //    每完成一步立即检查是否有新输入到达队列，一旦非空立即结束步进段转入下一安全点接纳（R31-F02）。
            var stepLimit = _options.MaxAdvanceStepsPerHostSlice;
            for (var stepIndex = 0; stepIndex < stepLimit; stepIndex++)
            {
                bool shouldStopForClosing;
                bool hasInFlightWaiters;
                lock (_queueSync)
                {
                    shouldStopForClosing = _closing || _closed;
                    activeAdvance = _activeAdvance;
                    if (!shouldStopForClosing)
                    {
                        activeAdvance?.EnsureInitialized(_lease.Now, _lease.Revision);
                    }

                    hasInFlightWaiters = _inFlightExecuteWaiters.Count > 0;
                }

                if (shouldStopForClosing || (activeAdvance is null && !hasInFlightWaiters))
                {
                    break;
                }

                // 3. 在发起可能提交新根的 Step 之前，校验活跃异步推进的步数与提交记录双预算（R31-F03）。
                if (activeAdvance is not null &&
                    (activeAdvance.StepsExecuted >= activeAdvance.MaxSteps ||
                     activeAdvance.CommitsCount >= activeAdvance.MaxCommits))
                {
                    FinishActiveAdvanceOnBudgetLimit(ref activeAdvance, postSliceCompletions);
                    if (!hasInFlightWaiters)
                    {
                        break;
                    }
                }

                didAnyWork = true;
                var stepTarget = activeAdvance?.Target ?? _lease.Now;
                var stepResult = _lease.Step(stepTarget);

                // 安全点先发布阻塞代次，随后再交付等待者，避免收到回执却查不到恢复凭据。
                if (stepResult.Receipt.Limit.HasFlag(BudgetLimit.SameInstant))
                    ObserveBlock(stepTarget);
                else if (stepResult.Receipt.StopReason is ExecutionStopReason.Faulted or ExecutionStopReason.Closed)
                    EndBlock();
                RecordCommitOnActiveAdvance(activeAdvance, stepResult.Receipt.Commit);

                if (stepResult.Receipt.StopReason == ExecutionStopReason.StepExecuted)
                {
                    if (activeAdvance is not null)
                    {
                        lock (_queueSync)
                        {
                            if (ReferenceEquals(_activeAdvance, activeAdvance))
                            {
                                activeAdvance.IncrementSteps();
                            }
                        }
                    }

                    if (stepResult.SettledWorkId is WorkId settledId)
                    {
                        ExecuteWaiter? settledWaiter;
                        lock (_queueSync)
                        {
                            _inFlightExecuteWaiters.Remove(settledId, out settledWaiter);
                        }

                        if (settledWaiter is not null)
                        {
                            var waiter = settledWaiter;
                            postSliceCompletions.Add(() => waiter.CompleteSettled(stepResult));
                        }
                    }

                    if (stepResult.Receipt.Commit?.Outcome == TransactionOutcome.Committed)
                    {
                        CollectCancelledInFlightWaiters(stepResult.Receipt, postSliceCompletions);
                    }

                    // 4. 若本步正好耗尽异步推进请求的总步数或总提交预算，立即检查是否恰好到达目标完成或预算耗尽。
                    if (activeAdvance is not null &&
                        (activeAdvance.StepsExecuted >= activeAdvance.MaxSteps ||
                         activeAdvance.CommitsCount >= activeAdvance.MaxCommits))
                    {
                        FinishActiveAdvanceOnBudgetLimit(ref activeAdvance, postSliceCompletions);
                    }

                    // 5. R31-F02 核心：单步完成后立即检查外部输入队列；一旦发现待接纳输入，
                    //    立即终止后续连续步进，把控制权交还安全点接纳阶段，避免延迟跨越多步逻辑时间。
                    bool hasNewIngress;
                    lock (_queueSync)
                    {
                        hasNewIngress = _ingressQueue.Count > 0;
                    }

                    if (hasNewIngress)
                    {
                        break;
                    }

                    continue;
                }

                if (stepResult.Receipt.StopReason is ExecutionStopReason.Faulted
                    or ExecutionStopReason.BudgetExhausted
                    or ExecutionStopReason.Closed)
                {
                    var mappedExecuteStatus = stepResult.Receipt.StopReason switch
                    {
                        ExecutionStopReason.Faulted => ExecuteStatus.Faulted,
                        ExecutionStopReason.Closed => ExecuteStatus.Closed,
                        _ => ExecuteStatus.BudgetExhausted
                    };

                    List<ExecuteWaiter> stalledWaiters;
                    lock (_queueSync)
                    {
                        stalledWaiters = [.. _inFlightExecuteWaiters.Values];
                        _inFlightExecuteWaiters.Clear();
                    }

                    for (var w = 0; w < stalledWaiters.Count; w++)
                    {
                        var waiter = stalledWaiters[w];
                        // 只有真正发生故障的工作保留自身拒绝原因，后方等待者不得冒领其结果。
                        if (stepResult.SettledWorkId == waiter.WorkId && stepResult.WorkOutcome.HasValue)
                        {
                            postSliceCompletions.Add(() => waiter.CompleteSettled(stepResult));
                            continue;
                        }
                        postSliceCompletions.Add(() => waiter.CompleteNonSettled(
                            mappedExecuteStatus,
                            stepResult.Receipt.Now,
                            stepResult.Receipt.Revision,
                            stepResult.Receipt.Diagnostic,
                            stepResult.Receipt.Limit));
                    }
                }

                if (activeAdvance is not null)
                {
                    CompleteActiveAdvance(
                        ref activeAdvance,
                        stepResult.Receipt.StopReason,
                        stepResult.Receipt.Now,
                        stepResult.Receipt.Revision,
                        stepResult.Receipt.Diagnostic,
                        postSliceCompletions, stepResult.Receipt.Limit);
                }

                break;
            }

            return didAnyWork;
        }
        finally
        {
            for (var i = 0; i < postSliceCompletions.Count; i++)
            {
                postSliceCompletions[i]();
            }
        }
    }

    private void CompleteActiveAdvanceIfCommitBudgetExhausted(
        ref ActiveAdvanceRequest? activeAdvance,
        List<Action> postSliceCompletions)
    {
        if (activeAdvance is null)
        {
            return;
        }

        if (activeAdvance.CommitsCount >= activeAdvance.MaxCommits)
        {
            FinishActiveAdvanceOnBudgetLimit(ref activeAdvance, postSliceCompletions);
        }
    }

    private void FinishActiveAdvanceOnBudgetLimit(
        ref ActiveAdvanceRequest? activeAdvance,
        List<Action> postSliceCompletions)
    {
        if (activeAdvance is null)
        {
            return;
        }

        var currentNow = _lease.Now;
        var currentRev = _lease.Revision;
        var isCompleted = currentNow == activeAdvance.Target && !_lease.HasDueWorkAtNow();
        var stopReason = isCompleted ? ExecutionStopReason.Completed : ExecutionStopReason.BudgetExhausted;
        var diagnostic = isCompleted
            ? null
            : $"AdvanceToAsync reached request budget (steps={activeAdvance.StepsExecuted}/{activeAdvance.MaxSteps}, commits={activeAdvance.CommitsCount}/{activeAdvance.MaxCommits}) before completing target {activeAdvance.Target}.";

        // 短预算恰好耗完时也必须识别同刻硬限制，否则驱动会把每轮空转当成普通让出。
        var limit = BudgetLimit.None;
        if (!isCompleted)
        {
            if (activeAdvance.StepsExecuted >= activeAdvance.MaxSteps) limit |= BudgetLimit.Steps;
            if (activeAdvance.CommitsCount >= activeAdvance.MaxCommits) limit |= BudgetLimit.Commits;
            if (_lease.IsSameInstantBlocked())
            {
                limit |= BudgetLimit.SameInstant;
                ObserveBlock(activeAdvance.Target);
            }
        }
        CompleteActiveAdvance(ref activeAdvance, stopReason, currentNow, currentRev, diagnostic, postSliceCompletions, limit);
    }

    private void CompleteActiveAdvance(
        ref ActiveAdvanceRequest? activeAdvance,
        ExecutionStopReason stopReason,
        LogicalInstant now,
        Revision revision,
        string? diagnostic,
        List<Action> postSliceCompletions, BudgetLimit limit = BudgetLimit.None)
    {
        if (activeAdvance is null)
        {
            return;
        }

        int due = limit.HasFlag(BudgetLimit.SameInstant) ? _lease.DueCount() : 0;
        var targetRequest = activeAdvance;
        AdvanceReceipt? advanceReceipt = null;
        CancellationTokenRegistration advanceReg = default;
        lock (_queueSync)
        {
            if (ReferenceEquals(_activeAdvance, targetRequest))
            {
                advanceReceipt = targetRequest.BuildReceipt(stopReason, now, revision, diagnostic) with { Limit = limit, RemainingDue = due };
                _activeAdvance = null;
                advanceReg = targetRequest.DetachRegistrationLocked();
            }
        }

        advanceReg.Dispose();
        activeAdvance = null;
        if (advanceReceipt is not null)
        {
            var finishedReceipt = advanceReceipt;
            postSliceCompletions.Add(() => targetRequest.Complete(finishedReceipt));
        }
    }

    private bool TryEnqueueRequest(
        PendingIngressRequest request,
        out bool rejectedForClosing,
        out bool rejectedForCapacity)
    {
        lock (_queueSync)
        {
            if (_closing || _closed || _lease.Status == RuntimeStatus.Closed)
            {
                rejectedForClosing = true;
                rejectedForCapacity = false;
                return false;
            }

            if (_ingressQueue.Count >= _options.MaxIngressQueueCapacity)
            {
                rejectedForClosing = false;
                rejectedForCapacity = true;
                return false;
            }

            request.Node = _ingressQueue.AddLast(request);
            rejectedForClosing = false;
            rejectedForCapacity = false;
            return true;
        }
    }

    private void CancelQueuedRequest(PendingIngressRequest request)
    {
        CancellationTokenRegistration regToDispose = default;
        var shouldCompleteCancelled = false;

        lock (_queueSync)
        {
            if (request.State == IngressRequestState.Queued && request.Node is not null)
            {
                request.State = IngressRequestState.Cancelled;
                _ingressQueue.Remove(request.Node);
                request.Node = null;
                request.ClearPayload();
                regToDispose = request.DetachRegistrationLocked();
                shouldCompleteCancelled = true;
            }
        }

        regToDispose.Dispose();
        if (shouldCompleteCancelled)
        {
            request.CompleteCancelled();
        }
    }

    private void CancelActiveAdvance(ActiveAdvanceRequest request)
    {
        CancellationTokenRegistration regToDispose = default;
        var shouldCancel = false;

        lock (_queueSync)
        {
            if (ReferenceEquals(_activeAdvance, request))
            {
                _activeAdvance = null;
                regToDispose = request.DetachRegistrationLocked();
                shouldCancel = true;
            }
        }

        regToDispose.Dispose();
        if (shouldCancel)
        {
            request.Cancel();
        }
    }

    private void RecordCommitOnActiveAdvance(ActiveAdvanceRequest? activeAdvance, CommitRecord? commit)
    {
        if (activeAdvance is null || commit is null)
        {
            return;
        }

        lock (_queueSync)
        {
            if (ReferenceEquals(_activeAdvance, activeAdvance))
            {
                activeAdvance.RecordCommit(commit);
            }
        }
    }

    private void CollectCancelledInFlightWaiters(StepReceipt stepReceipt, List<Action> postSliceCompletions)
    {
        // 只处理本次原子发布的取消集合。查询全量待处理表既昂贵，也不能证明消失的原因。
        var cancelled = stepReceipt.Commit!.CancelledWork;
        if (cancelled.Count == 0) return;
        lock (_queueSync)
        {
            foreach (var id in cancelled)
            {
                if (_inFlightExecuteWaiters.Remove(id, out var waiter))
                    postSliceCompletions.Add(() => waiter.CompleteNonSettled(
                        ExecuteStatus.Cancelled, stepReceipt.Now, stepReceipt.Revision,
                        "Admitted Execute work item was cancelled before execution."));
            }
        }
    }

    private bool HasWorkOrClosing(out bool isClosing)
    {
        lock (_queueSync)
        {
            isClosing = _closing || _closed;
            if (isClosing)
            {
                return true;
            }

            return _ingressQueue.Count > 0 ||
                   _activeAdvance is not null ||
                   _inFlightExecuteWaiters.Count > 0;
        }
    }

    private bool IsHostOrRuntimeClosed()
    {
        if (_lease.Status == RuntimeStatus.Closed)
        {
            return true;
        }

        lock (_queueSync)
        {
            return _closing || _closed;
        }
    }

    private void SignalDriver()
    {
        if (_autoDrive && Interlocked.Exchange(ref _signalPending, 1) == 0)
        {
            _driverSignal.Release();
        }
    }

    private static ExecuteStatus MapAdmissionFailure(AdmissionStatus status) => status switch
    {
        AdmissionStatus.BudgetExhausted => ExecuteStatus.BudgetExhausted,
        AdmissionStatus.Faulted => ExecuteStatus.Faulted,
        AdmissionStatus.Closed => ExecuteStatus.Closed,
        _ => ExecuteStatus.Rejected
    };
}
