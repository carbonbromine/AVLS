// ============================================================================
// 模块分层：K1 - Runtime.Execution（Avls.Kernel.Runtime.Execution）
// 文件职责：实现单逻辑驱动者内核运行时 KernelRuntime，支持排他窄驱动租约、基于活跃回调栈的
//           重入投毒与跨线程竞争隔离、绑定主体客户端签发、公共能力发现/查询/执行与原子根发布。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Scheduling;

namespace Avls.Kernel.Runtime.Execution;

/// <summary>
/// AVLS Kernel R4 的核心单逻辑驱动者运行实例，持有唯一逻辑时间、提交根、预算、独占驱动租约与生命周期状态。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="KernelRuntime"/> 强制单一逻辑驱动者模型，并严格区分两类并发违规（R31-F04）：
/// 1) 来自活跃回调（事务、演化、预测、约束、查询或可用性谓词）的同线程重入驱动会立即投毒当前回调作用域并抛出异常；
/// 2) 来自无关线程的并发驱动竞争会被直接拒绝抛出异常，但绝不毒化合法驱动线程上正在进行的事务。
/// </para>
/// <para>
/// 受信装配层可通过 <see cref="AcquireDriverLease"/> 将独占驱动权移交内核外宿主（如 <c>Avls.Hosting</c>），
/// 并通过 <see cref="CreateClient(ExternalPrincipalId)"/> / <see cref="CreateClient(OwnerId)"/> 为外部插件签发
/// 不具备管理权限与全量快照权限的受限 <see cref="RuntimeClient"/>。
/// </para>
/// </remarks>
public sealed class KernelRuntime : IWorkSerialIssuer, ICallbackScopeTracker, IDisposable
{
    private readonly KernelRuntimeOptions _options;
    private readonly RuntimeScopeToken _scope;
    private readonly TransactionRegistry _transactionRegistry;
    private readonly CommitHistoryBuffer _commitHistory;
    private readonly StepExecutor _stepExecutor;
    private readonly object _callbackScopeSync = new();
    private readonly Dictionary<int, Stack<Action<Exception>>> _callbackScopesByThread = [];
    private CommitRoot _currentRoot;
    private KernelDriverLease? _activeDriverLease;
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

