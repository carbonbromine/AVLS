// ============================================================================
// 模块分层：Host / Adapter - 独立内核外并发有界宿主（Avls.Hosting）
// 文件职责：实现位于独立程序集 Avls.Hosting 中的并发有界宿主 BoundedKernelHost，仅通过
//           KernelDriverLease 独占窄边界驱动 KernelRuntime，保障安全点优先接纳（R31-F02）、
//           异步推进步数与提交记录双预算（R31-F03）、物理槽位 O(1) 取消回收及无死锁优雅关闭。
// ============================================================================

using System.Runtime.ExceptionServices;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;

namespace Avls.Hosting;

// 仅测试程序集在指定宿主的安全点注入哨兵异常。生产代码不配置钩子，也不改变内核行为。
internal enum HostTestPoint { AfterAdmission, AfterStep, Deliver, AfterLeaseClose }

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
    internal Action<HostTestPoint>? TestHook { get; set; }

    private enum IngressRequestState
    {
        Queued = 0,
        Claimed = 1,
        Cancelled = 2,
        Closed = 3
    }

    // 交付动作及其任务的失败出口必须一起移动。局部切片持有这对操作，直到交付或失败。
    private readonly record struct Completion(Action Publish, Action<Exception> Fail);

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
            var unregisterImmediately = false;
            lock (_host._queueSync)
            {
                if (_registrationDisposed || State != IngressRequestState.Queued)
                {
                    unregisterImmediately = true;
                }
                else
                {
                    _ctRegistration = registration;
                }
            }

            if (unregisterImmediately)
            {
                registration.Unregister();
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

        internal abstract void Fail(Exception error);

        internal abstract void ClearPayload();

        internal abstract void CompleteCancelled();

        internal abstract void CompleteClosed(LogicalInstant now, Revision revision);

        internal abstract void ProcessAdmissionInSlice(
            BoundedKernelHost host,
            ref ActiveAdvanceRequest? activeAdvance,
            List<Completion> postSliceCompletions);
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

        internal override void Fail(Exception error) => _tcs.TrySetException(error);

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
            List<Completion> postSliceCompletions)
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

            postSliceCompletions.Add(new(() => CompleteAdmissionFailure(admission), Fail));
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

        internal override void Fail(Exception error) => _tcs.TrySetException(error);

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
            List<Completion> postSliceCompletions)
        {
            host.CompleteActiveAdvanceIfCommitBudgetExhausted(ref activeAdvance, postSliceCompletions);

            var prepared = _prepared!;
            var admission = host._lease.AdmitPrepared(prepared);
            ClearPayload();
            postSliceCompletions.Add(new(() => _tcs.TrySetResult(admission), Fail));
            host.RecordCommitOnActiveAdvance(activeAdvance, admission.Commit);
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

        internal override void Fail(Exception error) => _tcs.TrySetException(error);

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
            List<Completion> postSliceCompletions)
        {
            host.CompleteActiveAdvanceIfCommitBudgetExhausted(ref activeAdvance, postSliceCompletions);

            var cancelReceipt = _isAdmin
                ? host._lease.CancelAsAdmin(_workId)
                : host._lease.Cancel(_client!, _workId);

            if (cancelReceipt.Status == CancelStatus.Cancelled)
                host.CollectCancelledWaiter(_workId, cancelReceipt.Now, cancelReceipt.Revision, postSliceCompletions);

            postSliceCompletions.Add(new(() => _tcs.TrySetResult(cancelReceipt), Fail));
            host.RecordCommitOnActiveAdvance(activeAdvance, cancelReceipt.Commit);
            if (cancelReceipt.Status == CancelStatus.Cancelled && !host._lease.HasDueWorkAtNow()) host.EndBlock();
        }
    }

    // 只有一种执行结果。接纳后保留关联身份和版本，不再持有入参或任何业务类型信息。
    private sealed class ExecuteWaiter(WorkId workId, Revision admissionRevision, TaskCompletionSource<ExecuteReceipt> completion)
    {
        internal WorkId WorkId { get; } = workId;

        internal void Fail(Exception error) => completion.TrySetException(error);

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
            var unregisterImmediately = false;
            lock (_host._queueSync)
            {
                if (_registrationDisposed)
                {
                    unregisterImmediately = true;
                }
                else
                {
                    _ctRegistration = registration;
                }
            }

            if (unregisterImmediately)
            {
                registration.Unregister();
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
            _tcs.TrySetResult(receipt);
        }

        internal void Fail(Exception error) => _tcs.TrySetException(error);

        internal void Cancel()
        {
            _tcs.TrySetCanceled();
        }
    }

    private readonly KernelDriverLease _lease;
    private readonly BoundedKernelHostOptions _options;
    private readonly bool _autoDrive;
    // 短锁保护入队、认领、活动槽与唯一关闭任务。切片门只串行驱动与回收，不参与取消回调。
    private readonly object _queueSync = new();
    private readonly LinkedList<PendingIngressRequest> _ingressQueue = new();
    // 仅切片门持有者可写等待表，因而查找、准备回执和枚举不需要长时间持有队列锁。
    // 运行时增删还须取得 _queueSync，以同步切片外驱动对 Count 的读取。关闭收尾时驱动已退出。
    private readonly Dictionary<WorkId, ExecuteWaiter> _inFlightExecuteWaiters = [];
    private readonly SemaphoreSlim _sliceGate = new(1, 1);
    private readonly SemaphoreSlim _driverSignal = new(0);
    private readonly Task? _driverTask;
    // 活动槽由短锁仲裁。预算、版本与提交列表只能由持有切片门的执行者填写。
    private ActiveAdvanceRequest? _activeAdvance;
    private int _signalPending;
    private bool _closing;
    private bool _closed;
    // 首次关闭者在短锁中发布唯一任务。完成责任归 ExecuteCloseAsync，失败后也不重建。
    private Task? _closeTask;
    // 首个故障决定未知结果。驱动与关闭执行者可能重复观察同一异常，按对象身份去重。
    private List<Exception>? _failures;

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
    /// <returns>编码执行回执任务。宿主异常且结果未知时任务传播原异常，不能据此推定请求未执行。</returns>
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
    /// <remarks>
    /// 取消立即放弃后续单步。切片门内已经认领的单步仍可提交。新请求的统计从首次获得处理权的安全点开始。
    /// 若旧步提交后目标才落到过去，本任务以 <see cref="ArgumentOutOfRangeException"/> 结束，驱动继续服务。
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">入口目标早于当前时刻或显式预算非正，调用同步失败。</exception>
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
            return StoppedAdvance(ExecutionStopReason.Closed);
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<AdvanceReceipt>(ct);
        }

        var effectiveMaxSteps = maxSteps ?? _options.DefaultMaxStepsPerAdvanceRequest;
        var effectiveMaxCommits = maxCommits ?? _options.DefaultMaxCommitsPerAdvanceRequest;

        // 入口只读取已发布视图，不等切片门。此后仍可能有旧步提交，执行权必须在切片内重新判定。
        var status = _lease.Status;
        var currentNow = _lease.Now;
        ActiveAdvanceRequest? activeRequest = null;
        lock (_queueSync)
        {
            if (!_closing && !_closed && status == RuntimeStatus.Running)
            {
                if (_activeAdvance is not null)
                    throw new InvalidOperationException("Another AdvanceToAsync operation is already active on this BoundedKernelHost.");
                if (target < currentNow)
                    throw ExpiredTarget(target, currentNow);

                activeRequest = new ActiveAdvanceRequest(this, target, effectiveMaxSteps, effectiveMaxCommits);
                _activeAdvance = activeRequest;
            }
            else if (_closing || _closed)
            {
                status = RuntimeStatus.Closed;
            }
        }
        if (activeRequest is null)
            return StoppedAdvance(status == RuntimeStatus.Closed ? ExecutionStopReason.Closed : ExecutionStopReason.Faulted);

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

    private Task<AdvanceReceipt> StoppedAdvance(ExecutionStopReason reason)
    {
        var snap = _lease.GetSnapshot();
        return Task.FromResult(new AdvanceReceipt(reason, snap.Now, snap.Now, snap.Revision, snap.Revision,
            StepsExecuted: 0, Array.Empty<CommitRecord>(),
            reason == ExecutionStopReason.Closed ? "Host or runtime is closed." : "Runtime is faulted."));
    }

    private static ArgumentOutOfRangeException ExpiredTarget(LogicalInstant target, LogicalInstant now) =>
        new(nameof(target), target, $"AdvanceToAsync target ({target}) cannot be earlier than current Now ({now}).");

    /// <summary>
    /// 使用配置默认双预算异步推进至目标时刻。取消后已认领的单步仍允许提交。
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">入口目标过期时同步抛出，安全点才过期时由返回的任务报告。</exception>
    /// <param name="target">推进目标上限时刻。</param>
    /// <param name="ct">可选取消令牌。</param>
    /// <returns>包含连续有界提交记录的 <see cref="AdvanceReceipt"/> 异步任务。</returns>
    public Task<AdvanceReceipt> AdvanceToAsync(LogicalInstant target, CancellationToken ct) =>
        AdvanceToAsync(target, maxSteps: null, maxCommits: null, ct);

    /// <summary>仅在起始版本未变时登记一次单步。适用于依据已提交查询选择推进上界的受信应用。</summary>
    /// <param name="target">本次绝对推进上界。</param>
    /// <param name="expectedRevision">调用者所依据的已发布版本。</param>
    /// <param name="ct">取消等待安全点或尚未认领的推进。</param>
    /// <returns>版本变化时返回空且未登记请求，其他情况返回原单步的有限回执。</returns>
    /// <remarks>在切片门内比较并登记。之后若有新的接纳提交，会先用掉唯一提交名额，不能再跨过时间边界。</remarks>
    /// <exception cref="InvalidOperationException">在回调内重入，或已有活跃推进请求。</exception>
    /// <exception cref="ArgumentOutOfRangeException">版本一致但目标早于当前时刻。</exception>
    /// <exception cref="OperationCanceledException">等待被取消，已认领工作仍可提交。</exception>
    public Task<AdvanceReceipt?> TryAdvanceOneAsync(LogicalInstant target, Revision expectedRevision,
        CancellationToken ct = default)
    {
        _lease.EnsureOutsideCallback();
        return RegisterAtRevisionAsync(target, expectedRevision, ct);
    }

    private async Task<AdvanceReceipt?> RegisterAtRevisionAsync(LogicalInstant target, Revision expected, CancellationToken ct)
    {
        Task<AdvanceReceipt> pending;
        await _sliceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 同一安全点排除“检查之后、请求登记之前”完成的旧单步。关闭和故障仍由普通入口分类。
            if (!IsHostOrRuntimeClosed() && _lease.Status == RuntimeStatus.Running && _lease.Revision != expected)
                return null;
            pending = AdvanceToAsync(target, maxSteps: 1, maxCommits: 1, ct: ct);
        }
        finally { _sliceGate.Release(); }
        // 真正执行必须重新取得切片门。不能持门等待请求完成。
        return await pending.ConfigureAwait(false);
    }

    /// <summary>
    /// 在调用线程上确定性地执行单个宿主调度切片（先有界排空外部请求，再步进并在每步后检测新输入），
    /// 主要用于 <c>autoDrive: false</c> 模式下的确定性时序验证。
    /// </summary>
    /// <remarks>宿主异常触发统一关闭并原样抛给调用方。等待 <see cref="CloseAsync"/> 可确认资源回收结果。</remarks>
    /// <returns>若本切片实际处理了任何外部接纳、步进或结算则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool PumpOnce()
    {
        // 切片可同步执行用户代码，若先等待同一个门再让内核检查重入，会形成自等待。
        _lease.EnsureOutsideCallback();
        _sliceGate.Wait();
        try
        {
            return RunAndReleaseSlice();
        }
        catch
        {
            // 手动调用者仍观察原异常。先释放切片门，关闭才能进入同一个安全点。
            _ = BeginClose();
            throw;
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
    /// <remarks>
    /// 关闭等待已认领单步结束。宿主故障不抹掉已知回执，结果未知的任务按原始异常失败，不应据此自动重试。
    /// </remarks>
    /// <returns>始终返回同一个任务，资源回收结束后报告原始故障或包含独立清理错误的聚合异常。</returns>
    /// <exception cref="InvalidOperationException">在内核回调中重入关闭，即使已有关闭任务也会拒绝。</exception>
    public Task CloseAsync()
    {
        _lease.EnsureOutsideCallback();
        return BeginClose();
    }

    private Task BeginClose()
    {
        TaskCompletionSource closeTcsToRun;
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

    /// <summary>同步等待同一关闭任务，重复调用仍传播该任务的失败。</summary>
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

    // 先封闭接纳，切片释放后才启动回收。这样另一名 Pump 调用者不可能越过故障继续驱动。
    private void RecordFailure(Exception error)
    {
        lock (_queueSync)
        {
            _closing = true;
            _failures ??= [];
            if (!_failures.Any(seen => ReferenceEquals(seen, error))) _failures.Add(error);
        }
    }

    private void AttemptCleanup(Action cleanup)
    {
        try { cleanup(); }
        catch (Exception error) { RecordFailure(error); }
    }

    private async Task ExecuteCloseAsync(TaskCompletionSource closeTcs)
    {
        try
        {
            // 正常关闭先归还队列槽并交付 Closed，避免外部停止回调等待尚未接纳的请求。
            // 严重异常则只传递原始错误，不能从请求位置推断事务没有发生。
            DrainQueueForClose(deferOnFailure: true);
            SignalDriver();
            if (_driverTask is not null)
            {
                try { await _driverTask.ConfigureAwait(false); }
                catch (Exception error) { RecordFailure(error); }
            }

            // 手动切片不在后台任务中，也必须等它结束。租约关闭失败仍要结算剩余任务。
            await _sliceGate.WaitAsync().ConfigureAwait(false);
            try
            {
                // 外部 Close 可能恰好在故障切片交付已知回执时加入，未知结果需等该切片交还执行权。
                DrainQueueForClose(deferOnFailure: false);
                AttemptCleanup(() =>
                {
                    if (_lease.IsDisposed) return;
                    _lease.Close();
                    TestHook?.Invoke(HostTestPoint.AfterLeaseClose);
                });
                SettleRemainingUnderGate();
            }
            finally
            {
                _sliceGate.Release();
            }
        }
        catch (Exception error)
        {
            RecordFailure(error);
        }
        finally
        {
            AttemptCleanup(EndBlock);
            AttemptCleanup(_lease.Dispose);
        }

        // 此时后台驱动与手动切片均已退出，异常列表不再变化。单一故障直接交还同一个对象。
        if (_failures is null) closeTcs.TrySetResult();
        else closeTcs.TrySetException(_failures.Count == 1 ? _failures[0] : new AggregateException(_failures));
    }

    private void DrainQueueForClose(bool deferOnFailure)
    {
        var snap = deferOnFailure ? _lease.GetSnapshot() : null;
        while (true)
        {
            PendingIngressRequest request;
            CancellationTokenRegistration registration;
            Exception? failure;
            lock (_queueSync)
            {
                if (_ingressQueue.First is not { } node || (deferOnFailure && _failures is not null)) return;
                request = node.Value;
                _ingressQueue.RemoveFirst();
                request.Node = null;
                request.State = IngressRequestState.Closed;
                registration = request.DetachRegistrationLocked();
                failure = _failures?[0];
            }

            request.ClearPayload();
            if (failure is null) request.CompleteClosed(snap!.Now, snap.Revision);
            else request.Fail(failure);
            registration.Unregister();
        }
    }

    private void SettleRemainingUnderGate()
    {
        ActiveAdvanceRequest? advance;
        CancellationTokenRegistration registration;
        Exception? failure;
        lock (_queueSync)
        {
            _closed = true;
            advance = _activeAdvance;
            _activeAdvance = null;
            registration = advance?.DetachRegistrationLocked() ?? default;
            failure = _failures?[0];
        }

        // 关闭持有切片门且禁止新驱动，字典已由关闭执行者独占，遍历期间不持有队列锁。
        var now = _lease.Now;
        var revision = _lease.Revision;
        foreach (var waiter in _inFlightExecuteWaiters.Values)
        {
            if (failure is null)
                waiter.CompleteNonSettled(ExecuteStatus.Closed, now, revision,
                    "Runtime closed before admitted Execute work settled.");
            else waiter.Fail(failure);
        }
        _inFlightExecuteWaiters.Clear();

        if (advance is not null)
        {
            if (failure is null)
                advance.Complete(advance.BuildReceipt(ExecutionStopReason.Closed, now, revision,
                    "Runtime closed during AdvanceToAsync."));
            else advance.Fail(failure);
            registration.Unregister();
        }
    }

    private async Task DriverLoopAsync()
    {
        try
        {
            while (true)
            {
                await _driverSignal.WaitAsync().ConfigureAwait(false);
                while (true)
                {
                    Volatile.Write(ref _signalPending, 0);
                    if (!HasWorkOrClosing(out var isClosing)) break;
                    if (isClosing) return;

                    await _sliceGate.WaitAsync().ConfigureAwait(false);
                    RunAndReleaseSlice();
                }
            }
        }
        catch (Exception error)
        {
            // 关闭任务会等待本驱动，禁止反向等待。保留驱动异常供关闭执行者观察。
            RecordFailure(error);
            _ = BeginClose();
            throw;
        }
    }

    private bool RunAndReleaseSlice()
    {
        try { return RunSingleSliceUnderGate(); }
        catch (Exception error)
        {
            RecordFailure(error);
            throw;
        }
        finally { _sliceGate.Release(); }
    }

    // 切片门保证读取版本到认领之间没有其他驱动提交。阶段 A 在本批接纳前确定统计起点；
    // 阶段 B 每个单步各认领一次。与取消共用短锁，谁先摘槽谁完成；认领之后的取消只能阻止下一步。
    private ActiveAdvanceRequest? ClaimAdvanceUnderGate(
        ref bool didAnyWork,
        out bool hasWaiters,
        List<(PendingIngressRequest Request, CancellationTokenRegistration Registration)>? batch = null)
    {
        var now = _lease.Now;
        var revision = _lease.Revision;
        ActiveAdvanceRequest request;
        CancellationTokenRegistration registration;
        lock (_queueSync)
        {
            hasWaiters = !_closing && _inFlightExecuteWaiters.Count != 0;
            if (_closing) return null;

            // 认领批次与确定本批统计起点不可被关闭分隔，否则已认领的接纳提交会被遗漏。
            if (batch is not null)
            {
                while (batch.Count < _options.MaxIngressAdmissionsPerBatch && _ingressQueue.First is { } node)
                {
                    var ingress = node.Value;
                    batch.Add((ingress, ingress.DetachRegistrationLocked()));
                    _ingressQueue.RemoveFirst();
                    ingress.Node = null;
                    ingress.State = IngressRequestState.Claimed;
                }
            }

            if (_activeAdvance is null) return null;
            request = _activeAdvance;
            if (request.Target >= now)
            {
                request.EnsureInitialized(now, revision);
                return request;
            }

            // 比较与摘除同处一个临界区，当前对象身份不会改变。等于 Now 仍要处理到期工作。
            _activeAdvance = null;
            registration = request.DetachRegistrationLocked();
        }

        didAnyWork = true;
        request.Fail(ExpiredTarget(request.Target, now));
        registration.Unregister();
        return null;
    }

    private bool RunSingleSliceUnderGate()
    {
        var postSliceCompletions = new List<Completion>();
        var didAnyWork = false;
        var batch = new List<(PendingIngressRequest Request, CancellationTokenRegistration Registration)>(
            _options.MaxIngressAdmissionsPerBatch);
        // 前缀已移交给完成列表或在途字典。后缀仍由本切片负责，异常路径也不会丢失。
        int transferred = 0;
        Exception? failure = null;
        try
        {
            // 1. 阶段 A：短锁内有界认领，锁外解除取消注册并处理。迟到的回调看见 Claimed 后不再干预。
            var activeAdvance = ClaimAdvanceUnderGate(ref didAnyWork, out _, batch);
            foreach (var entry in batch) entry.Registration.Unregister();

            for (var i = 0; i < batch.Count; i++)
            {
                didAnyWork = true;
                batch[i].Request.ProcessAdmissionInSlice(this, ref activeAdvance, postSliceCompletions);
                transferred++;
                TestHook?.Invoke(HostTestPoint.AfterAdmission);
            }

            // 接纳本身也可能触发协议故障。唤醒受阻时钟，让其观察真实故障而非永久等候授额。
            if (Blocked is not null && _lease.Status != RuntimeStatus.Running) EndBlock();

            // 2. 阶段 B（有界步进 + 每步后立即检测 ingress）：
            //    在有活跃推进或待结算 Execute 时至少给予一次 Step 机会（防持续输入饿死推进）；
            //    每完成一步立即检查是否有新输入到达队列，一旦非空立即结束步进段转入下一安全点接纳（R31-F02）。
            var stepLimit = _options.MaxAdvanceStepsPerHostSlice;
            for (var stepIndex = 0; stepIndex < stepLimit; stepIndex++)
            {
                activeAdvance = ClaimAdvanceUnderGate(ref didAnyWork, out var hasInFlightWaiters);
                if (activeAdvance is null && !hasInFlightWaiters)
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

                    if (stepResult.SettledWorkId is WorkId settledId &&
                        _inFlightExecuteWaiters.TryGetValue(settledId, out var settled))
                    {
                        // 只有切片持有者会写等待表。先登记真实结算和异常出口，再移除原持有者。
                        postSliceCompletions.Add(new(() => settled.CompleteSettled(stepResult), settled.Fail));
                        lock (_queueSync) _inFlightExecuteWaiters.Remove(settledId);
                    }

                    if (stepResult.Receipt.Commit?.Outcome == TransactionOutcome.Committed)
                    {
                        // 只检查本次提交明确撤销的工作，无需扫描全表，也不从工作消失推断原因。
                        foreach (var id in stepResult.Receipt.Commit.CancelledWork)
                            CollectCancelledWaiter(id, stepResult.Receipt.Now, stepResult.Receipt.Revision, postSliceCompletions);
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
                    TestHook?.Invoke(HostTestPoint.AfterStep);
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

                    // 本切片独占写权，无须复制整表。若准备途中出错，原表仍持有未交付项，
                    // 已交付项的 TrySet 会拒绝关闭阶段的二次完成。短锁只同步驱动对 Count 的读取。
                    foreach (var waiter in _inFlightExecuteWaiters.Values)
                    {
                        // 只有真正发生故障的工作保留自身拒绝原因，后方等待者不得冒领其结果。
                        if (stepResult.SettledWorkId == waiter.WorkId && stepResult.WorkOutcome.HasValue)
                        {
                            postSliceCompletions.Add(new(() => waiter.CompleteSettled(stepResult), waiter.Fail));
                            continue;
                        }
                        postSliceCompletions.Add(new(() => waiter.CompleteNonSettled(
                            mappedExecuteStatus,
                            stepResult.Receipt.Now,
                            stepResult.Receipt.Revision,
                            stepResult.Receipt.Diagnostic,
                            stepResult.Receipt.Limit), waiter.Fail));
                    }
                    lock (_queueSync) _inFlightExecuteWaiters.Clear();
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

                TestHook?.Invoke(HostTestPoint.AfterStep);
                break;
            }
        }
        catch (Exception error)
        {
            failure = error;
            RecordFailure(error);
        }

        // 无论切片是否成功，先兑现已知结果。单项发布失败只结束该项，不阻断后续交付。
        foreach (var completion in postSliceCompletions)
        {
            try
            {
                TestHook?.Invoke(HostTestPoint.Deliver);
                completion.Publish();
            }
            catch (Exception error)
            {
                failure ??= error;
                RecordFailure(error);
                completion.Fail(error);
            }
        }

        if (failure is not null)
        {
            for (int i = transferred; i < batch.Count; i++)
            {
                batch[i].Request.ClearPayload();
                batch[i].Request.Fail(failure);
            }
            ExceptionDispatchInfo.Throw(failure);
        }
        return didAnyWork;
    }

    private void CompleteActiveAdvanceIfCommitBudgetExhausted(
        ref ActiveAdvanceRequest? activeAdvance,
        List<Completion> postSliceCompletions)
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
        List<Completion> postSliceCompletions)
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
        List<Completion> postSliceCompletions, BudgetLimit limit = BudgetLimit.None)
    {
        if (activeAdvance is null)
        {
            return;
        }

        int due = limit.HasFlag(BudgetLimit.SameInstant) ? _lease.DueCount() : 0;
        var targetRequest = activeAdvance;
        // 只有本切片能写提交列表。可能很长的数组复制放在短锁外，取消依旧能及时夺得完成权。
        var receipt = targetRequest.BuildReceipt(stopReason, now, revision, diagnostic)
            with { Limit = limit, RemainingDue = due };
        activeAdvance = null;
        CancellationTokenRegistration registration;
        lock (_queueSync)
        {
            if (!ReferenceEquals(_activeAdvance, targetRequest)) return;
            postSliceCompletions.Add(new(() => targetRequest.Complete(receipt), targetRequest.Fail));
            _activeAdvance = null;
            registration = targetRequest.DetachRegistrationLocked();
        }
        registration.Unregister();
    }

    private bool TryEnqueueRequest(
        PendingIngressRequest request,
        out bool rejectedForClosing,
        out bool rejectedForCapacity)
    {
        var runtimeClosed = _lease.Status == RuntimeStatus.Closed;
        lock (_queueSync)
        {
            if (_closing || _closed || runtimeClosed)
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
        CancellationTokenRegistration registration = default;
        var shouldCompleteCancelled = false;

        lock (_queueSync)
        {
            if (_failures is null && request.State == IngressRequestState.Queued && request.Node is not null)
            {
                request.State = IngressRequestState.Cancelled;
                _ingressQueue.Remove(request.Node);
                request.Node = null;
                request.ClearPayload();
                registration = request.DetachRegistrationLocked();
                shouldCompleteCancelled = true;
            }
        }

        if (shouldCompleteCancelled) request.CompleteCancelled();
        registration.Unregister();
    }

    private void CancelActiveAdvance(ActiveAdvanceRequest request)
    {
        CancellationTokenRegistration registration = default;
        var shouldCancel = false;

        lock (_queueSync)
        {
            if (_failures is null && ReferenceEquals(_activeAdvance, request))
            {
                _activeAdvance = null;
                registration = request.DetachRegistrationLocked();
                shouldCancel = true;
            }
        }

        if (shouldCancel) request.Cancel();
        registration.Unregister();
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

    // 主动取消与事务内撤销共用一次所有权移交。只在切片门内调用，先登记交付，再摘除等待者。
    private void CollectCancelledWaiter(WorkId id, LogicalInstant now, Revision revision, List<Completion> completions)
    {
        if (!_inFlightExecuteWaiters.TryGetValue(id, out var waiter)) return;
        completions.Add(new(() => waiter.CompleteNonSettled(ExecuteStatus.Cancelled, now, revision,
            "Admitted Execute work item was cancelled before execution."), waiter.Fail));
        lock (_queueSync) _inFlightExecuteWaiters.Remove(id);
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
