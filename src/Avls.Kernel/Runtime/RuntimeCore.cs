// ============================================================================
// 模块分层：Layer 1 - Runtime Coordination（Avls.Kernel.Runtime）
// 文件职责：提供 Layer 1 唯一运行协调权威 KernelRuntime，对外暴露无锁快照/查询、
//           有界 FIFO 并发命令接纳（R09）、确定性逻辑时间推进 AdvanceTo、外部取消、
//           显式阻塞恢复、有界提交历史导出（R10）与幂等关闭/释放入口。
//           本文件不实现状态编解码器、领域方程或 L2/L3 扩展服务。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.Scheduling;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Runtime;

/// <summary>
/// 表示 AVLS Kernel Layer 1 的独立、语义失明、单逻辑写者运行实例。
/// </summary>
/// <remarks>
/// <para>
/// 所有权威状态变更（外部接纳、工作执行、终态拒绝结算、故障阻塞、外部取消、人工恢复与时间推进）
/// 均经由本实例内部的单逻辑写者串行提交，并原子替换唯一不可变提交根（不变量 I02、I15）。
/// </para>
/// <para>
/// 外部只读操作（<see cref="GetSnapshot"/>、<see cref="ExecuteQuery{TRequest, TResult}"/>、
/// <see cref="GetPendingWorkSnapshot"/>、<see cref="GetBlockedWorkSnapshot"/>、<see cref="GetLatestFacts"/>、
/// <see cref="ReadCommitHistory"/>）完全无锁或仅使用极短独立历史锁，永不阻塞写者，
/// 且永远只能观察到完整的旧根或完整的新根（不变量 I04）。
/// </para>
/// <para>
/// 实例关闭后拒绝一切新的接纳、推进与恢复操作，但最后一份已提交快照仍保持只读可用，以便上层审计或收尾。
/// 不同 <see cref="KernelRuntime"/> 实例之间不共享任何可变静态状态、计数器或队列。
/// </para>
/// </remarks>
public sealed class KernelRuntime : IDisposable
{
    private readonly RuntimeScopeToken _scope;
    private readonly RuntimeOptions _options;
    private readonly MessageRouter _router;
    private readonly BoundaryPlanner _planner;
    private readonly CommitHistoryBuffer _history;
    private readonly IngressCoordinator _ingress;
    private readonly RuntimeStepExecutor _executor;

    /// <summary>当前对外公开的唯一不可变提交根；仅单逻辑写者通过 Volatile.Write 原子替换。</summary>
    private CommitRoot _currentRoot;

    /// <summary>当前运行生命周期状态（按 int 原子读写）。</summary>
    private int _status = (int)RuntimeStatus.Running;

    /// <summary>最近一次故障或阻塞的诊断说明（非权威元数据）。</summary>
    private string? _lastFaultDiagnostic;

    /// <summary>运行期间观测到的活跃待处理工作峰值（非权威诊断计数）。</summary>
    private int _peakActivePendingCount;

    /// <summary>针对当前逻辑时刻显式追加的同刻工作预算（时间严格前进时自动清零）。</summary>
    private long _grantedExtraSameInstantWork;

    /// <summary>针对当前逻辑时刻显式追加的微步骤上限额度（时间严格前进时自动清零）。</summary>
    private long _grantedExtraSameInstantMicrostep;

    internal KernelRuntime(
        RuntimeScopeToken scope,
        RuntimeOptions options,
        CommitRoot initialRoot,
        MessageRouter router,
        BoundaryPlanner planner,
        ImmutableArray<FinalConstraintEntry> finalConstraints)
    {
        _scope = scope;
        _options = options;
        _currentRoot = initialRoot;
        _router = router;
        _planner = planner;
        _history = new CommitHistoryBuffer(options.CommitHistoryCapacity, initialRoot.Revision);

        _executor = new RuntimeStepExecutor(
            scope,
            options,
            router,
            planner,
            finalConstraints,
            getRoot: () => Volatile.Read(ref _currentRoot),
            publishRoot: PublishRoot,
            updateHealth: UpdateHealth);

        _ingress = new IngressCoordinator(
            options.MaxIngressQueueCapacity,
            options.MaxIngressAdmissionsPerDrain,
            admitOnWriter: _executor.AdmitExternalRequest,
            onCloseFinalized: () => Volatile.Write(ref _status, (int)RuntimeStatus.Closed));
    }

