// ============================================================================
// 模块分层：K1 - Runtime.Execution（Avls.Kernel.Runtime.Execution）
// 文件职责：实现单逻辑驱动者内核运行时 KernelRuntime，强制并发/重入防线、严格前置
//           优先级（驱动防线 > Closed > Faulted > target>=Now）、原子根发布、预算保持与故障恢复。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Scheduling;

namespace Avls.Kernel.Runtime.Execution;

/// <summary>
/// AVLS Kernel R3 的核心单逻辑驱动者运行实例，持有唯一逻辑时间、提交根、预算与生命周期状态。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="KernelRuntime"/> 强制单一逻辑驱动者模型：禁止多线程同时驱动或从活跃事务/演化/预测/约束
/// 回调内部重入驱动入口（违者立即抛出 <see cref="InvalidOperationException"/> 而不破坏提交根）。
/// </para>
/// <para>
/// 外部只读观察者可通过 <see cref="GetSnapshot"/>、<see cref="GetPendingWorkSnapshot"/> 与
/// <see cref="ReadCommitHistory"/> 在任意线程无锁并发读取已提交数据（包括处于 <see cref="RuntimeStatus.Faulted"/> 或
/// <see cref="RuntimeStatus.Closed"/> 状态时）。
/// </para>
/// </remarks>
public sealed class KernelRuntime : IWorkSerialIssuer, IDisposable
{
    private readonly KernelRuntimeOptions _options;
    private readonly RuntimeScopeToken _scope;
    private readonly TransactionRegistry _transactionRegistry;
    private readonly CommitHistoryBuffer _commitHistory;
    private readonly StepExecutor _stepExecutor;
    private CommitRoot _currentRoot;
    private long _nextWorkSerial;
    private long _grantedExtraSameInstantWork;
    private int _driverActive;
    private int _status = (int)RuntimeStatus.Running;
    private string? _lastFaultDiagnostic;

    internal KernelRuntime(
        KernelRuntimeOptions options,
        RuntimeScopeToken scope,
        TransactionRegistry transactionRegistry,
        IReadOnlyList<RegisteredPredictor> predictors,
        IReadOnlyList<RegisteredEvolver> evolvers,
        IReadOnlyList<RegisteredBoundaryCoordinator> boundaryCoordinators,
        IReadOnlyList<FinalConstraintEntry> constraints,
        CommitRoot initialRoot)
    {
        _options = options;
        _scope = scope;
        _transactionRegistry = transactionRegistry;
        _currentRoot = initialRoot;
        _commitHistory = new CommitHistoryBuffer(options.CommitHistoryCapacity);

        var planner = new BoundaryPlanner(scope, transactionRegistry, predictors);
        _stepExecutor = new StepExecutor(
            options,
            this,
            transactionRegistry,
            planner,
            evolvers,
            boundaryCoordinators,
            constraints);
    }

    /// <summary>
    /// 获取当前运行实例的配置项快照。
    /// </summary>
    public KernelRuntimeOptions Options => _options;

    /// <summary>
    /// 获取当前运行实例的诊断标识。
    /// </summary>
    public RuntimeId Id => _options.RuntimeId;

    /// <summary>
    /// 获取当前已提交权威根的唯一逻辑模拟时刻 <c>Now</c>（线程安全无锁读取）。
    /// </summary>
    public LogicalInstant Now => Volatile.Read(ref _currentRoot).Now;

    /// <summary>
    /// 获取当前已提交权威根的单调版本号（线程安全无锁读取）。
    /// </summary>
    public Revision Revision => Volatile.Read(ref _currentRoot).Revision;

    /// <summary>
    /// 获取当前运行实例所处的生命周期状态（线程安全无锁读取）。
    /// </summary>
    public RuntimeStatus Status => (RuntimeStatus)Volatile.Read(ref _status);

    internal RuntimeScopeToken Scope => _scope;

    internal TransactionRegistry TransactionRegistry => _transactionRegistry;

    /// <summary>
    /// 获取当前最新已提交根的不可变只读快照；支持并发读取，且在故障或关闭后仍可用。
    /// </summary>
    /// <returns>冻结的不可变 <see cref="StateSnapshot"/>。</returns>
    public StateSnapshot GetSnapshot() => Volatile.Read(ref _currentRoot).CreateSnapshot();