        var planner = new BoundaryPlanner(scope, transactionRegistry, predictors, this);
        _stepExecutor = new StepExecutor(
            options,
            this,
            transactionRegistry,
            planner,
            evolvers,
            boundaryCoordinators,
            constraints,
            this);
    }

    /// <summary>获取当前运行实例的核心配置快照。</summary>
    public KernelRuntimeOptions Options => _options;

    /// <summary>获取当前运行实例的诊断标识。</summary>
    public RuntimeId Id => _options.RuntimeId;

    /// <summary>获取当前已提交权威根的唯一逻辑模拟时刻 <c>Now</c>（线程安全无锁读取）。</summary>
    public LogicalInstant Now => ReadRoot().Now;

    /// <summary>获取当前已提交权威根的单调版本号（线程安全无锁读取）。</summary>
    public Revision Revision => ReadRoot().Revision;

    /// <summary>获取当前运行实例所处的生命周期状态（线程安全无锁读取）。</summary>
    public RuntimeStatus Status { get { _scope.EnsureOutsideValidation(); return (RuntimeStatus)Volatile.Read(ref _status); } }

    /// <summary>获取冻结后的事务定义总数（运行期间恒定不变）。</summary>
    public int TransactionDefinitionCount => _transactionRegistry.Count;

    /// <summary>获取冻结后的只读查询定义总数（运行期间恒定不变）。</summary>
    public int QueryDefinitionCount => _transactionRegistry.QueryCount;

    /// <summary>获取冻结后的公共导出能力总数（运行期间恒定不变）。</summary>
    public int ExportCount => _transactionRegistry.Catalog.ExportCount;

    /// <summary>获取一个值，指示当前是否正由某个活跃 <see cref="KernelDriverLease"/> 独占驱动。</summary>
    public bool HasActiveDriverLease => Volatile.Read(ref _activeDriverLease) is not null;

    /// <summary>获取一个值，指示当前已提交根在 <see cref="Now"/> 时刻是否存在已到期的待处理工作（无锁 O(1) 读取）。</summary>
    internal bool HasDueWorkAtNow()
    {
        var root = ReadRoot();
        return root.PendingWork.TryPeekEarliestDue(root.Now, out _);
    }

    // 仅在驱动安全点读取额外额度。同刻仍有到期工作才构成阻塞，恰好用完最后一份额度仍可前进。
    internal bool IsSameInstantBlocked()
    {
        var root = ReadRoot();
        return root.SameInstantWorkCount >= (long)_options.MaxSameInstantWork + _grantedExtraSameInstantWork
            && root.PendingWork.TryPeekEarliestDue(root.Now, out _);
    }

    // 只在受阻回执上支付枚举成本。使用同一已发布根，避免后续取消改变诊断结果。
    internal int DueCount()
    {
        var root = ReadRoot();
        return root.PendingWork.CountDue(root.Now);
    }

    private CommitRoot ReadRoot()
    {
        _scope.EnsureOutsideValidation();
        return Volatile.Read(ref _currentRoot);
    }

    internal RuntimeScopeToken Scope { get { _scope.EnsureOutsideValidation(); return _scope; } }

    internal TransactionRegistry TransactionRegistry => _transactionRegistry;

    /// <summary>
    /// 为已注册的外部授权主体签发受限能力客户端 <see cref="RuntimeClient"/>。
    /// </summary>
    /// <param name="principal">由本运行实例装配器签发的 <see cref="ExternalPrincipalId"/>。</param>
    /// <returns>绑定到本运行实例与该外部主体的受限客户端。</returns>
    public RuntimeClient CreateClient(ExternalPrincipalId principal) =>
        new(this, CallerPrincipal.FromExternal(principal));

    /// <summary>
    /// 为已注册的领域所有者签发受限能力客户端 <see cref="RuntimeClient"/>。
    /// </summary>
    /// <param name="owner">由本运行实例装配器签发的 <see cref="OwnerId"/>。</param>
    /// <returns>绑定到本运行实例与该所有者的受限客户端。</returns>
    public RuntimeClient CreateClient(OwnerId owner) =>
        new(this, CallerPrincipal.FromOwner(owner));

    /// <summary>
    /// 获取本运行实例的排他窄驱动租约；在租约释放前，任何绕过该租约的直接驱动调用都将被拒绝。
    /// </summary>
    /// <returns>独占驱动租约 <see cref="KernelDriverLease"/>。</returns>
    /// <exception cref="InvalidOperationException">当已有其他活跃驱动租约或正在执行驱动回调时抛出。</exception>
    public KernelDriverLease AcquireDriverLease()
    {
        // 1. 先占用与直接驱动相同的门。单独交换租约字段会允许在另一个线程的 Step 中途签发租约。
        EnterDriverGuard();
        try
        {
            var candidate = new KernelDriverLease(this);
            Volatile.Write(ref _activeDriverLease, candidate);
            return candidate;
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    internal void ReleaseDriverLease(KernelDriverLease lease)
    {
        Interlocked.CompareExchange(ref _activeDriverLease, null, lease);
    }

    /// <summary>
    /// 获取当前最新已提交根的不可变只读快照（仅受信装配与诊断层持有 <see cref="KernelRuntime"/> 时可用）。
    /// </summary>
    /// <returns>冻结的不可变 <see cref="StateSnapshot"/>。</returns>
    public StateSnapshot GetSnapshot() => ReadRoot().CreateSnapshot();

    /// <summary>
    /// 导出当前待处理工作表按确定性执行顺序排列的只读摘要列表。
    /// </summary>
    /// <returns>待处理工作摘要集合。</returns>
    public IReadOnlyList<PendingWorkDescriptor> GetPendingWorkSnapshot() =>
        ReadRoot().PendingWork.SnapshotDescriptors();

    /// <summary>
    /// 从有界循环提交历史缓冲区读取指定起始版本号之后的提交记录，并报告是否存在覆盖缺口。
    /// </summary>
    /// <param name="fromRevisionInclusive">请求读取的起始提交版本号（包含）。</param>
    /// <returns>包含可用提交列表及缺口标记的 <see cref="CommitHistoryPage"/>。</returns>
    public CommitHistoryPage ReadCommitHistory(Revision fromRevisionInclusive)
    {
        _scope.EnsureOutsideValidation();
        return _commitHistory.ReadFrom(fromRevisionInclusive);
    }

    /// <summary>
    /// 以指定绑定客户端身份将一项编码事务接纳至待处理安排表（本方法不推进逻辑时间）。
    /// </summary>
    /// <param name="client">发起请求的绑定能力客户端。</param>
    /// <param name="handle">已注册且对本主体开放 <see cref="TransactionPermissions.Schedulable"/> 的事务句柄。</param>
    /// <param name="args">事务输入参数载荷，将在接纳安全点验证内容。</param>
    /// <param name="dueAt">预定执行逻辑时刻，必须大于或等于当前 <see cref="Now"/>。</param>
    /// <param name="rejectionPolicyOverride">可选的拒绝策略覆盖（仅允许目标所有者调度自身事务时指定）。</param>
    /// <returns>接纳尝试回执。</returns>
    public AdmissionReceipt Schedule(
        RuntimeClient client,
        TransactionHandle handle,
        EncodedValue args,
        LogicalInstant dueAt,
        RejectionPolicy? rejectionPolicyOverride = null)
    {
        EnterDriverGuard();
        try
        {
            var root = Volatile.Read(ref _currentRoot);
            if (!TryPrepareScheduleInternal(client, handle, args, dueAt, rejectionPolicyOverride, out var prepared, out var error))
            {
                return BuildPreAdmissionFailure(root, error);
            }

            return AdmitPreparedWithoutDriverGuard(prepared!);
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    /// <summary>
    /// 以指定绑定客户端身份在当前安全时刻接纳一项编码立即执行事务并有界运行至其结算完成（不推进正时间）。
    /// </summary>
    /// <param name="client">发起请求的绑定能力客户端。</param>
    /// <param name="handle">已注册且对本主体开放 <see cref="TransactionPermissions.ExternalExecutable"/> 的事务句柄。</param>
    /// <param name="args">事务输入参数载荷。</param>
    /// <returns>编码执行回执。</returns>
    public ExecuteReceipt Execute(
        RuntimeClient client,
        TransactionHandle handle,
        EncodedValue args)
    {
        EnterDriverGuard();
        try
        {
            var root = Volatile.Read(ref _currentRoot);
            var status = (RuntimeStatus)Volatile.Read(ref _status);
            if (status == RuntimeStatus.Closed)
            {
                return new ExecuteReceipt(
                    ExecuteStatus.Closed, null, root.Now, root.Revision, root.Revision, false, default, null, "Runtime is closed.");
            }

            if (status == RuntimeStatus.Faulted)
            {
                return new ExecuteReceipt(
                    ExecuteStatus.Faulted, null, root.Now, root.Revision, root.Revision, false, default, null, _lastFaultDiagnostic ?? "Runtime is faulted.");
            }

            if (!TryPrepareExecuteInternal(client, handle, args, out var prepared, out var validationError))
            {
                return new ExecuteReceipt(
                    ExecuteStatus.Rejected, null, root.Now, root.Revision, root.Revision, false, default, null, validationError);
            }

            var admission = AdmitPreparedWithoutDriverGuard(prepared!);
            if (admission.Status != AdmissionStatus.Accepted || admission.WorkId is null)
            {
                return BuildFailedExecuteAdmission(admission);
            }

            return DrainImmediateWorkToReceipt(admission.WorkId.Value, admission.Revision, admission.Now);
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    /// <summary>
    /// 以指定绑定客户端身份取消尚未执行的待处理工作项并原子提交（须为原签发者或目标事务所有者）。
    /// </summary>
    /// <param name="client">发起取消的绑定能力客户端。</param>
    /// <param name="workId">目标待处理工作身份。</param>
    /// <returns>取消结果回执。</returns>
    public CancelReceipt Cancel(RuntimeClient client, WorkId workId)
    {
        EnterDriverGuard();
        try
        {
            return AdmitCancelWithoutDriverGuard(workId, client, isAdmin: false);
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    /// <summary>
    /// 以受信运行时管理员身份取消尚未执行的待处理工作项并原子提交（不可通过 <see cref="RuntimeClient"/> 暴露给普通外部客户端）。
    /// </summary>
    /// <param name="workId">目标待处理工作身份。</param>
    /// <returns>取消结果回执。</returns>
    public CancelReceipt CancelAsAdmin(WorkId workId)
    {
        EnterDriverGuard();
        try
        {
            return AdmitCancelWithoutDriverGuard(workId, client: null, isAdmin: true);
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
                        receipt.Diagnostic)
                    {
                        Limit = receipt.Limit,
                        RemainingDue = receipt.Limit.HasFlag(BudgetLimit.SameInstant) ? DueCount() : 0
                    };
                }

                stepsExecuted++;
            }

            var finalRoot = Volatile.Read(ref _currentRoot);
            var isCompleted = finalRoot.Now == target && !finalRoot.PendingWork.TryPeekEarliestDue(finalRoot.Now, out _);

            bool blocked = !isCompleted && IsSameInstantBlocked();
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
                    : $"AdvanceTo reached maxSteps budget ({stepBudget}) before completing target {target}.")
            {
                Limit = isCompleted ? BudgetLimit.None : BudgetLimit.Steps |
                    (blocked ? BudgetLimit.SameInstant : BudgetLimit.None),
                RemainingDue = blocked ? DueCount() : 0
            };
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
    /// </summary>
    /// <param name="diagnostic">恢复成功时输出原故障诊断文本；未处于故障状态时为 <see langword="null"/>。</param>
    /// <returns>若成功清除故障标志则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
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
    /// 不可逆地关闭当前运行实例；幂等安全，关闭后仅允许只读快照、只读查询与历史查询。
    /// </summary>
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
    /// 释放运行实例资源并关闭运行时（若当前未持有活跃外部驱动租约）。
    /// </summary>
    /// <exception cref="InvalidOperationException">有活跃租约或其他驱动时，必须先由原驱动完成关闭。</exception>
    public void Dispose() => Close();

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

    /// <inheritdoc/>
    void ICallbackScopeTracker.PushScope(Action<Exception> onReentrantViolation)
    {
        ArgumentNullException.ThrowIfNull(onReentrantViolation);
        var threadId = Environment.CurrentManagedThreadId;
        lock (_callbackScopeSync)
        {
            if (!_callbackScopesByThread.TryGetValue(threadId, out var stack))
            {
                stack = new Stack<Action<Exception>>();
                _callbackScopesByThread.Add(threadId, stack);
            }

            stack.Push(onReentrantViolation);
        }
    }

    /// <inheritdoc/>
    void ICallbackScopeTracker.PopScope()
    {
        var threadId = Environment.CurrentManagedThreadId;
        lock (_callbackScopeSync)
        {
            if (_callbackScopesByThread.TryGetValue(threadId, out var stack) && stack.Count > 0)
            {
                stack.Pop();
                if (stack.Count == 0)
                {
                    _callbackScopesByThread.Remove(threadId);
                }
            }
        }
    }

    internal CapabilityCatalogSnapshot DiscoverForPrincipal(CallerPrincipal principal, CapabilityAccessModes modeFilter)
    {
        CheckCallbackReentrancyAndPoisonIfActive();
        var root = Volatile.Read(ref _currentRoot);
        return _transactionRegistry.Catalog.Discover(
            principal,
            root.State,
            root.Now,
            root.Revision,
            modeFilter,
            this);
    }

    internal QueryReceipt ExecuteQueryForPrincipal(
        CallerPrincipal principal,
        QueryHandle handle,
        EncodedValue args)
    {
        CheckCallbackReentrancyAndPoisonIfActive();
        var root = Volatile.Read(ref _currentRoot);
        return _transactionRegistry.ExecuteQueryInView(
            principal,
            handle,
            args,
            root.State,
            root.Now,
            root.Revision,
            this,
            out _);
    }

    // 两个入口仅区分到期语义，共用预检。排队线程不得调用用户提供的验证器或可用性谓词。
    internal bool TryPrepareExecuteInternal(RuntimeClient? client, TransactionHandle handle, EncodedValue args,
        out PreparedWorkRequest? prepared, out string error) =>
        TryPrepare(client, handle, args, true, default, null, out prepared, out error);

    internal bool TryPrepareScheduleInternal(RuntimeClient? client, TransactionHandle handle, EncodedValue args,
        LogicalInstant dueAt, RejectionPolicy? rejectionPolicyOverride, out PreparedWorkRequest? prepared, out string error) =>
        TryPrepare(client, handle, args, false, dueAt, rejectionPolicyOverride, out prepared, out error);

    private bool TryPrepare(RuntimeClient? client, TransactionHandle handle, EncodedValue args, bool immediate,
        LogicalInstant dueAt, RejectionPolicy? policy, out PreparedWorkRequest? prepared, out string error)
    {
        CheckCallbackReentrancyAndPoisonIfActive();
        prepared = null;
        var mode = immediate ? CapabilityAccessModes.Execute : CapabilityAccessModes.Schedule;
        if (!ValidateClient(client, out error) || !_transactionRegistry.TryAuthorize(client!.Principal, handle, mode, out error))
        {
            error = "Invalid or unauthorized capability.";
            return false;
        }

        if (args is null || args.Length > _options.MaxEncodedValueBytes)
        {
            error = "Invalid payload length.";
            return false;
        }

        if (policy.HasValue && (!Enum.IsDefined(policy.Value) || client.Principal.Kind != CallerPrincipalKind.Owner ||
            !client.Principal.Owner.Equals(handle.Owner)))
        {
            error = "Only the owning OwnerId may override RejectionPolicy with a valid value.";
            return false;
        }

        prepared = new PreparedWorkRequest(_scope, handle, args, client.Principal, immediate, dueAt, policy);
        return true;
    }

    internal AdmissionReceipt AdmitPreparedViaLease(KernelDriverLease lease, PreparedWorkRequest prepared)
    {
        EnterDriverGuard(lease);
        try
        {
            return AdmitPreparedWithoutDriverGuard(prepared);
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    internal CancelReceipt CancelViaLease(KernelDriverLease lease, RuntimeClient client, WorkId workId)
    {
        EnterDriverGuard(lease);
        try
        {
            return AdmitCancelWithoutDriverGuard(workId, client, isAdmin: false);
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    internal CancelReceipt CancelAsAdminViaLease(KernelDriverLease lease, WorkId workId)
    {
        EnterDriverGuard(lease);
        try
        {
            return AdmitCancelWithoutDriverGuard(workId, client: null, isAdmin: true);
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    internal DriverStepResult StepViaLease(KernelDriverLease lease, LogicalInstant target)
    {
        EnterDriverGuard(lease);
        try
        {
            return StepWithoutDriverGuard(target);
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    internal void CloseViaLease(KernelDriverLease lease)
    {
        EnterDriverGuard(lease);
        try
        {
            Volatile.Write(ref _status, (int)RuntimeStatus.Closed);
        }
        finally
        {
            ExitDriverGuard();
        }
    }

    internal bool TryClearFaultViaLease(KernelDriverLease lease, out string? diagnostic)
    {
        EnterDriverGuard(lease);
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

    internal void GrantExtraSameInstantWorkViaLease(KernelDriverLease lease, int additionalAllowance)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(additionalAllowance);

        EnterDriverGuard(lease);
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

    private ExecuteReceipt DrainImmediateWorkToReceipt(
        WorkId workId,
        Revision admissionRevision,
        LogicalInstant instantTarget)
    {
        var steps = 0;
        while (steps < _options.MaxStepsPerAdvance)
        {
            var detail = StepWithoutDriverGuard(instantTarget);
            steps++;

            if (detail.SettledWorkId == workId)
            {
                return detail.ToExecuteReceipt(admissionRevision);
            }

            if (detail.Receipt.StopReason == ExecutionStopReason.Faulted)
            {
                return new ExecuteReceipt(
                    ExecuteStatus.Faulted,
                    workId,
                    detail.Receipt.Now,
                    admissionRevision,
                    detail.Receipt.Revision,
                    HasResult: false,
                    Result: default,
                    Rejection: detail.Rejection,
                    Diagnostic: detail.Receipt.Diagnostic) { Limit = detail.Receipt.Limit };
            }

            if (detail.Receipt.StopReason != ExecutionStopReason.StepExecuted)
            {
                var stopStatus = detail.Receipt.StopReason == ExecutionStopReason.Closed
                    ? ExecuteStatus.Closed
                    : ExecuteStatus.BudgetExhausted;

                return new ExecuteReceipt(
                    stopStatus,
                    workId,
                    detail.Receipt.Now,
                    admissionRevision,
                    detail.Receipt.Revision,
                    HasResult: false,
                    Result: default,
                    Rejection: null,
                    Diagnostic: detail.Receipt.Diagnostic) { Limit = detail.Receipt.Limit };
            }

            if (!Volatile.Read(ref _currentRoot).PendingWork.TryGet(workId, out _))
            {
                return new ExecuteReceipt(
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
        return new ExecuteReceipt(
            ExecuteStatus.BudgetExhausted,
            workId,
            current.Now,
            admissionRevision,
            current.Revision,
            HasResult: false,
            Result: default,
            Rejection: null,
            Diagnostic: $"Execute exceeded MaxStepsPerAdvance ({_options.MaxStepsPerAdvance}) while draining preceding due work at {instantTarget}.")
        {
            Limit = BudgetLimit.Steps | (IsSameInstantBlocked() ? BudgetLimit.SameInstant : BudgetLimit.None)
        };
    }

    private AdmissionReceipt AdmitPreparedWithoutDriverGuard(PreparedWorkRequest prepared)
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

        if (prepared is null || !ReferenceEquals(prepared.Scope, _scope))
        {
            return new AdmissionReceipt(
                AdmissionStatus.Rejected,
                null,
                root.Now,
                root.Revision,
                null,
                "PreparedWorkRequest is null or belongs to a different runtime instance.");
        }

        var effectiveDueAt = prepared.IsImmediateExecute ? root.Now : prepared.DueAt;
        if (effectiveDueAt < root.Now)
        {
            return new AdmissionReceipt(
                AdmissionStatus.Rejected,
                null,
                root.Now,
                root.Revision,
                null,
                $"Scheduled dueAt ({effectiveDueAt}) cannot be earlier than current Now ({root.Now}).");
        }

        // 依 R31-D07：公共 Schedule 接纳时即校验当前动态可用性（未来不再可用时仍会在到期执行前复核消费）。
        // 1. 此时只有当前驱动者可以发布新根。非法输入不会消耗工作号或版本。
        //    Execute 服从同刻 FIFO，排在前面的动作可能改变可用性，因此到结算才判定动态条件。
        try
        {
            if (!_transactionRegistry.ValidateInput(prepared.Handle, prepared.Args, this))
            {
                return BuildPreAdmissionFailure(root, "Invalid input.");
            }

            if (!prepared.IsImmediateExecute && !_transactionRegistry.IsAvailable(prepared.Caller, prepared.Handle,
                CapabilityAccessModes.Schedule, root.State, root.Now, root.Revision, this))
            {
                return BuildPreAdmissionFailure(root, "Capability unavailable for Schedule.");
            }
        }
        catch (Exception)
        {
            // 2. 验证器异常或重入属于协议故障。回执不能泄漏回调内部异常或数据。
            const string diagnostic = "Admission callback protocol violation.";
            EnterFaultedState(diagnostic);
            return new AdmissionReceipt(AdmissionStatus.Faulted, null, root.Now, root.Revision, null, diagnostic);
        }

        // 3. 容量和算术边界通过后才分配身份，构造不可变索引，最后一次发布。
        if (root.PendingWork.Count >= _options.MaxPendingWork)
        {
            return new AdmissionReceipt(
                AdmissionStatus.BudgetExhausted,
                null,
                root.Now,
                root.Revision,
                null,
                $"Pending work count reached MaxPendingWork ({_options.MaxPendingWork}).") { Limit = BudgetLimit.Pending };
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

        var nextSequence = checked(root.OrderSequence + 1);
        var effectivePolicy = prepared.RejectionPolicyOverride ?? prepared.Handle.DefaultRejectionPolicy;
        var issuerKind = prepared.Caller.Kind == CallerPrincipalKind.Owner
            ? WorkIssuerKind.Owner
            : WorkIssuerKind.External;
        var issuer = new WorkIssuer(
            issuerKind,
            prepared.Caller,
            prepared.Caller);

        var entry = new PendingWorkEntry(
            workId,
            prepared.Handle,
            prepared.Args,
            new WorkOrderKey(effectiveDueAt, nextSequence),
            issuer,
            effectivePolicy,
            causeWorkId: null,
            isImmediateExecute: prepared.IsImmediateExecute);

        var updatedPending = root.PendingWork.Add(entry);
        var nextRevision = new Revision(checked(root.Revision.Value + 1));
        var record = new CommitRecord(
            nextRevision,
            root.Now,
            CommitSource.Admission,
            workId,
            prepared.Handle,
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

    private CancelReceipt AdmitCancelWithoutDriverGuard(WorkId workId, RuntimeClient? client, bool isAdmin)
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

        if (!isAdmin && !ValidateClient(client, out var clientError))
        {
            return new CancelReceipt(
                CancelStatus.Invalid,
                workId,
                root.Now,
                root.Revision,
                null,
                clientError);
        }

        if (!root.PendingWork.TryGet(workId, out var entry) || entry is null)
        {
            return new CancelReceipt(CancelStatus.NotFound, workId, root.Now, root.Revision, null, null);
        }

        if (!isAdmin)
        {
            var caller = client!.Principal;
            var isIssuer = entry.Issuer.Principal.Equals(caller);
            var isTargetOwner = caller.Kind == CallerPrincipalKind.Owner && entry.Transaction.Owner.Equals(caller.Owner);
            if (!isIssuer && !isTargetOwner)
            {
                return new CancelReceipt(
                    CancelStatus.Unauthorized,
                    workId,
                    root.Now,
                    root.Revision,
                    null,
                    $"Principal '{caller}' is not authorized to cancel WorkId '{workId}'.");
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

    private DriverStepResult StepWithoutDriverGuard(LogicalInstant target)
    {
        var currentRoot = Volatile.Read(ref _currentRoot);
        var status = (RuntimeStatus)Volatile.Read(ref _status);

        if (status == RuntimeStatus.Closed)
        {
            var closedReceipt = new StepReceipt(
                ExecutionStopReason.Closed,
                currentRoot.Now,
                currentRoot.Revision,
                Commit: null,
                Diagnostic: "Runtime is closed.");
            return new DriverStepResult(closedReceipt, null, null, null, false, null);
        }

        if (status == RuntimeStatus.Faulted)
        {
            var faultReceipt = new StepReceipt(
                ExecutionStopReason.Faulted,
                currentRoot.Now,
                currentRoot.Revision,
                Commit: null,
                Diagnostic: _lastFaultDiagnostic ?? "Runtime is faulted.");
            return new DriverStepResult(faultReceipt, null, null, null, false, null);
        }

        if (target < currentRoot.Now)
        {
            throw new ArgumentOutOfRangeException(
                nameof(target),
                target,
                $"Step target ({target}) cannot be earlier than current Now ({currentRoot.Now}).");
        }

        var outcome = _stepExecutor.ExecuteStep(currentRoot, target, _grantedExtraSameInstantWork);

        if (outcome.EnteredFault)
        {
            EnterFaultedState(outcome.Detail.Receipt.Diagnostic ?? "Runtime execution faulted.");
            return outcome.Detail;
        }

        if (outcome.RootChanged)
        {
            if (outcome.NextRoot.Now > currentRoot.Now)
            {
                _grantedExtraSameInstantWork = 0;
            }

            PublishCommittedRoot(outcome.NextRoot, outcome.Detail.Receipt.Commit);
        }

        return outcome.Detail;
    }

    private bool ValidateClient(RuntimeClient? client, out string error)
    {
        if (client is null || !ReferenceEquals(client.Scope, _scope) || !client.Principal.IsValid)
        {
            error = "RuntimeClient is null or belongs to a different runtime instance.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private AdmissionReceipt BuildPreAdmissionFailure(CommitRoot root, string error)
    {
        var status = (RuntimeStatus)Volatile.Read(ref _status);
        if (status == RuntimeStatus.Closed)
        {
            return new AdmissionReceipt(AdmissionStatus.Closed, null, root.Now, root.Revision, null, "Runtime is closed.");
        }

        if (status == RuntimeStatus.Faulted)
        {
            return new AdmissionReceipt(AdmissionStatus.Faulted, null, root.Now, root.Revision, null, _lastFaultDiagnostic ?? "Runtime is faulted.");
        }

        return new AdmissionReceipt(AdmissionStatus.Rejected, null, root.Now, root.Revision, null, error);
    }

    private static ExecuteStatus MapAdmissionFailureToExecuteStatus(AdmissionStatus status) => status switch
    {
        AdmissionStatus.BudgetExhausted => ExecuteStatus.BudgetExhausted,
        AdmissionStatus.Faulted => ExecuteStatus.Faulted,
        AdmissionStatus.Closed => ExecuteStatus.Closed,
        _ => ExecuteStatus.Rejected
    };

    private static ExecuteReceipt BuildFailedExecuteAdmission(AdmissionReceipt admission) =>
        new(
            MapAdmissionFailureToExecuteStatus(admission.Status),
            WorkId: null,
            admission.Now,
            admission.Revision,
            admission.Revision,
            HasResult: false,
            Result: default,
            Rejection: null,
            Diagnostic: admission.Diagnostic) { Limit = admission.Limit };

    private void PublishCommittedRoot(CommitRoot nextRoot, CommitRecord? record)
    {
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

    /// <summary>
    /// 严格区分同线程回调重入与无关线程竞争（R31-F04）：
    /// 1) 当前线程存在活跃回调作用域时，先投毒该线程上全部活跃作用域再抛出异常，即使捕获也不得提交污染草稿；
    /// 2) 无关线程竞争或绕过活跃驱动租约时仅拒绝调用线程，绝不毒化其他线程的合法事务。
    /// </summary>
    private void EnterDriverGuard(KernelDriverLease? callerLease = null)
    {
        CheckCallbackReentrancyAndPoisonIfActive();

        // 2. 先取得单驱动权再比较租约。检查在前会让未持租约者在检查与交换之间穿过新租约。
        if (Interlocked.CompareExchange(ref _driverActive, 1, 0) != 0)
        {
            throw new InvalidOperationException("Concurrent cross-thread driver calls into KernelRuntime are forbidden.");
        }

        if (!ReferenceEquals(Volatile.Read(ref _activeDriverLease), callerLease))
        {
            ExitDriverGuard();
            throw new InvalidOperationException("Driver lease mismatch. Only the active lease may drive the runtime.");
        }
    }

    void ICallbackScopeTracker.CheckCallbackReentrancyAndPoisonIfActive() =>
        CheckCallbackReentrancyAndPoisonIfActive();

    internal void CheckCallbackReentrancyAndPoisonIfActive()
    {
        _scope.EnsureOutsideValidation();
        Action<Exception>[]? activeHandlers = null;
        var threadId = Environment.CurrentManagedThreadId;
        lock (_callbackScopeSync)
        {
            if (_callbackScopesByThread.TryGetValue(threadId, out var stack) && stack.Count > 0)
            {
                activeHandlers = stack.ToArray();
            }
        }

        if (activeHandlers is not null)
        {
            var ex = new InvalidOperationException(
                "Reentrant call into KernelRuntime from an active transaction, evolution, prediction, constraint, query, or availability callback is forbidden.");
            for (var i = 0; i < activeHandlers.Length; i++)
            {
                activeHandlers[i](ex);
            }

            throw ex;
        }
    }

    private void ExitDriverGuard()
    {
        Volatile.Write(ref _driverActive, 0);
    }
}