    /// <summary>获取本运行实例的稳定诊断与重放标识。</summary>
    public RuntimeId Id => _scope.Id;

    /// <summary>获取本运行实例当前的运行生命周期状态快照。</summary>
    public RuntimeStatus Status => (RuntimeStatus)Volatile.Read(ref _status);

    /// <summary>获取冻结后的只读运行配置副本。</summary>
    public RuntimeOptions Options => _options;

    /// <summary>
    /// 无锁获取当前已提交权威根的不可变外部只读快照（实例关闭后仍可读取最后已提交快照）。
    /// </summary>
    /// <returns>绑定到固定 <see cref="LogicalInstant"/> 与 <see cref="Revision"/> 的不可变快照。</returns>
    public StateSnapshot GetSnapshot() => Volatile.Read(ref _currentRoot).CreateSnapshot();

    /// <summary>
    /// 在当前已提交不可变快照上无锁执行已注册只读查询（请求与结果均按隔离策略冻结/物化）。
    /// </summary>
    /// <typeparam name="TRequest">查询请求类型。</typeparam>
    /// <typeparam name="TResult">查询结果类型。</typeparam>
    /// <param name="query">属于本运行实例的有效查询键。</param>
    /// <param name="request">查询请求参数。</param>
    /// <returns>隔离后的查询结果。</returns>
    /// <exception cref="InvalidOperationException">当查询键未初始化、属于其他运行实例或类型不匹配时抛出。</exception>
    public TResult ExecuteQuery<TRequest, TResult>(QueryKey<TRequest, TResult> query, TRequest request)
    {
        var snapshot = GetSnapshot();
        return _router.ExecuteExternalQuery(query, snapshot, request);
    }

    /// <summary>
    /// 获取当前已提交根中活跃待处理工作的有序元数据投影（O(N) 诊断读取，不暴露内部载荷缓冲）。
    /// </summary>
    /// <returns>按 <see cref="WorkOrderKey"/> 升序排列的只读工作描述列表。</returns>
    public IReadOnlyList<PendingWorkDescriptor> GetPendingWorkSnapshot() =>
        Volatile.Read(ref _currentRoot).PendingWork.GetActiveOrderedProjection();

    /// <summary>
    /// 获取当前已提交根中阻塞待恢复工作的有序元数据投影。
    /// </summary>
    /// <returns>按 <see cref="WorkOrderKey"/> 升序排列的只读阻塞工作描述列表。</returns>
    public IReadOnlyList<PendingWorkDescriptor> GetBlockedWorkSnapshot() =>
        Volatile.Read(ref _currentRoot).PendingWork.GetBlockedOrderedProjection();

    /// <summary>
    /// 获取最近一次根发布所产生的事实记录便捷投影。
    /// </summary>
    /// <remarks>
    /// 依据 R10 契约，本投影会被下一次根发布覆盖，<strong>不得</strong>作为可靠消费者的唯一来源；
    /// 请通过接纳/推进回执中的 <see cref="CommitRecord"/>、<see cref="ReadCommitHistory"/> 或事务内可靠状态记录消费。
    /// </remarks>
    /// <returns>最近一次提交的事实列表（可能为空）。</returns>
    public IReadOnlyList<CommittedFact> GetLatestFacts() => Volatile.Read(ref _currentRoot).LatestFacts;

    /// <summary>
    /// 从有界提交历史环形缓冲区读取自 <paramref name="fromRevisionInclusive"/> 起（含）的连续提交记录（R10）。
    /// </summary>
    /// <param name="fromRevisionInclusive">请求的起始版本号（含）。</param>
    /// <returns>包含可用记录及精确 <see cref="CommitHistoryPage.HasGap"/> 缺口指示的分页对象。</returns>
    public CommitHistoryPage ReadCommitHistory(Revision fromRevisionInclusive) =>
        _history.ReadFrom(fromRevisionInclusive);