    /// <summary>
    /// 导出当前待处理工作表按确定性执行顺序排列的只读摘要列表。
    /// </summary>
    /// <returns>待处理工作摘要集合。</returns>
    public IReadOnlyList<PendingWorkDescriptor> GetPendingWorkSnapshot() =>
        Volatile.Read(ref _currentRoot).PendingWork.SnapshotDescriptors();

    /// <summary>
    /// 从有界循环提交历史缓冲区读取指定起始版本号之后的提交记录，并报告是否存在覆盖缺口。
    /// </summary>
    /// <param name="fromRevisionInclusive">请求读取的起始提交版本号（包含）。</param>
    /// <returns>包含可用提交列表及缺口标记的 <see cref="CommitHistoryPage"/>。</returns>
    public CommitHistoryPage ReadCommitHistory(Revision fromRevisionInclusive) =>
        _commitHistory.ReadFrom(fromRevisionInclusive);

    /// <summary>
    /// 将一项新事务接纳至当前待处理安排表并在指定逻辑时刻独立执行。本方法本身不推进逻辑时间。
    /// </summary>
    /// <typeparam name="TArgs">事务输入参数类型。</typeparam>
    /// <typeparam name="TResult">事务返回值类型。</typeparam>
    /// <param name="handle">已注册且具备 <see cref="TransactionPermissions.Schedulable"/> 权限的事务句柄。</param>
    /// <param name="args">事务输入参数载荷，将在接纳前立即冻结隔离。</param>
    /// <param name="dueAt">预定执行逻辑时刻，必须大于或等于当前 <see cref="Now"/>。</param>
    /// <param name="rejectionPolicyOverride">可选的显式业务拒绝策略覆盖。</param>
    /// <returns>接纳尝试回执，成功时携带永不复用的 <see cref="WorkId"/> 与接纳提交记录。</returns>
    /// <exception cref="InvalidOperationException">当发生并发驱动或回调重入时抛出。</exception>
    public AdmissionReceipt Schedule<TArgs, TResult>(
        TransactionHandle<TArgs, TResult> handle,
        TArgs args,
        LogicalInstant dueAt,
        RejectionPolicy? rejectionPolicyOverride = null)
    {
        EnterDriverGuard();
        try
        {
            return AdmitScheduleInternal(handle, args, dueAt, rejectionPolicyOverride);
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    /// <summary>
    /// 在当前安全时刻接纳一项立即执行事务并有界运行至其结算完成（本方法不推进正时间，且不越过先前已到期的同刻 FIFO 工作）。
    /// </summary>
    /// <typeparam name="TArgs">事务输入参数类型。</typeparam>
    /// <typeparam name="TResult">事务返回值类型。</typeparam>
    /// <param name="handle">已注册且具备 <see cref="TransactionPermissions.ExternalExecutable"/> 权限的事务句柄。</param>
    /// <param name="args">事务输入参数载荷，将在接纳前立即冻结隔离。</param>
    /// <returns>包含接纳版本、结算版本及隔离返回值的强类型 <see cref="ExecuteReceipt{TResult}"/>。</returns>
    /// <exception cref="InvalidOperationException">当发生并发驱动或回调重入时抛出。</exception>
    public ExecuteReceipt<TResult> Execute<TArgs, TResult>(
        TransactionHandle<TArgs, TResult> handle,
        TArgs args)
    {
        EnterDriverGuard();
        try
        {
            var root = Volatile.Read(ref _currentRoot);
            var status = (RuntimeStatus)Volatile.Read(ref _status);
            if (status == RuntimeStatus.Closed)
            {
                return new ExecuteReceipt<TResult>(
                    ExecuteStatus.Closed,
                    WorkId: null,
                    root.Now,
                    root.Revision,
                    root.Revision,
                    HasResult: false,
                    Result: default,
                    Rejection: null,
                    Diagnostic: "Runtime is closed.");
            }

            if (status == RuntimeStatus.Faulted)
            {
                return new ExecuteReceipt<TResult>(
                    ExecuteStatus.Faulted,
                    WorkId: null,
                    root.Now,
                    root.Revision,
                    root.Revision,
                    HasResult: false,
                    Result: default,
                    Rejection: null,
                    Diagnostic: _lastFaultDiagnostic ?? "Runtime is faulted.");
            }

            // 1. 先校验句柄权限与隔离冻结入参，并以独立 Admission 提交写入当前时刻 FIFO 队尾。
            if (!_transactionRegistry.TryValidateAndFreezeArgs(
                    handle,
                    args,
                    TransactionPermissions.ExternalExecutable,
                    out var token,
                    out var frozenArgs,
                    out var validationError,
                    out _))
            {
                return new ExecuteReceipt<TResult>(
                    ExecuteStatus.Rejected,
                    WorkId: null,
                    root.Now,
                    root.Revision,
                    root.Revision,
                    HasResult: false,
                    Result: default,
                    Rejection: null,
                    Diagnostic: validationError);
            }

            var admission = AdmitWorkWithFrozenArgs(
                token,
                frozenArgs,
                root.Now,
                rejectionPolicyOverride: null,
                isImmediateExecute: true);

            if (admission.Status != AdmissionStatus.Accepted || admission.WorkId is null)
            {
                var execStatus = admission.Status switch
                {
                    AdmissionStatus.BudgetExhausted => ExecuteStatus.BudgetExhausted,
                    AdmissionStatus.Faulted => ExecuteStatus.Faulted,
                    AdmissionStatus.Closed => ExecuteStatus.Closed,
                    _ => ExecuteStatus.Rejected
                };

                return new ExecuteReceipt<TResult>(
                    execStatus,
                    WorkId: null,
                    admission.Now,
                    admission.Revision,
                    admission.Revision,
                    HasResult: false,
                    Result: default,
                    Rejection: null,
                    Diagnostic: admission.Diagnostic);
            }

            var workId = admission.WorkId.Value;
            var admissionRevision = admission.Revision;
            var instantTarget = admission.Now;

            // 2. 在当前 Now 时刻有界步进直至该工作项结算（或因前序工作/预算/故障/取消提前停止）；
            //    绝不抢占或跳过排在该工作之前的同刻 FIFO 待处理项，也不推进正逻辑时间。
            var steps = 0;
            while (steps < _options.MaxStepsPerAdvance)
            {
                var detail = StepWithoutDriverGuard(instantTarget);
                steps++;

                if (detail.SettledWorkId == workId)
                {
                    return BuildSettledExecuteReceipt<TResult>(
                        workId,
                        admissionRevision,
                        detail);
                }

                if (detail.Receipt.StopReason == ExecutionStopReason.Faulted)
                {
                    return new ExecuteReceipt<TResult>(
                        ExecuteStatus.Faulted,
                        workId,
                        detail.Receipt.Now,
                        admissionRevision,
                        detail.Receipt.Revision,
                        HasResult: false,
                        Result: default,
                        Rejection: detail.Rejection,
                        Diagnostic: detail.Receipt.Diagnostic);
                }

                if (detail.Receipt.StopReason != ExecutionStopReason.StepExecuted)
                {
                    var stopStatus = detail.Receipt.StopReason == ExecutionStopReason.Closed
                        ? ExecuteStatus.Closed
                        : ExecuteStatus.BudgetExhausted;

                    return new ExecuteReceipt<TResult>(
                        stopStatus,
                        workId,
                        detail.Receipt.Now,
                        admissionRevision,
                        detail.Receipt.Revision,
                        HasResult: false,
                        Result: default,
                        Rejection: null,
                        Diagnostic: detail.Receipt.Diagnostic);
                }

                // 若前序同刻工作合法取消了本 Execute 实例，立即返回 Cancelled 而不是误判仍待结算。
                if (!Volatile.Read(ref _currentRoot).PendingWork.TryGet(workId, out _))
                {
                    return new ExecuteReceipt<TResult>(
                        ExecuteStatus.Cancelled,
                        workId,
                        detail.Receipt.Now,
                        admissionRevision,
                        detail.Receipt.Revision,
                        HasResult: false,
                        Result: default,
                        Rejection: null,
                        Diagnostic: $"WorkId '{workId}' was cancelled by an earlier due work item before execution.");
                }
            }

            var current = Volatile.Read(ref _currentRoot);
            return new ExecuteReceipt<TResult>(
                ExecuteStatus.BudgetExhausted,
                workId,
                current.Now,
                admissionRevision,
                current.Revision,
                HasResult: false,
                Result: default,
                Rejection: null,
                Diagnostic: $"Execute exceeded MaxStepsPerAdvance ({_options.MaxStepsPerAdvance}) while draining preceding due work at {instantTarget}.");
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    /// <summary>
    /// 尝试取消尚未执行的待处理工作项并原子提交移除结果；不影响静态事务定义。
    /// </summary>
    /// <param name="workId">目标待处理工作身份。</param>
    /// <param name="authority">可选的取消授权所有者；为 <see langword="null"/> 时代表外部驱动者/操作员取消。</param>
    /// <returns>取消结果回执。</returns>
    /// <exception cref="InvalidOperationException">当发生并发驱动或回调重入时抛出。</exception>
    public CancelReceipt Cancel(WorkId workId, OwnerId? authority = null)
    {
        EnterDriverGuard();
        try
        {
            return AdmitCancelWithoutDriverGuard(workId, authority);
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    /// <summary>
    /// 执行至多一次原子根提交：优先处理当前到期工作（FIFO），否则推进至下一个必要时间边界。
    /// </summary>
    /// <param name="target">推进目标上限时刻（不得早于当前 <see cref="Now"/>）。</param>
    /// <returns>单步执行回执。</returns>
    /// <exception cref="InvalidOperationException">当发生并发驱动或回调重入时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// 当运行时处于 <see cref="RuntimeStatus.Running"/> 且 <paramref name="target"/> 早于当前 <see cref="Now"/> 时抛出（不修改提交根或运行状态）。
    /// </exception>
    public StepReceipt Step(LogicalInstant target)
    {
        EnterDriverGuard();
        try
        {
            return StepWithoutDriverGuard(target).Receipt;
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    /// <summary>
    /// 在有界步数上限内循环推进逻辑时间直至抵达 <paramref name="target"/> 且无到期工作、故障或预算耗尽。
    /// </summary>
    /// <param name="target">推进目标上限时刻（不得早于当前 <see cref="Now"/>）。</param>
    /// <param name="maxSteps">可选的最大步数覆盖（必须大于 0；为 <see langword="null"/> 时使用配置默认值）。</param>
    /// <returns>包含连续提交序列与最终停止原因的 <see cref="AdvanceReceipt"/>。</returns>
    /// <exception cref="InvalidOperationException">当发生并发驱动或回调重入时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// 当 <paramref name="maxSteps"/> 非正或运行时处于 <see cref="RuntimeStatus.Running"/> 且 <paramref name="target"/> 早于当前 <see cref="Now"/> 时抛出。
    /// </exception>
    public AdvanceReceipt AdvanceTo(LogicalInstant target, int? maxSteps = null)
    {
        if (maxSteps.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSteps.Value);
        }

        EnterDriverGuard();
        try
        {
            var startRoot = Volatile.Read(ref _currentRoot);
            var status = (RuntimeStatus)Volatile.Read(ref _status);

            // 严格遵守前置检查顺序：驱动防线 -> Closed -> Faulted -> target >= Now。
            if (status == RuntimeStatus.Closed)
            {
                return new AdvanceReceipt(
                    ExecutionStopReason.Closed,
                    startRoot.Now,
                    startRoot.Now,
                    startRoot.Revision,
                    startRoot.Revision,
                    StepsExecuted: 0,
                    Array.Empty<CommitRecord>(),
                    Diagnostic: "Runtime is closed.");
            }

            if (status == RuntimeStatus.Faulted)
            {
                return new AdvanceReceipt(
                    ExecutionStopReason.Faulted,
                    startRoot.Now,
                    startRoot.Now,
                    startRoot.Revision,
                    startRoot.Revision,
                    StepsExecuted: 0,
                    Array.Empty<CommitRecord>(),
                    Diagnostic: _lastFaultDiagnostic ?? "Runtime is faulted.");
            }

            if (target < startRoot.Now)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(target),
                    target,
                    $"AdvanceTo target ({target}) cannot be earlier than current Now ({startRoot.Now}).");
            }

            var stepBudget = maxSteps ?? _options.MaxStepsPerAdvance;
            var commits = new List<CommitRecord>();
            var stepsExecuted = 0;

            while (stepsExecuted < stepBudget)
            {
                var detail = StepWithoutDriverGuard(target);
                var receipt = detail.Receipt;

                if (receipt.Commit is not null)
                {
                    commits.Add(receipt.Commit);
                }

                if (receipt.StopReason != ExecutionStopReason.StepExecuted)
                {
                    var endRoot = Volatile.Read(ref _currentRoot);
                    return new AdvanceReceipt(
                        receipt.StopReason,
                        startRoot.Now,
                        endRoot.Now,
                        startRoot.Revision,
                        endRoot.Revision,
                        stepsExecuted,
                        commits,
                        receipt.Diagnostic);
                }

                stepsExecuted++;
            }

            // 若正好用尽最后一步预算后已达目标时刻且再无到期工作，应如实报告 Completed；否则报告 BudgetExhausted。
            var finalRoot = Volatile.Read(ref _currentRoot);
            var isCompleted = finalRoot.Now == target && !finalRoot.PendingWork.TryPeekEarliestDue(finalRoot.Now, out _);

            return new AdvanceReceipt(
                isCompleted ? ExecutionStopReason.Completed : ExecutionStopReason.BudgetExhausted,
                startRoot.Now,
                finalRoot.Now,
                startRoot.Revision,
                finalRoot.Revision,
                stepsExecuted,
                commits,
                isCompleted
                    ? null
                    : $"AdvanceTo reached maxSteps budget ({stepBudget}) before completing target {target}.");
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    /// <summary>
    /// 显式授予额外的同刻连续工作执行额度，供操作员在确认非死循环后放行剩余同刻工作。
    /// </summary>
    /// <param name="additionalAllowance">要追加的同刻工作额度（必须严格大于 0）。</param>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="additionalAllowance"/> 小于或等于 0 时抛出。</exception>
    /// <exception cref="InvalidOperationException">当发生并发驱动、回调重入或运行时已关闭时抛出。</exception>
    /// <exception cref="OverflowException">当累计额度溢出 <see cref="long.MaxValue"/> 时抛出。</exception>
    public void GrantExtraSameInstantWork(int additionalAllowance)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(additionalAllowance);

        EnterDriverGuard();
        try
        {
            if ((RuntimeStatus)Volatile.Read(ref _status) == RuntimeStatus.Closed)
            {
                throw new InvalidOperationException("Cannot grant extra same-instant work allowance on a closed runtime.");
            }

            _grantedExtraSameInstantWork = checked(_grantedExtraSameInstantWork + additionalAllowance);
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    /// <summary>
    /// 尝试将运行实例从 <see cref="RuntimeStatus.Faulted"/> 恢复为 <see cref="RuntimeStatus.Running"/>。
    /// 若运行实例未处于故障状态或已处于 <see cref="RuntimeStatus.Closed"/>，返回 <see langword="false"/>（绝不复活已关闭实例）。
    /// </summary>
    /// <param name="diagnostic">恢复成功时输出原故障诊断文本；未处于故障状态时为 <see langword="null"/>。</param>
    /// <returns>若成功清除故障标志则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    /// <exception cref="InvalidOperationException">当发生并发驱动或回调重入时抛出。</exception>
    public bool TryClearFault(out string? diagnostic)
    {
        EnterDriverGuard();
        try
        {
            if ((RuntimeStatus)Volatile.Read(ref _status) != RuntimeStatus.Faulted)
            {
                diagnostic = null;
                return false;
            }

            diagnostic = _lastFaultDiagnostic;
            _lastFaultDiagnostic = null;
            Volatile.Write(ref _status, (int)RuntimeStatus.Running);
            return true;
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    /// <summary>
    /// 不可逆地关闭当前运行实例；幂等安全，关闭后仅允许只读快照与历史查询。
    /// </summary>
    /// <exception cref="InvalidOperationException">当发生并发驱动或回调重入时抛出。</exception>
    public void Close()
    {
        EnterDriverGuard();
        try
        {
            Volatile.Write(ref _status, (int)RuntimeStatus.Closed);
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    /// <summary>
    /// 释放运行实例资源并关闭运行时。
    /// </summary>
    public void Dispose()
    {
        Close();
    }

    /// <inheritdoc/>
    WorkId IWorkSerialIssuer.AllocateWorkId()
    {
        if (_nextWorkSerial == long.MaxValue)
        {
            throw new OverflowException("WorkId issuance serial overflowed Int64.MaxValue.");
        }

        _nextWorkSerial = checked(_nextWorkSerial + 1);
        return new WorkId(_scope, _nextWorkSerial);
    }

    internal bool TryEnterDriver() => Interlocked.CompareExchange(ref _driverActive, 1, 0) == 0;

    internal void ExitDriver() => Volatile.Write(ref _driverActive, 0);

    internal AdmissionReceipt AdmitExecuteWithFrozenArgs(TransactionToken token, object? frozenArgs)
    {
        var current = Volatile.Read(ref _currentRoot);
        return AdmitWorkWithFrozenArgs(
            token,
            frozenArgs,
            current.Now,
            rejectionPolicyOverride: null,
            isImmediateExecute: true);
    }

    internal AdmissionReceipt AdmitScheduleWithFrozenArgs(
        TransactionToken token,
        object? frozenArgs,
        LogicalInstant dueAt,
        RejectionPolicy? rejectionPolicyOverride)
    {
        return AdmitWorkWithFrozenArgs(
            token,
            frozenArgs,
            dueAt,
            rejectionPolicyOverride,
            isImmediateExecute: false);
    }

    internal CancelReceipt AdmitCancelWithoutDriverGuard(WorkId workId, OwnerId? authority)
    {
        var root = Volatile.Read(ref _currentRoot);
        var status = (RuntimeStatus)Volatile.Read(ref _status);

        if (status == RuntimeStatus.Closed)
        {
            return new CancelReceipt(CancelStatus.Closed, workId, root.Now, root.Revision, null, "Runtime is closed.");
        }

        if (status == RuntimeStatus.Faulted)
        {
            return new CancelReceipt(
                CancelStatus.Faulted,
                workId,
                root.Now,
                root.Revision,
                null,
                _lastFaultDiagnostic ?? "Runtime is faulted.");
        }

        if (!workId.IsValid || !ReferenceEquals(workId.Scope, _scope))
        {
            return new CancelReceipt(
                CancelStatus.Invalid,
                workId,
                root.Now,
                root.Revision,
                null,
                "WorkId is uninitialized or belongs to a different runtime instance.");
        }

        if (authority.HasValue && (!authority.Value.IsValid || !ReferenceEquals(authority.Value.Scope, _scope)))
        {
            return new CancelReceipt(
                CancelStatus.Invalid,
                workId,
                root.Now,
                root.Revision,
                null,
                "Cancel authority OwnerId is uninitialized or belongs to a different runtime instance.");
        }

        if (!root.PendingWork.TryGet(workId, out var entry) || entry is null)
        {
            return new CancelReceipt(CancelStatus.NotFound, workId, root.Now, root.Revision, null, null);
        }

        if (authority.HasValue)
        {
            var auth = authority.Value;
            var isIssuerOwner = entry.Issuer.Kind == WorkIssuerKind.Owner && entry.Issuer.Owner.Equals(auth);
            var isTargetOwner = entry.Transaction.Owner.Equals(auth);
            if (!isIssuerOwner && !isTargetOwner)
            {
                return new CancelReceipt(
                    CancelStatus.Unauthorized,
                    workId,
                    root.Now,
                    root.Revision,
                    null,
                    $"Owner '{auth}' is not authorized to cancel WorkId '{workId}'.");
            }
        }

        if (root.Revision.Value == long.MaxValue)
        {
            const string overflowMsg = "Revision overflowed Int64.MaxValue during Cancel.";
            EnterFaultedState(overflowMsg);
            return new CancelReceipt(CancelStatus.Faulted, workId, root.Now, root.Revision, null, overflowMsg);
        }

        if (!root.PendingWork.TryRemove(workId, out _, out var updatedPending))
        {
            return new CancelReceipt(CancelStatus.NotFound, workId, root.Now, root.Revision, null, null);
        }

        var nextRevision = new Revision(checked(root.Revision.Value + 1));
        var record = new CommitRecord(
            nextRevision,
            root.Now,
            CommitSource.Cancel,
            workId,
            entry.Transaction,
            TransactionOutcome.Committed,
            Rejection: null,
            Diagnostic: null);

        var nextRoot = new CommitRoot(
            _scope,
            root.Now,
            nextRevision,
            root.State,
            updatedPending,
            root.OrderSequence,
            root.SameInstantWorkCount,
            record);

        PublishCommittedRoot(nextRoot, record);
        return new CancelReceipt(CancelStatus.Cancelled, workId, nextRoot.Now, nextRoot.Revision, record, null);
    }

    internal StepExecutionDetail StepWithoutDriverGuard(LogicalInstant target)
    {
        var currentRoot = Volatile.Read(ref _currentRoot);
        var status = (RuntimeStatus)Volatile.Read(ref _status);

        // 1. 严格前置优先级：先拦截 Closed 与 Faulted（甚至优先于 target < Now 校验），
        //    再检查 target >= Now（先于一切状态变动抛出 ArgumentOutOfRangeException）。
        if (status == RuntimeStatus.Closed)
        {
            var closedReceipt = new StepReceipt(
                ExecutionStopReason.Closed,
                currentRoot.Now,
                currentRoot.Revision,
                Commit: null,
                Diagnostic: "Runtime is closed.");
            return new StepExecutionDetail(closedReceipt, null, null, null, false, null);
        }

        if (status == RuntimeStatus.Faulted)
        {
            var faultReceipt = new StepReceipt(
                ExecutionStopReason.Faulted,
                currentRoot.Now,
                currentRoot.Revision,
                Commit: null,
                Diagnostic: _lastFaultDiagnostic ?? "Runtime is faulted.");
            return new StepExecutionDetail(faultReceipt, null, null, null, false, null);
        }

        if (target < currentRoot.Now)
        {
            throw new ArgumentOutOfRangeException(
                nameof(target),
                target,
                $"Step target ({target}) cannot be earlier than current Now ({currentRoot.Now}).");
        }

        // 2. 委托 StepExecutor 执行六阶段单步推进并接收新根或故障裁决。
        var outcome = _stepExecutor.ExecuteStep(currentRoot, target, _grantedExtraSameInstantWork);

        if (outcome.EnteredFault)
        {
            EnterFaultedState(outcome.Detail.Receipt.Diagnostic ?? "Runtime execution faulted.");
            return outcome.Detail;
        }

        if (outcome.RootChanged)
        {
            // 若本次步进是正时间边界提交（逻辑时刻前进），清空先前授予的临时同刻额外额度。
            if (outcome.NextRoot.Now > currentRoot.Now)
            {
                _grantedExtraSameInstantWork = 0;
            }

            PublishCommittedRoot(outcome.NextRoot, outcome.Detail.Receipt.Commit);
        }

        return outcome.Detail;
    }

    internal static ExecuteReceipt<TResult> BuildSettledExecuteReceipt<TResult>(
        WorkId workId,
        Revision admissionRevision,
        StepExecutionDetail detail)
    {
        if (detail.WorkOutcome == TransactionOutcome.Committed)
        {
            return new ExecuteReceipt<TResult>(
                ExecuteStatus.Committed,
                workId,
                detail.Receipt.Now,
                admissionRevision,
                detail.Receipt.Revision,
                HasResult: detail.HasIsolatedResult,
                Result: detail.HasIsolatedResult ? (TResult?)detail.IsolatedResult : default,
                Rejection: null,
                Diagnostic: null);
        }

        if (detail.WorkOutcome == TransactionOutcome.Rejected)
        {
            return new ExecuteReceipt<TResult>(
                ExecuteStatus.Rejected,
                workId,
                detail.Receipt.Now,
                admissionRevision,
                detail.Receipt.Revision,
                HasResult: false,
                Result: default,
                Rejection: detail.Rejection,
                Diagnostic: detail.Receipt.Diagnostic);
        }

        return new ExecuteReceipt<TResult>(
            ExecuteStatus.Faulted,
            workId,
            detail.Receipt.Now,
            admissionRevision,
            detail.Receipt.Revision,
            HasResult: false,
            Result: default,
            Rejection: detail.Rejection,
            Diagnostic: detail.Receipt.Diagnostic);
    }

    private AdmissionReceipt AdmitScheduleInternal<TArgs, TResult>(
        TransactionHandle<TArgs, TResult> handle,
        TArgs args,
        LogicalInstant dueAt,
        RejectionPolicy? rejectionPolicyOverride)
    {
        var root = Volatile.Read(ref _currentRoot);
        var status = (RuntimeStatus)Volatile.Read(ref _status);

        if (status == RuntimeStatus.Closed)
        {
            return new AdmissionReceipt(AdmissionStatus.Closed, null, root.Now, root.Revision, null, "Runtime is closed.");
        }

        if (status == RuntimeStatus.Faulted)
        {
            return new AdmissionReceipt(
                AdmissionStatus.Faulted,
                null,
                root.Now,
                root.Revision,
                null,
                _lastFaultDiagnostic ?? "Runtime is faulted.");
        }

        if (!_transactionRegistry.TryValidateAndFreezeArgs(
                handle,
                args,
                TransactionPermissions.Schedulable,
                out var token,
                out var frozenArgs,
                out var error,
                out _))
        {
            return new AdmissionReceipt(AdmissionStatus.Rejected, null, root.Now, root.Revision, null, error);
        }

        return AdmitWorkWithFrozenArgs(
            token,
            frozenArgs,
            dueAt,
            rejectionPolicyOverride,
            isImmediateExecute: false);
    }

    private AdmissionReceipt AdmitWorkWithFrozenArgs(
        TransactionToken token,
        object? frozenArgs,
        LogicalInstant dueAt,
        RejectionPolicy? rejectionPolicyOverride,
        bool isImmediateExecute)
    {
        var root = Volatile.Read(ref _currentRoot);
        var status = (RuntimeStatus)Volatile.Read(ref _status);

        if (status == RuntimeStatus.Closed)
        {
            return new AdmissionReceipt(AdmissionStatus.Closed, null, root.Now, root.Revision, null, "Runtime is closed.");
        }

        if (status == RuntimeStatus.Faulted)
        {
            return new AdmissionReceipt(
                AdmissionStatus.Faulted,
                null,
                root.Now,
                root.Revision,
                null,
                _lastFaultDiagnostic ?? "Runtime is faulted.");
        }

        // 1. 校验到期时间单调性、队列容量与所有整型序号上限；在接纳前拒绝不会污染当前根。
        if (dueAt < root.Now)
        {
            return new AdmissionReceipt(
                AdmissionStatus.Rejected,
                null,
                root.Now,
                root.Revision,
                null,
                $"Scheduled dueAt ({dueAt}) cannot be earlier than current Now ({root.Now}).");
        }

        if (root.PendingWork.Count >= _options.MaxPendingWork)
        {
            return new AdmissionReceipt(
                AdmissionStatus.BudgetExhausted,
                null,
                root.Now,
                root.Revision,
                null,
                $"Pending work count reached MaxPendingWork ({_options.MaxPendingWork}).");
        }

        if (root.Revision.Value == long.MaxValue)
        {
            const string revMsg = "Revision overflowed Int64.MaxValue during admission.";
            EnterFaultedState(revMsg);
            return new AdmissionReceipt(AdmissionStatus.Faulted, null, root.Now, root.Revision, null, revMsg);
        }

        if (root.OrderSequence == long.MaxValue)
        {
            const string seqMsg = "OrderSequence overflowed Int64.MaxValue during admission.";
            EnterFaultedState(seqMsg);
            return new AdmissionReceipt(AdmissionStatus.Faulted, null, root.Now, root.Revision, null, seqMsg);
        }

        WorkId workId;
        try
        {
            workId = ((IWorkSerialIssuer)this).AllocateWorkId();
        }
        catch (OverflowException ex)
        {
            EnterFaultedState(ex.Message);
            return new AdmissionReceipt(AdmissionStatus.Faulted, null, root.Now, root.Revision, null, ex.Message);
        }

        // 2. 构造新 PendingWorkEntry 并通过独立 Admission 提交原子写入安排表。
        var nextSequence = checked(root.OrderSequence + 1);
        var effectivePolicy = rejectionPolicyOverride ?? token.DefaultRejectionPolicy;
        var entry = new PendingWorkEntry(
            workId,
            token,
            frozenArgs,
            new WorkOrderKey(dueAt, nextSequence),
            new WorkIssuer(WorkIssuerKind.External, default),
            effectivePolicy,
            causeWorkId: null,
            isImmediateExecute: isImmediateExecute);

        var updatedPending = root.PendingWork.Add(entry);
        var nextRevision = new Revision(checked(root.Revision.Value + 1));
        var record = new CommitRecord(
            nextRevision,
            root.Now,
            CommitSource.Admission,
            workId,
            token,
            TransactionOutcome.Committed,
            Rejection: null,
            Diagnostic: null);

        var nextRoot = new CommitRoot(
            _scope,
            root.Now,
            nextRevision,
            root.State,
            updatedPending,
            nextSequence,
            root.SameInstantWorkCount,
            record);

        PublishCommittedRoot(nextRoot, record);
        return new AdmissionReceipt(AdmissionStatus.Accepted, workId, nextRoot.Now, nextRoot.Revision, record, null);
    }

    private void PublishCommittedRoot(CommitRoot nextRoot, CommitRecord? record)
    {
        // 先写入历史缓冲再原子发布新根，保证外部读取到新版本号时对应历史页已立即可见。
        if (record is not null)
        {
            _commitHistory.Append(record);
        }

        Volatile.Write(ref _currentRoot, nextRoot);
    }

    private void EnterFaultedState(string diagnostic)
    {
        _lastFaultDiagnostic = diagnostic;
        Volatile.Write(ref _status, (int)RuntimeStatus.Faulted);
    }

    private void EnterDriverGuard()
    {
        if (Interlocked.CompareExchange(ref _driverActive, 1, 0) != 0)
        {
            throw new InvalidOperationException(
                "Concurrent cross-thread driver calls or reentrant calls into KernelRuntime from active callbacks are forbidden.");
        }
    }

    private void ExitDriverGuard()
    {
        Volatile.Write(ref _driverActive, 0);
    }
}
