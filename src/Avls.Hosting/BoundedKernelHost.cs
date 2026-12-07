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
            ref ActiveAdvanceRequest? activeAdvance,
            List<Action> postSliceCompletions);
    }

    private sealed class TypedExecuteIngressRequest<TResult> : PendingIngressRequest
    {
        private PreparedWorkRequest? _prepared;
        private readonly TaskCompletionSource<ExecuteReceipt<TResult>> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TypedExecuteIngressRequest(BoundedKernelHost host, PreparedWorkRequest prepared)
            : base(host)
        {
            _prepared = prepared;
        }

        internal Task<ExecuteReceipt<TResult>> Task => _tcs.Task;

        internal override void ClearPayload()
        {
            _prepared?.ClearPayload();
            _prepared = null;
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
            var status = MapAdmissionFailure(admission.Status);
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

    private sealed class StructuredExecuteIngressRequest : PendingIngressRequest
    {
        private readonly ExportId? _exportId;
        private PreparedWorkRequest? _prepared;
        private readonly TaskCompletionSource<StructuredExecuteReceipt> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal StructuredExecuteIngressRequest(
            BoundedKernelHost host,
            ExportId? exportId,
            PreparedWorkRequest prepared)
            : base(host)
        {
            _exportId = exportId;
            _prepared = prepared;
        }

        internal Task<StructuredExecuteReceipt> Task => _tcs.Task;

        internal override void ClearPayload()
        {
            _prepared?.ClearPayload();
            _prepared = null;
        }

        internal override void CompleteCancelled()
        {
            _tcs.TrySetResult(new StructuredExecuteReceipt(
                ExecuteStatus.Cancelled,
                _exportId,
                WorkId: null,
                LogicalInstant.Zero,
                Revision.Zero,
                Revision.Zero,
                Result: null,
                Rejection: null,
                Diagnostic: "Queued ExecuteExport request was cancelled via CancellationToken before admission."));
        }

        internal override void CompleteClosed(LogicalInstant now, Revision revision)
        {
            _tcs.TrySetResult(new StructuredExecuteReceipt(
                ExecuteStatus.Closed,
                _exportId,
                WorkId: null,
                now,
                revision,
                revision,
                Result: null,
                Rejection: null,
                Diagnostic: "Host closed before queued ExecuteExport request was admitted."));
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
                var waiter = new StructuredExecuteWaiter(_exportId, workId, admission.Revision, _tcs);
                lock (host._queueSync)
                {
                    host._inFlightExecuteWaiters.Add(workId, waiter);
                }

                return;
            }

            postSliceCompletions.Add(() =>
                _tcs.TrySetResult(new StructuredExecuteReceipt(
                    MapAdmissionFailure(admission.Status),
                    _exportId,
                    WorkId: null,
                    admission.Now,
                    admission.Revision,
                    admission.Revision,
                    Result: null,
                    Rejection: null,
                    Diagnostic: admission.Diagnostic)));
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
            _prepared?.ClearPayload();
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

        internal abstract void CompleteSettled(DriverStepResult stepResult);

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

        internal override void CompleteSettled(DriverStepResult stepResult)
        {
            if (stepResult.WorkOutcome == TransactionOutcome.Committed)
            {
                _tcs.TrySetResult(new ExecuteReceipt<TResult>(
                    ExecuteStatus.Committed,
                    WorkId,
                    stepResult.Receipt.Now,
                    AdmissionRevision,
                    stepResult.Receipt.Revision,
                    HasResult: stepResult.HasIsolatedResult,
                    Result: stepResult.HasIsolatedResult ? (TResult?)stepResult.IsolatedResult : default,
                    Rejection: null,
                    Diagnostic: null));
                return;
            }

            if (stepResult.WorkOutcome == TransactionOutcome.Rejected)
            {
                _tcs.TrySetResult(new ExecuteReceipt<TResult>(
                    ExecuteStatus.Rejected,
                    WorkId,
                    stepResult.Receipt.Now,
                    AdmissionRevision,
                    stepResult.Receipt.Revision,
                    HasResult: false,
                    Result: default,
                    Rejection: stepResult.Rejection,
                    Diagnostic: stepResult.Receipt.Diagnostic));
                return;
            }

            _tcs.TrySetResult(new ExecuteReceipt<TResult>(
                ExecuteStatus.Faulted,
                WorkId,
                stepResult.Receipt.Now,
                AdmissionRevision,
                stepResult.Receipt.Revision,
                HasResult: false,
                Result: default,
                Rejection: stepResult.Rejection,
                Diagnostic: stepResult.Receipt.Diagnostic));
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

    private sealed class StructuredExecuteWaiter : InFlightExecuteWaiter
    {
        private readonly ExportId? _exportId;
        private readonly TaskCompletionSource<StructuredExecuteReceipt> _tcs;

        internal StructuredExecuteWaiter(
            ExportId? exportId,
            WorkId workId,
            Revision admissionRevision,
            TaskCompletionSource<StructuredExecuteReceipt> tcs)
            : base(workId, admissionRevision)
        {
            _exportId = exportId;
            _tcs = tcs;
        }

        internal override void CompleteSettled(DriverStepResult stepResult)
        {
            if (stepResult.WorkOutcome == TransactionOutcome.Committed)
            {
                _tcs.TrySetResult(new StructuredExecuteReceipt(
                    ExecuteStatus.Committed,
                    _exportId,
                    WorkId,
                    stepResult.Receipt.Now,
                    AdmissionRevision,
                    stepResult.Receipt.Revision,
                    stepResult.StructuredResult,
                    Rejection: null,
                    Diagnostic: null));
                return;
            }

            if (stepResult.WorkOutcome == TransactionOutcome.Rejected)
            {
                _tcs.TrySetResult(new StructuredExecuteReceipt(
                    ExecuteStatus.Rejected,
                    _exportId,
                    WorkId,
                    stepResult.Receipt.Now,
                    AdmissionRevision,
                    stepResult.Receipt.Revision,
                    Result: null,
                    Rejection: stepResult.Rejection,
                    Diagnostic: stepResult.Receipt.Diagnostic));
                return;
            }

            _tcs.TrySetResult(new StructuredExecuteReceipt(
                ExecuteStatus.Faulted,
                _exportId,
                WorkId,
                stepResult.Receipt.Now,
                AdmissionRevision,
                stepResult.Receipt.Revision,
                Result: null,
                Rejection: stepResult.Rejection,
                Diagnostic: stepResult.Receipt.Diagnostic));
        }

        internal override void CompleteNonSettled(
            ExecuteStatus status,
            LogicalInstant now,
            Revision settlementRevision,
            string? diagnostic)
        {
            _tcs.TrySetResult(new StructuredExecuteReceipt(
                status,
                _exportId,
                WorkId,
                now,
                AdmissionRevision,
                settlementRevision,
                Result: null,
                Rejection: null,
                Diagnostic: diagnostic));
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
        : this(AcquireOrThrow(runtime), options, autoDrive)
    {
    }

    private static KernelDriverLease AcquireOrThrow(KernelRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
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
    /// 以绑定客户端身份异步提交一项强类型立即执行事务请求至宿主有界接纳队列，并在下一安全点接纳后追踪至结算完成。
    /// </summary>
    /// <typeparam name="TArgs">事务输入参数类型。</typeparam>
    /// <typeparam name="TResult">事务返回值类型。</typeparam>
    /// <param name="client">发起请求的绑定能力客户端。</param>
    /// <param name="handle">目标事务句柄，必须对本主体开放 <see cref="TransactionPermissions.ExternalExecutable"/>。</param>
    /// <param name="args">事务入参，将在入队前验证权限并冻结隔离。</param>
    /// <param name="ct">可选取消令牌；未接纳前取消将 O(1) 物理移除队列节点并释放载荷。</param>
    /// <returns>强类型执行回执任务。</returns>
    public Task<ExecuteReceipt<TResult>> SubmitExecuteAsync<TArgs, TResult>(
        RuntimeClient client,
        TransactionHandle<TArgs, TResult> handle,
        TArgs args,
        CancellationToken ct = default)
    {
        if (IsHostOrRuntimeClosed())
        {
            var snap = _lease.GetSnapshot();
            return Task.FromResult(new ExecuteReceipt<TResult>(
                ExecuteStatus.Closed, null, snap.Now, snap.Revision, snap.Revision, false, default, null, "Host or runtime is closed."));
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromResult(new ExecuteReceipt<TResult>(
                ExecuteStatus.Cancelled, null, LogicalInstant.Zero, Revision.Zero, Revision.Zero, false, default, null, "Execute request was cancelled before queueing."));
        }

        if (!_lease.TryPrepareExecute(client, handle, args, out var prepared, out var validationError))
        {
            var snap = _lease.GetSnapshot();
            return Task.FromResult(new ExecuteReceipt<TResult>(
                ExecuteStatus.Rejected, null, snap.Now, snap.Revision, snap.Revision, false, default, null, validationError));
        }

        var request = new TypedExecuteIngressRequest<TResult>(this, prepared!);
        if (!TryEnqueueRequest(request, out var rejectedForClosing, out var rejectedForCapacity))
        {
            request.ClearPayload();
            var snap = _lease.GetSnapshot();
            if (rejectedForClosing)
            {
                return Task.FromResult(new ExecuteReceipt<TResult>(
                    ExecuteStatus.Closed, null, snap.Now, snap.Revision, snap.Revision, false, default, null, "Host or runtime is closed."));
            }

            if (rejectedForCapacity)
            {
                return Task.FromResult(new ExecuteReceipt<TResult>(
                    ExecuteStatus.BudgetExhausted, null, snap.Now, snap.Revision, snap.Revision, false, default, null,
                    $"Host ingress queue reached MaxIngressQueueCapacity ({_options.MaxIngressQueueCapacity})."));
            }
        }

        AttachCancellationIfNeeded(request, ct);
        SignalDriver();
        return request.Task;
    }

    /// <summary>
    /// 以绑定客户端身份通过稳定 <see cref="ExportId"/> 异步提交结构化公共导出立即执行请求。
    /// </summary>
    /// <param name="client">发起请求的绑定能力客户端。</param>
    /// <param name="exportId">目标公共命令导出标识。</param>
    /// <param name="input">有界结构化输入载荷。</param>
    /// <param name="ct">可选取消令牌。</param>
    /// <returns>结构化执行回执任务。</returns>
    public Task<StructuredExecuteReceipt> SubmitExecuteExportAsync(
        RuntimeClient client,
        ExportId exportId,
        StructuredPayload input,
        CancellationToken ct = default) =>
        SubmitExecuteExportCoreAsync(client, exportId, publicName: null, input, ct);

    /// <summary>
    /// 以绑定客户端身份通过唯一公共名称异步提交结构化公共导出立即执行请求。
    /// </summary>
    /// <param name="client">发起请求的绑定能力客户端。</param>
    /// <param name="publicName">公共导出名称（精确匹配）。</param>
    /// <param name="input">有界结构化输入载荷。</param>
    /// <param name="ct">可选取消令牌。</param>
    /// <returns>结构化执行回执任务。</returns>
    public Task<StructuredExecuteReceipt> SubmitExecuteExportAsync(
        RuntimeClient client,
        string publicName,
        StructuredPayload input,
        CancellationToken ct = default) =>
        SubmitExecuteExportCoreAsync(client, exportId: null, publicName, input, ct);

    /// <summary>
    /// 以绑定客户端身份异步提交一项强类型定时调度工作请求至宿主有界接纳队列。
    /// </summary>
    /// <typeparam name="TArgs">事务输入参数类型。</typeparam>
    /// <typeparam name="TResult">事务返回值类型。</typeparam>
    /// <param name="client">发起请求的绑定能力客户端。</param>
    /// <param name="handle">目标事务句柄。</param>
    /// <param name="args">事务入参。</param>
    /// <param name="dueAt">预定执行逻辑时刻。</param>
    /// <param name="rejectionPolicyOverride">可选拒绝策略覆盖（仅限目标所有者调度自身定义）。</param>
    /// <param name="ct">可选取消令牌。</param>
    /// <returns>接纳提交回执任务。</returns>
    public Task<AdmissionReceipt> SubmitScheduleAsync<TArgs, TResult>(
        RuntimeClient client,
        TransactionHandle<TArgs, TResult> handle,
        TArgs args,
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
    /// 以绑定客户端身份通过稳定 <see cref="ExportId"/> 异步提交一项公共导出定时调度请求。
    /// </summary>
    /// <param name="client">发起请求的绑定能力客户端。</param>
    /// <param name="exportId">目标公共命令导出标识。</param>
    /// <param name="input">有界结构化输入载荷。</param>
    /// <param name="dueAt">预定执行逻辑时刻。</param>
    /// <param name="ct">可选取消令牌。</param>
    /// <returns>接纳提交回执任务。</returns>
    public Task<AdmissionReceipt> SubmitScheduleExportAsync(
        RuntimeClient client,
        ExportId exportId,
        StructuredPayload input,
        LogicalInstant dueAt,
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
                AdmissionStatus.Cancelled, null, LogicalInstant.Zero, Revision.Zero, null, "ScheduleExport request was cancelled before queueing."));
        }

        if (!_lease.TryPrepareScheduleExport(client, exportId, input, dueAt, out var prepared, out var validationError))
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
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(additionalAllowance);

        _sliceGate.Wait();
        try
        {
            if (IsHostOrRuntimeClosed() || _lease.IsDisposed)
            {
                throw new InvalidOperationException("Cannot grant extra same-instant work allowance on a closed host.");
            }

            _lease.GrantExtraSameInstantWork(additionalAllowance);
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

    private Task<StructuredExecuteReceipt> SubmitExecuteExportCoreAsync(
        RuntimeClient client,
        ExportId? exportId,
        string? publicName,
        StructuredPayload input,
        CancellationToken ct)
    {
        if (IsHostOrRuntimeClosed())
        {
            var snap = _lease.GetSnapshot();
            return Task.FromResult(new StructuredExecuteReceipt(
                ExecuteStatus.Closed, exportId, null, snap.Now, snap.Revision, snap.Revision, null, null, "Host or runtime is closed."));
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromResult(new StructuredExecuteReceipt(
                ExecuteStatus.Cancelled, exportId, null, LogicalInstant.Zero, Revision.Zero, Revision.Zero, null, null, "ExecuteExport request was cancelled before queueing."));
        }

        PreparedWorkRequest? prepared;
        ExportId? resolvedExportId = exportId;
        string validationError;
        var ok = exportId.HasValue
            ? _lease.TryPrepareExecuteExport(client, exportId.Value, input, out prepared, out validationError)
            : _lease.TryPrepareExecuteExport(client, publicName!, input, out prepared, out resolvedExportId, out validationError);

        if (!ok)
        {
            var snap = _lease.GetSnapshot();
            return Task.FromResult(new StructuredExecuteReceipt(
                ExecuteStatus.Rejected, resolvedExportId, null, snap.Now, snap.Revision, snap.Revision, null, null, validationError));
        }

        var request = new StructuredExecuteIngressRequest(this, resolvedExportId, prepared!);
        if (!TryEnqueueRequest(request, out var rejectedForClosing, out var rejectedForCapacity))
        {
            request.ClearPayload();
            var snap = _lease.GetSnapshot();
            if (rejectedForClosing)
            {
                return Task.FromResult(new StructuredExecuteReceipt(
                    ExecuteStatus.Closed, resolvedExportId, null, snap.Now, snap.Revision, snap.Revision, null, null, "Host or runtime is closed."));
            }

            if (rejectedForCapacity)
            {
                return Task.FromResult(new StructuredExecuteReceipt(
                    ExecuteStatus.BudgetExhausted, resolvedExportId, null, snap.Now, snap.Revision, snap.Revision, null, null,
                    $"Host ingress queue reached MaxIngressQueueCapacity ({_options.MaxIngressQueueCapacity})."));
            }
        }

        AttachCancellationIfNeeded(request, ct);
        SignalDriver();
        return request.Task;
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
                    $"Host ingress queue reached MaxIngressQueueCapacity ({_options.MaxIngressQueueCapacity})."));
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
                    CancelStatus.Faulted, workId, snap.Now, snap.Revision, null,
                    $"Host ingress queue reached MaxIngressQueueCapacity ({_options.MaxIngressQueueCapacity})."));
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
                        InFlightExecuteWaiter? settledWaiter;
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
                            stepResult.Receipt.Now,
                            stepResult.Receipt.Revision,
                            stepResult.Receipt.Diagnostic));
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
                        postSliceCompletions);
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

        CompleteActiveAdvance(ref activeAdvance, stopReason, currentNow, currentRev, diagnostic, postSliceCompletions);
    }

    private void CompleteActiveAdvance(
        ref ActiveAdvanceRequest? activeAdvance,
        ExecutionStopReason stopReason,
        LogicalInstant now,
        Revision revision,
        string? diagnostic,
        List<Action> postSliceCompletions)
    {
        if (activeAdvance is null)
        {
            return;
        }

        var targetRequest = activeAdvance;
        AdvanceReceipt? advanceReceipt = null;
        CancellationTokenRegistration advanceReg = default;
        lock (_queueSync)
        {
            if (ReferenceEquals(_activeAdvance, targetRequest))
            {
                advanceReceipt = targetRequest.BuildReceipt(stopReason, now, revision, diagnostic);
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
        lock (_queueSync)
        {
            if (_inFlightExecuteWaiters.Count == 0)
            {
                return;
            }

            var pending = _lease.GetPendingWorkSnapshot();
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