    /// <summary>
    /// 获取当前运行实例的非权威诊断遥测快照（不阻塞写者，不递增版本）。
    /// </summary>
    /// <returns>只读诊断遥测快照。</returns>
    public RuntimeDiagnosticsSnapshot GetDiagnostics()
    {
        var root = Volatile.Read(ref _currentRoot);
        return new RuntimeDiagnosticsSnapshot(
            Status,
            root.Now,
            root.Revision,
            root.PendingWork.ActiveCount,
            root.PendingWork.BlockedCount,
            _ingress.BufferedCount,
            _executor.LastWorkIssuanceSerial,
            root.LastOrderSequence,
            root.SameInstantWorkCount,
            Volatile.Read(ref _peakActivePendingCount),
            _executor.TotalBoundariesExecuted,
            _executor.TotalCoordinatorDispatches,
            _executor.TotalCoordinatorSkipped,
            _executor.SnapshotSourceTriggerCounts(),
            Volatile.Read(ref _lastFaultDiagnostic));
    }

    /// <summary>
    /// 异步提交一条外部命令并等待其正式接纳结果（支持背压拒绝、接纳前取消与 R09 安全边界公平接纳）。
    /// </summary>
    /// <typeparam name="TPayload">命令载荷的准确 CLR 类型。</typeparam>
    /// <param name="command">属于本运行实例且允许外部提交的有效命令键。</param>
    /// <param name="payload">命令载荷（在进入写者队列前即完成深度隔离冻结）。</param>
    /// <param name="effectiveAt">可选的显式逻辑生效时刻；为 <see langword="null"/> 时取正式接纳瞬间的 <c>Now</c>。显式过去时刻会被拒绝。</param>
    /// <param name="preconditions">可选的局部状态版本前提列表（在工作执行与最终提交前校验）。</param>
    /// <param name="cancellationToken">取消令牌；仅在正式接纳前取消可阻止入根，正式接纳后取消不会撤销已接纳工作。</param>
    /// <returns>表示正式接纳结果的 <see cref="AdmissionReceipt"/> 任务。</returns>
    /// <exception cref="InvalidOperationException">当命令键无效/跨实例、类型不匹配、载荷编码失败、前提键无效或从活动写者回调内重入时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当该命令未开启外部提交权限时抛出。</exception>
    /// <exception cref="ArgumentNullException">当载荷为 <see langword="null"/> 且未声明允许空值时抛出。</exception>
    public Task<AdmissionReceipt> SubmitCommandAsync<TPayload>(
        CommandKey<TPayload> command,
        TPayload payload,
        LogicalInstant? effectiveAt = null,
        IReadOnlyList<StatePrecondition>? preconditions = null,
        CancellationToken cancellationToken = default)
    {
        // 1. 先检查同线程写者重入（若在活动事务回调内非法调用，先毒化会话再抛出）。
        _ingress.ThrowIfReentrant(_executor.PoisonActiveSessionIfAny);

        // 2. 在进入队列锁与单逻辑写者之前完成命令校验、外部权限检查、前提归属检查与载荷冻结，
        //    缩短写者临界区并保证非法参数快速失败而不占用接纳配额。
        var registration = _router.ResolveExternalCommand(command, out var isolation);
        var frozenPreconditions = ValidateAndFreezePreconditions(preconditions);
        var frozenPayload = isolation.Freeze(payload);

        var request = new PendingIngressRequest(
            registration.Token,
            frozenPayload,
            effectiveAt,
            frozenPreconditions,
            registration.DefaultRejectionDisposition,
            registration.AllowManualExecutionWhenBlocked);

        return _ingress.EnqueueSubmissionAsync(request, cancellationToken, _executor.PoisonActiveSessionIfAny);
    }

