// ============================================================================
// 模块分层：K1 - Runtime.Execution（Avls.Kernel.Runtime.Execution）
// 文件职责：实现内核外薄有界宿主 BoundedKernelHost，负责并发外部输入的物理有界排队、
//           CancellationToken O(1) 物理槽位回收、安全点双向公平调度、Execute 结算关联与优雅关闭。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;

namespace Avls.Kernel.Runtime.Execution;

/// <summary>
/// 位于 <see cref="KernelRuntime"/> 外围的薄型并发接入与有界驱动宿主，负责隔离外部多线程输入与单逻辑驱动者。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="BoundedKernelHost"/> 维护物理上限为 <see cref="KernelRuntimeOptions.MaxIngressQueueCapacity"/> 的
/// 有界双向链表队列，并在每个安全点按 <see cref="KernelRuntimeOptions.MaxIngressAdmissionsPerBatch"/> 与
/// <see cref="KernelRuntimeOptions.MaxAdvanceStepsPerHostSlice"/> 交替排空外部请求与推进逻辑时间，
/// 保障并发输入与持续推进之间的双向公平性。
/// </para>
/// <para>
/// 当 <c>autoDrive</c> 为 <see langword="true"/> 时，由后台协作驱动循环自动响应信号；
/// 当 <c>autoDrive</c> 为 <see langword="false"/> 时，由测试或外部调度器通过 <see cref="PumpOnce"/> 确定性单切片驱动。
/// </para>
/// </remarks>
public sealed class BoundedKernelHost : IDisposable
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
            ActiveAdvanceRequest? activeAdvance,
            List<Action> postSliceCompletions);
    }

    private sealed class ExecuteIngressRequest<TResult> : PendingIngressRequest
    {
        private readonly TransactionToken _token;
        private object? _frozenArgs;
        private readonly TaskCompletionSource<ExecuteReceipt<TResult>> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ExecuteIngressRequest(
            BoundedKernelHost host,
            TransactionToken token,
            object? frozenArgs)
            : base(host)
        {
            _token = token;
            _frozenArgs = frozenArgs;
        }

        internal Task<ExecuteReceipt<TResult>> Task => _tcs.Task;

        internal override void ClearPayload()
        {
            _frozenArgs = null;
        }

        internal override void CompleteCancelled()
        {
            _tcs.TrySetResult(new ExecuteReceipt<TResult>(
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
            _tcs.TrySetResult(new ExecuteReceipt<TResult>(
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
            ActiveAdvanceRequest? activeAdvance,
            List<Action> postSliceCompletions)
        {
            var admission = host._runtime.AdmitExecuteWithFrozenArgs(_token, _frozenArgs);
            ClearPayload();
            host.RecordCommitOnActiveAdvance(activeAdvance, admission.Commit);

            if (admission.Status == AdmissionStatus.Accepted && admission.WorkId is WorkId workId)
            {
                var waiter = new TypedExecuteWaiter<TResult>(workId, admission.Revision, _tcs);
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
            var status = admission.Status switch
            {
                AdmissionStatus.BudgetExhausted => ExecuteStatus.BudgetExhausted,
                AdmissionStatus.Faulted => ExecuteStatus.Faulted,
                AdmissionStatus.Closed => ExecuteStatus.Closed,
                _ => ExecuteStatus.Rejected
            };

            _tcs.TrySetResult(new ExecuteReceipt<TResult>(
                status,
                WorkId: null,
                admission.Now,
                admission.Revision,
                admission.Revision,
                HasResult: false,
                Result: default,
                Rejection: null,
                Diagnostic: admission.Diagnostic));
        }
    }

    private sealed class ScheduleIngressRequest : PendingIngressRequest
    {
        private readonly TransactionToken _token;
        private object? _frozenArgs;
        private readonly LogicalInstant _dueAt;
        private readonly RejectionPolicy? _rejectionPolicyOverride;
        private readonly TaskCompletionSource<AdmissionReceipt> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ScheduleIngressRequest(
            BoundedKernelHost host,
            TransactionToken token,
            object? frozenArgs,
            LogicalInstant dueAt,
            RejectionPolicy? rejectionPolicyOverride)
            : base(host)
        {
            _token = token;
            _frozenArgs = frozenArgs;
            _dueAt = dueAt;
            _rejectionPolicyOverride = rejectionPolicyOverride;
        }

        internal Task<AdmissionReceipt> Task => _tcs.Task;

        internal override void ClearPayload()
        {
            _frozenArgs = null;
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
            ActiveAdvanceRequest? activeAdvance,
            List<Action> postSliceCompletions)
        {
            var admission = host._runtime.AdmitScheduleWithFrozenArgs(
                _token,
                _frozenArgs,
                _dueAt,
                _rejectionPolicyOverride);
            ClearPayload();
            host.RecordCommitOnActiveAdvance(activeAdvance, admission.Commit);
            postSliceCompletions.Add(() => _tcs.TrySetResult(admission));
        }
    }

    private sealed class CancelIngressRequest : PendingIngressRequest
    {
        private readonly WorkId _workId;
        private readonly OwnerId? _authority;
        private readonly TaskCompletionSource<CancelReceipt> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal CancelIngressRequest(BoundedKernelHost host, WorkId workId, OwnerId? authority)
            : base(host)
        {
            _workId = workId;
            _authority = authority;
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
            ActiveAdvanceRequest? activeAdvance,
            List<Action> postSliceCompletions)
        {
            var cancelReceipt = host._runtime.AdmitCancelWithoutDriverGuard(_workId, _authority);
            host.RecordCommitOnActiveAdvance(activeAdvance, cancelReceipt.Commit);

            if (cancelReceipt.Status == CancelStatus.Cancelled)
            {
                InFlightExecuteWaiter? cancelledWaiter;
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

    private abstract class InFlightExecuteWaiter
    {
        protected InFlightExecuteWaiter(WorkId workId, Revision admissionRevision)
        {
            WorkId = workId;
            AdmissionRevision = admissionRevision;
        }

        internal WorkId WorkId { get; }

        internal Revision AdmissionRevision { get; }

        internal abstract void CompleteSettled(StepExecutionDetail detail);

        internal abstract void CompleteNonSettled(
            ExecuteStatus status,
            LogicalInstant now,
            Revision settlementRevision,
            string? diagnostic);
    }

    private sealed class TypedExecuteWaiter<TResult> : InFlightExecuteWaiter
    {
        private readonly TaskCompletionSource<ExecuteReceipt<TResult>> _tcs;

        internal TypedExecuteWaiter(
            WorkId workId,
            Revision admissionRevision,
            TaskCompletionSource<ExecuteReceipt<TResult>> tcs)
            : base(workId, admissionRevision)
        {
            _tcs = tcs;
        }

        internal override void CompleteSettled(StepExecutionDetail detail)
        {
            _tcs.TrySetResult(KernelRuntime.BuildSettledExecuteReceipt<TResult>(
                WorkId,
                AdmissionRevision,
                detail));
        }

        internal override void CompleteNonSettled(
            ExecuteStatus status,
            LogicalInstant now,
            Revision settlementRevision,
            string? diagnostic)
        {
            _tcs.TrySetResult(new ExecuteReceipt<TResult>(
                status,
                WorkId,
                now,
                AdmissionRevision,
                settlementRevision,
                HasResult: false,
                Result: default,
                Rejection: null,
                Diagnostic: diagnostic));
        }
    }

    private sealed class ActiveAdvanceRequest
    {
        private readonly BoundedKernelHost _host;
        private readonly LogicalInstant _target;
        private readonly TaskCompletionSource<AdvanceReceipt> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<CommitRecord> _commits = [];
        private CancellationTokenRegistration _ctRegistration;
        private bool _registrationDisposed;
        private bool _initialized;
        private LogicalInstant _startNow;
        private Revision _startRevision;
        private int _stepsExecuted;
        private bool _completed;

        internal ActiveAdvanceRequest(BoundedKernelHost host, LogicalInstant target)
        {
            _host = host;
            _target = target;
        }

        internal LogicalInstant Target => _target;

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

    private readonly KernelRuntime _runtime;
    private readonly bool _autoDrive;
    private readonly object _queueSync = new();
    private readonly LinkedList<PendingIngressRequest> _ingressQueue = new();
    private readonly Dictionary<WorkId, InFlightExecuteWaiter> _inFlightExecuteWaiters = [];
    private readonly SemaphoreSlim _sliceGate = new(1, 1);
    private readonly SemaphoreSlim _driverSignal = new(0);
    private readonly Task? _driverTask;
    private ActiveAdvanceRequest? _activeAdvance;
    private int _signalPending;
    private bool _closing;
    private bool _closed;
    private Task? _closeTask;

    /// <summary>
    /// 使用目标 <see cref="KernelRuntime"/> 构造并发接入与有界驱动宿主。
    /// </summary>
    /// <param name="runtime">由当前宿主独占驱动的底层运行实例。</param>
    /// <param name="autoDrive">
    /// 为 <see langword="true"/> 时启动后台协作驱动循环；为 <see langword="false"/> 时关闭后台循环，
    /// 供测试或外部主循环通过 <see cref="PumpOnce"/> 进行确定性单切片步进。
    /// </param>
    /// <exception cref="ArgumentNullException">当 <paramref name="runtime"/> 为 <see langword="null"/> 时抛出。</exception>
    public BoundedKernelHost(KernelRuntime runtime, bool autoDrive = true)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        _runtime = runtime;
        _autoDrive = autoDrive;

        if (_autoDrive)
        {
            _driverTask = Task.Run(DriverLoopAsync);
        }
    }

    /// <summary>
    /// 获取宿主所驱动运行实例的诊断标识。
    /// </summary>
    public RuntimeId Id => _runtime.Id;

    /// <summary>
    /// 获取底层运行实例当前的生命周期状态（线程安全读取）。
    /// </summary>
    public RuntimeStatus Status => _runtime.Status;

    /// <summary>
    /// 获取当前外部接纳队列中处于 <c>Queued</c> 状态的物理排队请求数量（线程安全）。
    /// </summary>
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

    /// <summary>
    /// 获取当前已提交权威根的不可变只读快照（无锁透传，支持并发读取）。
    /// </summary>
    /// <returns>冻结的不可变 <see cref="StateSnapshot"/>。</returns>
    public StateSnapshot GetSnapshot() => _runtime.GetSnapshot();

    /// <summary>
    /// 导出当前待处理工作表按确定性执行顺序排列的只读摘要列表。
    /// </summary>
    /// <returns>待处理工作摘要集合。</returns>
    public IReadOnlyList<PendingWorkDescriptor> GetPendingWorkSnapshot() => _runtime.GetPendingWorkSnapshot();

    /// <summary>
    /// 从有界提交历史缓冲区读取指定起始版本号之后的提交记录，并报告是否存在覆盖缺口。
    /// </summary>
    /// <param name="fromRevisionInclusive">请求读取的起始提交版本号（包含）。</param>
    /// <returns>包含可用提交与缺口标记的 <see cref="CommitHistoryPage"/>。</returns>
    public CommitHistoryPage ReadCommitHistory(Revision fromRevisionInclusive) =>
        _runtime.ReadCommitHistory(fromRevisionInclusive);

    /// <summary>
    /// 异步提交一项立即执行事务请求至宿主有界接纳队列，并在下一安全点接纳后追踪至结算完成。
    /// </summary>
    /// <typeparam name="TArgs">事务输入参数类型。</typeparam>
    /// <typeparam name="TResult">事务返回值类型。</typeparam>
    /// <param name="handle">目标事务句柄，必须具备 <see cref="TransactionPermissions.ExternalExecutable"/> 权限。</param>
    /// <param name="args">事务入参，将在入队前立即验证并隔离冻结。</param>
    /// <param name="ct">可选取消令牌；在尚未被驱动器接纳前取消将立即物理移除排队节点并释放载荷。</param>
    /// <returns>表示该次执行从接纳到结算最终结果的异步任务。</returns>
    public Task<ExecuteReceipt<TResult>> SubmitExecuteAsync<TArgs, TResult>(
        TransactionHandle<TArgs, TResult> handle,
        TArgs args,
        CancellationToken ct = default)
    {
        if (IsHostOrRuntimeClosed())
        {
            var snap = _runtime.GetSnapshot();
            return Task.FromResult(new ExecuteReceipt<TResult>(
                ExecuteStatus.Closed,
                WorkId: null,
                snap.Now,
                snap.Revision,
                snap.Revision,
                HasResult: false,
                Result: default,
                Rejection: null,
                Diagnostic: "Host or runtime is closed."));
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromResult(new ExecuteReceipt<TResult>(
                ExecuteStatus.Cancelled,
                WorkId: null,
                LogicalInstant.Zero,
                Revision.Zero,
                Revision.Zero,
                HasResult: false,
                Result: default,
                Rejection: null,
                Diagnostic: "Execute request was cancelled before queueing."));
        }

        // 1. 先于入队完成句柄权限与参数隔离冻结校验，防止非法输入占用有限的外部队列槽位。
        if (!_runtime.TransactionRegistry.TryValidateAndFreezeArgs(
                handle,
                args,
                TransactionPermissions.ExternalExecutable,
                out var token,
                out var frozenArgs,
                out var validationError,
                out _))
        {
            var snap = _runtime.GetSnapshot();
            return Task.FromResult(new ExecuteReceipt<TResult>(
                ExecuteStatus.Rejected,
                WorkId: null,
                snap.Now,
                snap.Revision,
                snap.Revision,
                HasResult: false,
                Result: default,
                Rejection: null,
                Diagnostic: validationError));
        }

        var request = new ExecuteIngressRequest<TResult>(this, token, frozenArgs);
        if (!TryEnqueueRequest(request, out var rejectedForClosing, out var rejectedForCapacity))
        {
            request.ClearPayload();
            var snap = _runtime.GetSnapshot();
            if (rejectedForClosing)
            {
                return Task.FromResult(new ExecuteReceipt<TResult>(
                    ExecuteStatus.Closed,
                    WorkId: null,
                    snap.Now,
                    snap.Revision,
                    snap.Revision,
                    HasResult: false,
                    Result: default,
                    Rejection: null,
                    Diagnostic: "Host or runtime is closed."));
            }

            if (rejectedForCapacity)
            {
                return Task.FromResult(new ExecuteReceipt<TResult>(
                    ExecuteStatus.BudgetExhausted,
                    WorkId: null,
                    snap.Now,
                    snap.Revision,
                    snap.Revision,
                    HasResult: false,
                    Result: default,
                    Rejection: null,
                    Diagnostic: $"Host ingress queue reached MaxIngressQueueCapacity ({_runtime.Options.MaxIngressQueueCapacity})."));
            }
        }

        // 2. 入队成功后再注册取消回调；若在注册间隙已被取消或被驱动器取走，AttachRegistration 将立即清理。
        if (ct.CanBeCanceled)
        {
            var reg = ct.Register(static state => ((PendingIngressRequest)state!).CancelFromToken(), request);
            request.AttachRegistration(reg);
        }

        SignalDriver();
        return request.Task;
    }

    /// <summary>
    /// 异步提交一项定时调度工作请求至宿主有界接纳队列，并在安全点原子写入运行安排表。
    /// </summary>
    /// <typeparam name="TArgs">事务输入参数类型。</typeparam>
    /// <typeparam name="TResult">事务返回值类型。</typeparam>
    /// <param name="handle">目标事务句柄，必须具备 <see cref="TransactionPermissions.Schedulable"/> 权限。</param>
    /// <param name="args">事务入参，将在入队前立即验证并隔离冻结。</param>
    /// <param name="dueAt">预定执行逻辑时刻。</param>
    /// <param name="rejectionPolicyOverride">可选的拒绝策略覆盖。</param>
    /// <param name="ct">可选取消令牌；在尚未接纳前取消将立即物理移除排队节点并释放载荷。</param>
    /// <returns>表示接纳提交结果的异步任务。</returns>
    public Task<AdmissionReceipt> SubmitScheduleAsync<TArgs, TResult>(
        TransactionHandle<TArgs, TResult> handle,
        TArgs args,
        LogicalInstant dueAt,
        RejectionPolicy? rejectionPolicyOverride = null,
        CancellationToken ct = default)
    {
        if (IsHostOrRuntimeClosed())
        {
            var snap = _runtime.GetSnapshot();
            return Task.FromResult(new AdmissionReceipt(
                AdmissionStatus.Closed,
                WorkId: null,
                snap.Now,
                snap.Revision,
                Commit: null,
                Diagnostic: "Host or runtime is closed."));
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromResult(new AdmissionReceipt(
                AdmissionStatus.Cancelled,
                WorkId: null,
                LogicalInstant.Zero,
                Revision.Zero,
                Commit: null,
                Diagnostic: "Schedule request was cancelled before queueing."));
        }

        if (!_runtime.TransactionRegistry.TryValidateAndFreezeArgs(
                handle,
                args,
                TransactionPermissions.Schedulable,
                out var token,
                out var frozenArgs,
                out var validationError,
                out _))
        {
            var snap = _runtime.GetSnapshot();
            return Task.FromResult(new AdmissionReceipt(
                AdmissionStatus.Rejected,
                WorkId: null,
                snap.Now,
                snap.Revision,
                Commit: null,
                Diagnostic: validationError));
        }

        var request = new ScheduleIngressRequest(this, token, frozenArgs, dueAt, rejectionPolicyOverride);
        if (!TryEnqueueRequest(request, out var rejectedForClosing, out var rejectedForCapacity))
        {
            request.ClearPayload();
            var snap = _runtime.GetSnapshot();
            if (rejectedForClosing)
            {
                return Task.FromResult(new AdmissionReceipt(
                    AdmissionStatus.Closed,
                    WorkId: null,
                    snap.Now,
                    snap.Revision,
                    Commit: null,
                    Diagnostic: "Host or runtime is closed."));
            }

            if (rejectedForCapacity)
            {
                return Task.FromResult(new AdmissionReceipt(
                    AdmissionStatus.BudgetExhausted,
                    WorkId: null,
                    snap.Now,
                    snap.Revision,
                    Commit: null,
                    Diagnostic: $"Host ingress queue reached MaxIngressQueueCapacity ({_runtime.Options.MaxIngressQueueCapacity})."));
            }
        }

        if (ct.CanBeCanceled)
        {
            var reg = ct.Register(static state => ((PendingIngressRequest)state!).CancelFromToken(), request);
            request.AttachRegistration(reg);
        }

        SignalDriver();
        return request.Task;
    }

    /// <summary>
    /// 异步提交一项待处理工作取消请求至宿主有界接纳队列，并在安全点原子移除目标工作项。
    /// </summary>
    /// <param name="workId">目标待处理工作身份。</param>
    /// <param name="authority">可选的取消授权所有者；为 <see langword="null"/> 时表示外部操作员权限。</param>
    /// <param name="ct">可选取消令牌（仅取消本排队请求本身，不取消目标工作）。</param>
    /// <returns>表示取消提交结果的异步任务。</returns>
    public Task<CancelReceipt> SubmitCancelAsync(
        WorkId workId,
        OwnerId? authority = null,
        CancellationToken ct = default)
    {
        if (IsHostOrRuntimeClosed())
        {
            var snap = _runtime.GetSnapshot();
            return Task.FromResult(new CancelReceipt(
                CancelStatus.Closed,
                workId,
                snap.Now,
                snap.Revision,
                Commit: null,
                Diagnostic: "Host or runtime is closed."));
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<CancelReceipt>(ct);
        }

        var request = new CancelIngressRequest(this, workId, authority);
        if (!TryEnqueueRequest(request, out var rejectedForClosing, out var rejectedForCapacity))
        {
            var snap = _runtime.GetSnapshot();
            if (rejectedForClosing)
            {
                return Task.FromResult(new CancelReceipt(
                    CancelStatus.Closed,
                    workId,
                    snap.Now,
                    snap.Revision,
                    Commit: null,
                    Diagnostic: "Host or runtime is closed."));
            }

            if (rejectedForCapacity)
            {
                return Task.FromResult(new CancelReceipt(
                    CancelStatus.Faulted,
                    workId,
                    snap.Now,
                    snap.Revision,
                    Commit: null,
                    Diagnostic: $"Host ingress queue reached MaxIngressQueueCapacity ({_runtime.Options.MaxIngressQueueCapacity})."));
            }
        }

        if (ct.CanBeCanceled)
        {
            var reg = ct.Register(static state => ((PendingIngressRequest)state!).CancelFromToken(), request);
            request.AttachRegistration(reg);
        }

        SignalDriver();
        return request.Task;
    }

    /// <summary>
    /// 异步请求将逻辑时间推进至目标时刻 <paramref name="target"/>；在宿主驱动切片期间与外部接纳请求公平交错执行，
    /// 并连续收集推进窗口内的全部提交记录。
    /// </summary>
    /// <param name="target">推进目标上限时刻（不得早于当前 <see cref="KernelRuntime.Now"/>）。</param>
    /// <param name="ct">可选取消令牌；取消后停止后续推进（已提交的原子结果保持有效）。</param>
    /// <returns>包含连续提交记录的 <see cref="AdvanceReceipt"/> 异步任务。</returns>
    /// <exception cref="ArgumentOutOfRangeException">当运行时未关闭/故障且 <paramref name="target"/> 早于当前 <c>Now</c> 时抛出。</exception>
    /// <exception cref="InvalidOperationException">当已有另一个未完成的 <see cref="AdvanceToAsync"/> 正在进行时抛出。</exception>
    public Task<AdvanceReceipt> AdvanceToAsync(LogicalInstant target, CancellationToken ct = default)
    {
        if (IsHostOrRuntimeClosed())
        {
            var snap = _runtime.GetSnapshot();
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

        ActiveAdvanceRequest activeRequest;
        lock (_queueSync)
        {
            if (_closing || _closed || _runtime.Status == RuntimeStatus.Closed)
            {
                var snap = _runtime.GetSnapshot();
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

            if (_runtime.Status == RuntimeStatus.Faulted)
            {
                var snap = _runtime.GetSnapshot();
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

            var currentNow = _runtime.Now;
            if (target < currentNow)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(target),
                    target,
                    $"AdvanceToAsync target ({target}) cannot be earlier than current Now ({currentNow}).");
            }

            activeRequest = new ActiveAdvanceRequest(this, target);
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
    /// 在调用线程上确定性地执行单个宿主调度切片（先有界排空外部请求，再有界步进/结算），
    /// 主要用于 <c>autoDrive: false</c> 模式下的确定性时序验证。
    /// </summary>
    /// <returns>若本切片实际处理了任何外部接纳、步进或结算则返回 <see langword="true"/>；若无待处理工作则返回 <see langword="false"/>。</returns>
    /// <exception cref="InvalidOperationException">当发生重入驱动或外部绕过宿主直接占有 <see cref="KernelRuntime"/> 时抛出。</exception>
    public bool PumpOnce()
    {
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
    /// 优雅关闭宿主与底层运行实例：拒绝新提交、排空未接纳队列为 <c>Closed</c>、等待当前安全步进结束、
    /// 关闭 <see cref="KernelRuntime"/>，并将全部已接纳但未结算的在途 <c>Execute</c> 等待者明确完成为 <c>Closed</c>。
    /// </summary>
    /// <returns>表示异步关闭流程完成且所有在途任务均已明确结算的任务。</returns>
    public Task CloseAsync()
    {
        TaskCompletionSource? closeTcsToRun = null;
        Task closeTask;
        lock (_queueSync)
        {
            if (_closeTask is not null)
            {
                return _closeTask;
            }

            _closing = true;

            // 1. 仅在短锁内原子发布共享 _closeTask 并置位 _closing，绝不在持有 _queueSync 时同步进入 CloseCoreAsync()；
            //    因为 CloseCoreAsync() 会调用 CancellationTokenRegistration.Dispose()，若此时另一线程正执行 cts.Cancel()
            //    并等待 _queueSync（CancelQueuedRequest / CancelActiveAdvance），锁内 Dispose 将触发经典的 AB-BA 死锁。
            closeTcsToRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            closeTask = _closeTask = closeTcsToRun.Task;
        }

        // 2. 彻底释放 _queueSync 后再执行异步关闭流程，保证全部注销、队列完成与门锁等待均可无阻塞推进。
        _ = ExecuteCloseAsync(closeTcsToRun);
        return closeTask;
    }

    /// <summary>
    /// 同步释放宿主资源并阻塞等待优雅关闭完成。
    /// </summary>
    public void Dispose()
    {
        CloseAsync().GetAwaiter().GetResult();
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
        // 1. 先在短锁内摘除所有尚未接纳的排队请求并剥离取消注册句柄（不在此锁内 Dispose），确保不再有新请求进入运行实例。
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

        // 2. 在锁外完成所有未接纳排队等待者，防止用户延续回调阻塞内部队列锁。
        var preCloseSnap = _runtime.GetSnapshot();
        for (var i = 0; i < queuedSnapshot.Count; i++)
        {
            queuedSnapshot[i].CompleteClosed(preCloseSnap.Now, preCloseSnap.Revision);
        }

        // 3. 唤醒并等待后台驱动任务退出当前安全步进；随后获取切片门锁确保无并发单步运行。
        SignalDriver();
        if (_driverTask is not null)
        {
            await _driverTask.ConfigureAwait(false);
        }

        await _sliceGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // 4. 在独占驱动门锁下关闭内核（已接纳但未结算的 PendingWork 保留在内核中供诊断查询）。
            _runtime.Close();
        }
        finally
        {
            _sliceGate.Release();
        }

        // 5. 提取所有仍未结算的在途 Execute 等待者与激活中的 AdvanceToAsync，全部明确完成为 Closed。
        List<InFlightExecuteWaiter> remainingWaiters;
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

        var postCloseSnap = _runtime.GetSnapshot();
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
        if (!_runtime.TryEnterDriver())
        {
            throw new InvalidOperationException(
                "KernelRuntime driver lock is held externally; BoundedKernelHost must be the exclusive driver.");
        }

        var postSliceCompletions = new List<Action>();
        var didAnyWork = false;

        try
        {
            ActiveAdvanceRequest? activeAdvance;
            var batch = new List<PendingIngressRequest>(_runtime.Options.MaxIngressAdmissionsPerBatch);
            var registrationsToDispose = new List<CancellationTokenRegistration>();

            // 1. 阶段 A（安全点有界接纳）：在短锁内摘取至多 MaxIngressAdmissionsPerBatch 条排队请求，
            //    并在接纳前初始化活跃 AdvanceToAsync 的起始版本号，保证其 Commits 覆盖全部交错提交（F21）。
            lock (_queueSync)
            {
                if (_closing || _closed)
                {
                    return false;
                }

                activeAdvance = _activeAdvance;
                activeAdvance?.EnsureInitialized(_runtime.Now, _runtime.Revision);

                var limit = _runtime.Options.MaxIngressAdmissionsPerBatch;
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
                batch[i].ProcessAdmissionInSlice(this, activeAdvance, postSliceCompletions);
            }

            // 2. 阶段 B（有界步进与结算）：每切片最多运行 MaxAdvanceStepsPerHostSlice 步，
            //    确保长时间 AdvanceTo 不会饿死后续外部 Cancel 或 Execute 的安全点接纳（F19）。
            var stepLimit = _runtime.Options.MaxAdvanceStepsPerHostSlice;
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
                        activeAdvance?.EnsureInitialized(_runtime.Now, _runtime.Revision);
                    }
                    hasInFlightWaiters = _inFlightExecuteWaiters.Count > 0;
                }

                if (shouldStopForClosing || (activeAdvance is null && !hasInFlightWaiters))
                {
                    break;
                }

                didAnyWork = true;
                var stepTarget = activeAdvance?.Target ?? _runtime.Now;
                var detail = _runtime.StepWithoutDriverGuard(stepTarget);

                RecordCommitOnActiveAdvance(activeAdvance, detail.Receipt.Commit);

                if (detail.Receipt.StopReason == ExecutionStopReason.StepExecuted)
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

                    if (detail.SettledWorkId is WorkId settledId)
                    {
                        InFlightExecuteWaiter? settledWaiter;
                        lock (_queueSync)
                        {
                            _inFlightExecuteWaiters.Remove(settledId, out settledWaiter);
                        }

                        if (settledWaiter is not null)
                        {
                            var waiter = settledWaiter;
                            postSliceCompletions.Add(() => waiter.CompleteSettled(detail));
                        }
                    }

                    // 若本步成功提交（无论是到期工作还是时间边界回调），均检查是否有在途 Execute 工作被内部 Cancel 掉，避免等待者永久悬空。
                    if (detail.Receipt.Commit?.Outcome == TransactionOutcome.Committed)
                    {
                        CollectCancelledInFlightWaiters(detail.Receipt, postSliceCompletions);
                    }

                    continue;
                }

                // 当遇到 Faulted / BudgetExhausted / Closed 时，及时结算所有受阻的在途 Execute 等待者，
                // 同时保留内核 PendingWork 中的未执行项供诊断或后续恢复。
                if (detail.Receipt.StopReason is ExecutionStopReason.Faulted
                    or ExecutionStopReason.BudgetExhausted
                    or ExecutionStopReason.Closed)
                {
                    var mappedExecuteStatus = detail.Receipt.StopReason switch
                    {
                        ExecutionStopReason.Faulted => ExecuteStatus.Faulted,
                        ExecutionStopReason.Closed => ExecuteStatus.Closed,
                        _ => ExecuteStatus.BudgetExhausted
                    };

                    List<InFlightExecuteWaiter> stalledWaiters;
                    lock (_queueSync)
                    {
                        stalledWaiters = [.. _inFlightExecuteWaiters.Values];
                        _inFlightExecuteWaiters.Clear();
                    }

                    for (var w = 0; w < stalledWaiters.Count; w++)
                    {
                        var waiter = stalledWaiters[w];
                        postSliceCompletions.Add(() => waiter.CompleteNonSettled(
                            mappedExecuteStatus,
                            detail.Receipt.Now,
                            detail.Receipt.Revision,
                            detail.Receipt.Diagnostic));
                    }
                }

                if (activeAdvance is not null)
                {
                    AdvanceReceipt? advanceReceipt = null;
                    CancellationTokenRegistration advanceReg = default;
                    lock (_queueSync)
                    {
                        if (ReferenceEquals(_activeAdvance, activeAdvance))
                        {
                            advanceReceipt = activeAdvance.BuildReceipt(
                                detail.Receipt.StopReason,
                                detail.Receipt.Now,
                                detail.Receipt.Revision,
                                detail.Receipt.Diagnostic);
                            _activeAdvance = null;
                            advanceReg = activeAdvance.DetachRegistrationLocked();
                        }
                    }

                    advanceReg.Dispose();
                    if (advanceReceipt is not null)
                    {
                        var finishedAdvance = activeAdvance;
                        var finishedReceipt = advanceReceipt;
                        postSliceCompletions.Add(() => finishedAdvance.Complete(finishedReceipt));
                    }
                }

                break;
            }

            return didAnyWork;
        }
        finally
        {
            _runtime.ExitDriver();

            // 3. 在释放一切内部锁与驱动权后完成外部 TaskCompletionSource，杜绝同步延续重入死锁。
            for (var i = 0; i < postSliceCompletions.Count; i++)
            {
                postSliceCompletions[i]();
            }
        }
    }

    private bool TryEnqueueRequest(
        PendingIngressRequest request,
        out bool rejectedForClosing,
        out bool rejectedForCapacity)
    {
        lock (_queueSync)
        {
            if (_closing || _closed || _runtime.Status == RuntimeStatus.Closed)
            {
                rejectedForClosing = true;
                rejectedForCapacity = false;
                return false;
            }

            if (_ingressQueue.Count >= _runtime.Options.MaxIngressQueueCapacity)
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

        // 1. 若请求仍处于 Queued，在短锁内 O(1) 物理摘除链表节点并清空载荷引用（F20），
        //    确保即使在驱动长期阻塞下反复提交与取消，物理内存与队列节点数仍严格受限于上限。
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
        lock (_queueSync)
        {
            if (_inFlightExecuteWaiters.Count == 0)
            {
                return;
            }

            var pending = _runtime.GetPendingWorkSnapshot();
            var pendingIds = new HashSet<WorkId>(pending.Count);
            for (var i = 0; i < pending.Count; i++)
            {
                pendingIds.Add(pending[i].Id);
            }

            List<WorkId>? removedIds = null;
            foreach (var pair in _inFlightExecuteWaiters)
            {
                if (!pendingIds.Contains(pair.Key))
                {
                    removedIds ??= [];
                    removedIds.Add(pair.Key);
                    var waiter = pair.Value;
                    postSliceCompletions.Add(() => waiter.CompleteNonSettled(
                        ExecuteStatus.Cancelled,
                        stepReceipt.Now,
                        stepReceipt.Revision,
                        "Admitted Execute work item was cancelled before execution."));
                }
            }

            if (removedIds is not null)
            {
                for (var i = 0; i < removedIds.Count; i++)
                {
                    _inFlightExecuteWaiters.Remove(removedIds[i]);
                }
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
        if (_runtime.Status == RuntimeStatus.Closed)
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
}