    /// <summary>
    /// 同步提交一条外部命令并等待其正式接纳回执（等价于阻塞等待 <see cref="SubmitCommandAsync{TPayload}"/>）。
    /// </summary>
    /// <typeparam name="TPayload">命令载荷的准确 CLR 类型。</typeparam>
    /// <param name="command">属于本运行实例且允许外部提交的有效命令键。</param>
    /// <param name="payload">命令载荷。</param>
    /// <param name="effectiveAt">可选显式逻辑生效时刻。</param>
    /// <param name="preconditions">可选局部状态版本前提列表。</param>
    /// <param name="cancellationToken">接纳前取消令牌。</param>
    /// <returns>不可变的 <see cref="AdmissionReceipt"/>。</returns>
    public AdmissionReceipt SubmitCommand<TPayload>(
        CommandKey<TPayload> command,
        TPayload payload,
        LogicalInstant? effectiveAt = null,
        IReadOnlyList<StatePrecondition>? preconditions = null,
        CancellationToken cancellationToken = default) =>
        SubmitCommandAsync(command, payload, effectiveAt, preconditions, cancellationToken)
            .GetAwaiter()
            .GetResult();

    /// <summary>
    /// 将逻辑时间有界推进至 <paramref name="target"/> 并按确定性顺序执行到期工作与时间边界（对应 §7.3、R05、R09、R10）。
    /// </summary>
    /// <param name="target">目标逻辑时刻；必须 &gt;= 当前 <c>Now</c>，且 <c>target - Now</c> 必须可表示为 <see cref="TimeSpan"/>。</param>
    /// <param name="options">可选的推进选项（让渡策略、单批预算覆盖与同刻预算显式追加）。</param>
    /// <returns>包含终止状态、实际 <c>EndInstant</c>、本批全部真实 <see cref="CommitRecord"/> 及诊断信息的回执。</returns>
    /// <exception cref="InvalidOperationException">当从同一运行实例的活动写者回调内重入调用时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="options"/> 中包含非法覆盖值时抛出。</exception>
    public AdvanceReceipt AdvanceTo(LogicalInstant target, AdvanceOptions? options = null)
    {
        var effectiveOptions = options ?? AdvanceOptions.Default;
        effectiveOptions.Validate();

        return _ingress.ExecuteExclusive(
            () => AdvanceToOnWriter(target, effectiveOptions),
            drainBeforeAction: true,
            onReentryPoison: _executor.PoisonActiveSessionIfAny);
    }

    /// <summary>
    /// 外部取消一条尚未执行的外部待处理工作项；不会撤销已经提交的历史结果。
    /// </summary>
    /// <param name="workId">由 <see cref="AdmissionReceipt.WorkId"/> 返回的工作身份句柄。</param>
    /// <returns>明确区分已取消、未找到/已结算、未授权、已关闭与故障的回执。</returns>
    public ExternalCancelReceipt CancelExternalWork(WorkId workId)
    {
        return _ingress.ExecuteExclusive(
            () =>
            {
                if (_ingress.IsClosingOrClosed || Status == RuntimeStatus.Closed)
                {
                    return new ExternalCancelReceipt(ExternalCancelStatus.Closed, workId, null, "Runtime is closed.");
                }

                return _executor.CancelExternalWork(workId);
            },
            drainBeforeAction: true,
            onReentryPoison: _executor.PoisonActiveSessionIfAny);
    }

    /// <summary>
    /// 显式重试一条位于阻塞待恢复集合中的工作项（成功时恰好消费一次，失败时更新诊断并继续阻塞）。
    /// </summary>
    /// <param name="workId">阻塞工作项的身份句柄。</param>
    /// <returns>表示重试结果的 <see cref="RecoveryReceipt"/>。</returns>
    public RecoveryReceipt RetryBlockedWork(WorkId workId)
    {
        return _ingress.ExecuteExclusive(
            () =>
            {
                if (_ingress.IsClosingOrClosed || Status == RuntimeStatus.Closed)
                {
                    return new RecoveryReceipt(RecoveryStatus.Closed, workId, null, null, null, "Runtime is closed.");
                }

                return _executor.RetryBlockedWork(workId);
            },
            drainBeforeAction: true,
            onReentryPoison: _executor.PoisonActiveSessionIfAny);
    }

    /// <summary>
    /// 经授权终态处置并移除一条阻塞工作项，记录处置原因；若无剩余阻塞项则恢复运行状态为 <see cref="RuntimeStatus.Running"/>。
    /// </summary>
    /// <param name="workId">阻塞工作项的身份句柄。</param>
    /// <param name="reason">非空的处置原因说明（记入 <see cref="CommitRecord.DispositionReason"/>）。</param>
    /// <returns>表示处置结果的 <see cref="RecoveryReceipt"/>。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="reason"/> 为 <see langword="null"/> 或空白时抛出。</exception>
    public RecoveryReceipt DisposeBlockedWork(WorkId workId, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("Disposition reason cannot be null or whitespace.", nameof(reason));
        }

        return _ingress.ExecuteExclusive(
            () =>
            {
                if (_ingress.IsClosingOrClosed || Status == RuntimeStatus.Closed)
                {
                    return new RecoveryReceipt(RecoveryStatus.Closed, workId, null, null, null, "Runtime is closed.");
                }

                return _executor.DisposeBlockedWork(workId, reason);
            },
            drainBeforeAction: true,
            onReentryPoison: _executor.PoisonActiveSessionIfAny);
    }

    /// <summary>
    /// 在运行时处于阻塞状态时，人工单步执行一条显式标注允许阻塞期执行的到期修复命令（不推进时间）。
    /// </summary>
    /// <param name="workId">已正式接纳的活跃修复命令工作身份。</param>
    /// <returns>表示执行结果的 <see cref="RecoveryReceipt"/>。</returns>
    public RecoveryReceipt ExecuteManualCommandWhenBlocked(WorkId workId)
    {
        return _ingress.ExecuteExclusive(
            () =>
            {
                if (_ingress.IsClosingOrClosed || Status == RuntimeStatus.Closed)
                {
                    return new RecoveryReceipt(RecoveryStatus.Closed, workId, null, null, null, "Runtime is closed.");
                }

                return _executor.ExecuteManualCommandWhenBlocked(workId);
            },
            drainBeforeAction: true,
            onReentryPoison: _executor.PoisonActiveSessionIfAny);
    }

    /// <summary>
    /// 幂等关闭运行实例：立即拒绝新接纳与尚未正式入根的缓冲请求，等待活跃写者在下一安全提交边界退出；
    /// 已提交的历史快照与最后权威根保持只读可读。
    /// </summary>
    public void Close() => _ingress.Close(_executor.PoisonActiveSessionIfAny);

    /// <inheritdoc />
    public void Dispose() => Close();

    /// <summary>
    /// 唯一提交根发布入口：通过 <see cref="Volatile.Write{T}(ref T, T)"/> 原子切换公开根引用，
    /// 并同步追加至有界提交历史环形缓冲区与更新活跃队列峰值统计。
    /// </summary>
    private void PublishRoot(CommitRoot nextRoot, CommitRecord record)
    {
        var previousNow = Volatile.Read(ref _currentRoot).Now;
        Volatile.Write(ref _currentRoot, nextRoot);
        _history.Append(record);

        if (nextRoot.Now > previousNow)
        {
            // 逻辑时间严格前进后，上一时刻显式追加的同刻预算自动失效归零。
            _grantedExtraSameInstantWork = 0;
            _grantedExtraSameInstantMicrostep = 0;
        }

        var activeCount = nextRoot.PendingWork.ActiveCount;
        int currentPeak;
        while (activeCount > (currentPeak = Volatile.Read(ref _peakActivePendingCount)))
        {
            if (Interlocked.CompareExchange(ref _peakActivePendingCount, activeCount, currentPeak) == currentPeak)
            {
                break;
            }
        }
    }

    private void UpdateHealth(RuntimeStatus nextStatus, string? diagnostic)
    {
        if (Status == RuntimeStatus.Closed)
        {
            return;
        }

        Volatile.Write(ref _status, (int)nextStatus);
        if (diagnostic is not null)
        {
            Volatile.Write(ref _lastFaultDiagnostic, diagnostic);
        }
        else if (nextStatus == RuntimeStatus.Running)
        {
            Volatile.Write(ref _lastFaultDiagnostic, null);
        }
    }

    private AdvanceReceipt AdvanceToOnWriter(LogicalInstant target, AdvanceOptions options)
    {
        var startRoot = Volatile.Read(ref _currentRoot);
        var commits = ImmutableArray.CreateBuilder<CommitRecord>();
        var boundariesExecuted = 0;
        var workExecuted = 0;
        var admittedDuringAdvance = 0;

        AdvanceReceipt MakeReceipt(
            AdvanceStatus status,
            RejectionReason? rejection = null,
            WorkFailureInfo? failure = null,
            string? diagnostic = null)
        {
            var endRoot = Volatile.Read(ref _currentRoot);
            var hasDue = endRoot.PendingWork.TryPeekEarliestDueActive(endRoot.Now, out _);
            return new AdvanceReceipt(
                status,
                startRoot.Now,
                endRoot.Now,
                target,
                startRoot.Revision,
                endRoot.Revision,
                boundariesExecuted,
                workExecuted,
                admittedDuringAdvance,
                hasDue,
                _ingress.BufferedCount,
                commits.ToImmutable(),
                rejection,
                failure,
                diagnostic);
        }

        // 1. 检查运行生命周期状态：已关闭、根级故障或存在阻塞工作时不得继续推进或越过边界。
        if (_ingress.IsClosingOrClosed || Status == RuntimeStatus.Closed)
        {
            return MakeReceipt(AdvanceStatus.Closed, diagnostic: "Runtime is closing or closed.");
        }

        if (Status == RuntimeStatus.Faulted)
        {
            return MakeReceipt(AdvanceStatus.Faulted, diagnostic: Volatile.Read(ref _lastFaultDiagnostic) ?? "Runtime is in Faulted state.");
        }

        if (startRoot.PendingWork.BlockedCount > 0 || Status == RuntimeStatus.Blocked)
        {
            return MakeReceipt(
                AdvanceStatus.Blocked,
                diagnostic: $"Runtime has {startRoot.PendingWork.BlockedCount} blocked work item(s) awaiting explicit retry or disposition.");
        }

        // 2. 入口前校验目标时刻与整段跨度可表示性（不变量 I08：单时间轴不倒退，不可表示正跨度不改根）。
        if (!LogicalInterval.TryComputeNonNegativeSpan(startRoot.Now, target, out _, out var spanError))
        {
            return MakeReceipt(AdvanceStatus.InvalidTarget, diagnostic: spanError);
        }

        // 3. 若调用方为当前时刻显式追加同刻工作或微步骤预算，以 checked 累加（防止溢出绕过）。
        try
        {
            if (options.AdditionalSameInstantWorkBudget > 0)
            {
                _grantedExtraSameInstantWork = checked(_grantedExtraSameInstantWork + options.AdditionalSameInstantWorkBudget);
            }

            if (options.AdditionalSameInstantMicrostepBudget > 0)
            {
                _grantedExtraSameInstantMicrostep = checked(_grantedExtraSameInstantMicrostep + options.AdditionalSameInstantMicrostepBudget);
            }
        }
        catch (OverflowException ex)
        {
            return MakeReceipt(AdvanceStatus.Faulted, diagnostic: $"Additional same-instant budget overflowed: {ex.Message}");
        }

        var maxBoundaries = options.MaxBoundariesOverride ?? _options.MaxBoundariesPerAdvance;
        var maxWorkItems = options.MaxWorkItemsOverride ?? _options.MaxWorkItemsPerAdvance;

        // 4. 最小确定性推进循环（对应指导 §7.3 第 1–5 步）：
        //    先按 (EffectiveAt, Microstep, OrderSequence) 消费当前 Now 的全部到期工作；
        //    当前时刻清空且 Now < target 时，计算最早边界并执行单个原子边界事务；
        //    每个安全提交边界之后均检查关闭请求与等待接纳的外部输入（R09 零饥饿让渡）。
        while (true)
        {
            if (_ingress.IsClosingOrClosed)
            {
                return MakeReceipt(AdvanceStatus.Closed, diagnostic: "Runtime close requested at safe commit boundary.");
            }

            var root = Volatile.Read(ref _currentRoot);

            if (root.PendingWork.BlockedCount > 0)
            {
                return MakeReceipt(AdvanceStatus.Blocked, diagnostic: "Pending blocked work stops further advancement.");
            }

            // 4a. 优先处理当前逻辑时刻 Now 的最早到期活跃工作项。
            if (root.PendingWork.TryPeekEarliestDueActive(root.Now, out var dueWork))
            {
                if (workExecuted >= maxWorkItems)
                {
                    return MakeReceipt(
                        AdvanceStatus.BudgetExhausted,
                        diagnostic: $"Reached per-advance work item budget ({maxWorkItems}).");
                }

                var allowedSameInstantWork = SafeAdd(_options.MaxWorkItemsPerInstant, _grantedExtraSameInstantWork);
                if (root.SameInstantWorkCount >= allowedSameInstantWork)
                {
                    return MakeReceipt(
                        AdvanceStatus.BudgetExhausted,
                        diagnostic: $"Reached per-instant work item budget ({allowedSameInstantWork}) at instant {root.Now}. " +
                                    "Supply AdvanceOptions.AdditionalSameInstantWorkBudget to explicitly continue.");
                }

                var allowedMicrostep = SafeAdd(_options.MaxMicrostepPerInstant, _grantedExtraSameInstantMicrostep);
                if (dueWork.OrderKey.Microstep > allowedMicrostep)
                {
                    return MakeReceipt(
                        AdvanceStatus.BudgetExhausted,
                        diagnostic: $"Work '{dueWork.Id}' microstep {dueWork.OrderKey.Microstep} exceeds per-instant limit ({allowedMicrostep}) at instant {root.Now}.");
                }

                var step = _executor.ExecuteActiveWork(dueWork, CommitKind.WorkExecution, incrementSameInstantCount: true);
                workExecuted++;
                if (step.Record is not null)
                {
                    commits.Add(step.Record);
                }

                if (step.HitRootOverflow)
                {
                    return MakeReceipt(AdvanceStatus.Faulted, step.Rejection, step.Failure, step.Diagnostic);
                }

                if (step.MovedToBlocked)
                {
                    var stopStatus = step.Outcome == TransactionOutcome.BudgetExhausted
                        ? AdvanceStatus.BudgetExhausted
                        : AdvanceStatus.Blocked;
                    return MakeReceipt(stopStatus, step.Rejection, step.Failure, step.Diagnostic);
                }

                // 安全提交边界：检查关闭或等待接纳的外部输入（R09）。
                if (TryHandleSafeBoundaryIngress(options.IngressPolicy, ref admittedDuringAdvance, out var yieldStatus))
                {
                    return MakeReceipt(yieldStatus, diagnostic: yieldStatus == AdvanceStatus.Closed
                        ? "Runtime close requested after work commit."
                        : "Yielded at safe commit boundary after draining waiting external ingress.");
                }

                continue;
            }

            // 4b. 当前时刻已无到期工作；若已抵达 target，则本次推进圆满完成。
            if (root.Now == target)
            {
                return MakeReceipt(AdvanceStatus.Completed);
            }

            // 4c. 尚未抵达 target：检查单次推进正时长边界预算。
            if (boundariesExecuted >= maxBoundaries)
            {
                return MakeReceipt(
                    AdvanceStatus.BudgetExhausted,
                    diagnostic: $"Reached per-advance boundary budget ({maxBoundaries}) at instant {root.Now} (target {target}).");
            }

            // 4d. 综合目标时刻、下一已安排工作、锚定固定采样网格与预测提供者，选择最早合法边界。
            var selection = _planner.SelectNextBoundary(root, target);
            if (selection.Status != BoundarySelectionStatus.Selected)
            {
                var status = selection.Status == BoundarySelectionStatus.SpanOverflow
                    ? AdvanceStatus.InvalidTarget
                    : AdvanceStatus.Faulted;
                var failInfo = selection.Status == BoundarySelectionStatus.SpanOverflow
                    ? null
                    : new WorkFailureInfo(
                        "Fault",
                        selection.Status == BoundarySelectionStatus.InvalidPrediction ? "scheduling.invalid_prediction" : "scheduling.provider_fault",
                        selection.Diagnostic ?? "Boundary selection failed.",
                        selection.Exception?.GetType().FullName,
                        root.Revision,
                        root.Now,
                        1);
                return MakeReceipt(status, failure: failInfo, diagnostic: selection.Diagnostic);
            }

            // 4e. 在单个联合事务内执行 [Now, next) 区间演化、选择性边界协调与最终约束并原子发布。
            var boundaryOutcome = _executor.ExecuteBoundaryAdvance(selection.Boundary!);
            if (boundaryOutcome.Status != AdvanceStatus.Completed)
            {
                return MakeReceipt(
                    boundaryOutcome.Status,
                    boundaryOutcome.Rejection,
                    boundaryOutcome.Failure,
                    boundaryOutcome.Diagnostic);
            }

            boundariesExecuted++;
            if (boundaryOutcome.Record is not null)
            {
                commits.Add(boundaryOutcome.Record);
            }

            // 安全提交边界：检查关闭或等待接纳的外部输入（R09）。
            if (TryHandleSafeBoundaryIngress(options.IngressPolicy, ref admittedDuringAdvance, out var postBoundaryStop))
            {
                return MakeReceipt(postBoundaryStop, diagnostic: postBoundaryStop == AdvanceStatus.Closed
                    ? "Runtime close requested after boundary commit."
                    : "Yielded at safe boundary commit after draining waiting external ingress.");
            }
        }
    }

    private bool TryHandleSafeBoundaryIngress(
        AdvanceIngressPolicy policy,
        ref int admittedDuringAdvance,
        out AdvanceStatus stopStatus)
    {
        if (_ingress.IsClosingOrClosed)
        {
            stopStatus = AdvanceStatus.Closed;
            return true;
        }

        if (!_ingress.HasWaitingIngress)
        {
            stopStatus = AdvanceStatus.Completed;
            return false;
        }

        // 在安全提交边界（无任何打开草稿）按 FIFO 排空一批等待接纳的外部请求，确保并发提交永不饥饿。
        var drained = _ingress.DrainIngressOnWriter(_options.MaxIngressAdmissionsPerDrain);
        admittedDuringAdvance += drained;

        if (_ingress.IsClosingOrClosed)
        {
            stopStatus = AdvanceStatus.Closed;
            return true;
        }

        if (policy == AdvanceIngressPolicy.YieldOnWaitingIngress && (drained > 0 || _ingress.HasWaitingIngress))
        {
            stopStatus = AdvanceStatus.Yielded;
            return true;
        }

        stopStatus = AdvanceStatus.Completed;
        return false;
    }

    private ImmutableArray<StatePrecondition> ValidateAndFreezePreconditions(IReadOnlyList<StatePrecondition>? preconditions)
    {
        if (preconditions is null || preconditions.Count == 0)
        {
            return ImmutableArray<StatePrecondition>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<StatePrecondition>(preconditions.Count);
        for (var i = 0; i < preconditions.Count; i++)
        {
            var pre = preconditions[i];
            if (!pre.Key.BelongsTo(_scope))
            {
                throw new InvalidOperationException(
                    $"StatePrecondition at index {i} references invalid or foreign state key '{pre.Key}'.");
            }

            builder.Add(pre);
        }

        return builder.MoveToImmutable();
    }

    private static long SafeAdd(long baseLimit, long extra)
    {
        var sum = (Int128)baseLimit + (Int128)extra;
        return sum > long.MaxValue ? long.MaxValue : (long)sum;
    }
}
