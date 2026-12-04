// ============================================================================
// 模块分层：Layer 1 - Runtime Coordination（Avls.Kernel.Runtime）
// 文件职责：实现单逻辑写者下的单步事务执行引擎 RuntimeStepExecutor，统一处理外部接纳、
//           到期工作执行、终态拒绝结算、故障阻塞保留、正时长边界推进（区间演化 + R05
//           选择性边界协调）、外部取消及显式恢复（重试/处置/阻塞期修复）。
//           所有根发布均经由单一 PublishRoot 回调完成，绝不存在第二提交路径。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.Scheduling;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Runtime;

/// <summary>
/// 表示单条待处理工作项执行与结算后的内部汇总结果。
/// </summary>
internal readonly record struct WorkStepOutcome(
    TransactionOutcome Outcome,
    CommitRecord? Record,
    bool MovedToBlocked,
    bool SettledRejection,
    bool HitRootOverflow,
    RejectionReason? Rejection,
    WorkFailureInfo? Failure,
    string? Diagnostic);

/// <summary>
/// 表示单个正时长边界事务 <c>[start, end)</c> 执行后的内部汇总结果。
/// </summary>
internal readonly record struct BoundaryStepOutcome(
    AdvanceStatus Status,
    CommitRecord? Record,
    RejectionReason? Rejection,
    WorkFailureInfo? Failure,
    string? Diagnostic);

/// <summary>
/// 在单逻辑写者独占保护下执行所有权威根变更事务的内部核心协调器。
/// </summary>
/// <remarks>
/// 本类所有方法均假定调用方已持有 <see cref="IngressCoordinator"/> 的唯一写者身份。
/// 内部维护当前活跃 <see cref="TransactionSession"/> 引用，以便同线程重入守卫在检测到违规重入时
/// 立即毒化正在执行的事务（即使回调捕获异常也不允许提交）。
/// </remarks>
internal sealed class RuntimeStepExecutor : IWorkSerialIssuer
{
    private readonly RuntimeScopeToken _scope;
    private readonly RuntimeOptions _options;
    private readonly TransactionLimits _txLimits;
    private readonly MessageRouter _router;
    private readonly BoundaryPlanner _planner;
    private readonly ImmutableArray<FinalConstraintEntry> _finalConstraints;
    private readonly Func<CommitRoot> _getRoot;
    private readonly Action<CommitRoot, CommitRecord> _publishRoot;
    private readonly Action<RuntimeStatus, string?> _updateHealth;
    private readonly Dictionary<BoundarySourceId, long> _sourceTriggerCounts = [];

    /// <summary>运行实例内严格单调递增且永不回滚的防 ABA 工作发行序号计数器（R01）。</summary>
    private long _lastWorkIssuanceSerial;

    /// <summary>当前正在同步执行的事务会话；用于重入检测时毒化活跃会话。</summary>
    private TransactionSession? _activeSession;

    /// <summary>非权威诊断计数：累计成功提交的正时长边界次数。</summary>
    private long _totalBoundariesExecuted;

    /// <summary>非权威诊断计数：累计实际派发调用的边界协调器回调次数（R05/G06）。</summary>
    private long _totalCoordinatorDispatches;

    /// <summary>非权威诊断计数：累计因触发器未匹配而被路由直接跳过的边界协调器次数（R05/G06）。</summary>
    private long _totalCoordinatorSkipped;

    internal RuntimeStepExecutor(
        RuntimeScopeToken scope,
        RuntimeOptions options,
        MessageRouter router,
        BoundaryPlanner planner,
        ImmutableArray<FinalConstraintEntry> finalConstraints,
        Func<CommitRoot> getRoot,
        Action<CommitRoot, CommitRecord> publishRoot,
        Action<RuntimeStatus, string?> updateHealth)
    {
        _scope = scope;
        _options = options;
        _txLimits = options.ToTransactionLimits();
        _router = router;
        _planner = planner;
        _finalConstraints = finalConstraints;
        _getRoot = getRoot;
        _publishRoot = publishRoot;
        _updateHealth = updateHealth;
        _lastWorkIssuanceSerial = options.InitialWorkIssuanceSerialSeed;
    }

    /// <summary>读取当前已发行的最大工作身份序号（含已撤销候选，线程安全快照读）。</summary>
    internal long LastWorkIssuanceSerial => Volatile.Read(ref _lastWorkIssuanceSerial);

    /// <summary>读取累计成功提交的正时长边界次数。</summary>
    internal long TotalBoundariesExecuted => Volatile.Read(ref _totalBoundariesExecuted);

    /// <summary>读取累计实际派发的边界协调器回调次数。</summary>
    internal long TotalCoordinatorDispatches => Volatile.Read(ref _totalCoordinatorDispatches);

    /// <summary>读取累计因触发器未匹配而跳过的边界协调器次数。</summary>
    internal long TotalCoordinatorSkipped => Volatile.Read(ref _totalCoordinatorSkipped);

    /// <summary>获取各预测源/采样网格命中次数的不可变字典快照（在外部短锁或写者外安全读取）。</summary>
    internal ImmutableDictionary<BoundarySourceId, long> SnapshotSourceTriggerCounts()
    {
        lock (_sourceTriggerCounts)
        {
            return _sourceTriggerCounts.ToImmutableDictionary();
        }
    }

    /// <summary>
    /// 若当前存在活跃事务会话，则立即使用指定异常将其毒化（供重入守卫调用）。
    /// </summary>
    internal void PoisonActiveSessionIfAny(Exception fault)
    {
        Volatile.Read(ref _activeSession)?.Poison(fault);
    }

    /// <inheritdoc />
    public long IssueNextSerial()
    {
        // 单调递增且绝不随候选拒绝或事务故障回滚（R01）；溢出时 checked 抛出 OverflowException。
        var next = checked(_lastWorkIssuanceSerial + 1);
        Volatile.Write(ref _lastWorkIssuanceSerial, next);
        return next;
    }

    /// <summary>
    /// 正式接纳一条已通过外围类型与载荷冻结校验的外部命令，原子写入 <see cref="CommitRoot.PendingWork"/>。
    /// </summary>
    internal AdmissionReceipt AdmitExternalRequest(PendingIngressRequest request)
    {
        var root = _getRoot();

        // 1. 若未显式指定生效时刻，默认取正式接纳瞬间的当前逻辑时刻 Now；显式过去时刻一律拒绝且不回滚历史。
        var effectiveAt = request.RequestedEffectiveAt ?? root.Now;
        if (effectiveAt < root.Now)
        {
            return new AdmissionReceipt(
                AdmissionStatus.PastInstantRejected,
                null,
                null,
                null,
                null,
                null,
                $"Requested effective instant {effectiveAt} is earlier than current logical time {root.Now}.");
        }

        // 2. 校验权威待处理工作总容量（活跃 + 阻塞 <= MaxPendingWork）；满载时拒绝接纳并保留既有工作。
        if (root.PendingWork.TotalCount >= _options.MaxPendingWork)
        {
            return new AdmissionReceipt(
                AdmissionStatus.PendingCapacityExceeded,
                null,
                null,
                null,
                null,
                null,
                $"Pending work capacity ({_options.MaxPendingWork}) reached.");
        }

        // 3. 在推进不可逆发行序号前先预检版本号、排序序号与发行序号溢出，确保溢出时不损坏根且不回绕。
        Revision nextRevision;
        long nextOrderSeq;
        long nextSerial;
        try
        {
            nextRevision = new Revision(checked(root.Revision.Value + 1));
            nextOrderSeq = checked(root.LastOrderSequence + 1);
            nextSerial = checked(_lastWorkIssuanceSerial + 1);
        }
        catch (OverflowException ex)
        {
            var diag = $"Overflow during external command admission: {ex.Message}";
            _updateHealth(RuntimeStatus.Faulted, diag);
            return new AdmissionReceipt(AdmissionStatus.Faulted, null, null, null, null, null, diag);
        }

        // 4. 提交接纳：同刻外部输入进入当前微步骤尾部（不抢占已进入的同刻批次）；未来输入微步骤为 0。
        Volatile.Write(ref _lastWorkIssuanceSerial, nextSerial);
        var workId = new WorkId(_scope, nextSerial);
        var microstep = effectiveAt == root.Now ? root.CurrentMicrostep : 0;
        var orderKey = new WorkOrderKey(effectiveAt, microstep, nextOrderSeq);

        var entry = new PendingWorkEntry(
            workId,
            request.Operation,
            request.FrozenPayload,
            orderKey,
            causeWorkId: null,
            WorkIssuer.External,
            request.Preconditions,
            request.DefaultDisposition,
            request.AllowManualWhenBlocked);

        var nextPending = root.PendingWork.AddActive(entry);
        var record = new CommitRecord(
            _scope.Id,
            nextRevision,
            root.Now,
            root.Now,
            CommitKind.Admission,
            causeWorkId: null,
            ImmutableArray<StateKeyId>.Empty,
            ImmutableArray.Create(workId),
            ImmutableArray<WorkId>.Empty,
            ImmutableArray<WorkId>.Empty,
            ImmutableArray<WorkId>.Empty,
            ImmutableArray<WorkId>.Empty,
            ImmutableArray<CommittedFact>.Empty);

        var nextRoot = new CommitRoot(
            _scope,
            root.Now,
            nextRevision,
            root.CurrentMicrostep,
            root.SameInstantWorkCount,
            nextOrderSeq,
            root.State,
            nextPending,
            ImmutableArray<CommittedFact>.Empty,
            record);

        _publishRoot(nextRoot, record);

        return new AdmissionReceipt(
            AdmissionStatus.Admitted,
            workId,
            effectiveAt,
            nextOrderSeq,
            nextRevision,
            record,
            diagnostic: null);
    }

    /// <summary>
    /// 执行一条活跃待处理工作项并按 §5.4 契约完成原子提交、终态拒绝结算或转入阻塞集合。
    /// </summary>
    internal WorkStepOutcome ExecuteActiveWork(PendingWorkEntry entry, CommitKind successKind, bool incrementSameInstantCount)
    {
        var root = _getRoot();
        var nextAttempt = checked(entry.AttemptCount + 1);

        // 1. 先检查局部状态版本前提（在进入业务处理器之前即可快速发现 Conflict，不消耗业务草稿）。
        try
        {
            if (!TransactionSession.VerifyPreconditions(root, entry.Preconditions, out var conflictReason))
            {
                return SettleWorkFailure(
                    root,
                    entry,
                    isFromBlocked: false,
                    TransactionOutcome.Conflict,
                    entry.DefaultRejectionDisposition,
                    conflictReason,
                    fault: null,
                    nextAttempt,
                    incrementSameInstantCount);
            }
        }
        catch (Exception ex)
        {
            return SettleWorkFailure(
                root,
                entry,
                isFromBlocked: false,
                TransactionOutcome.Faulted,
                CommandRejectionDisposition.BlockForRecovery,
                rejection: null,
                ex,
                nextAttempt,
                incrementSameInstantCount);
        }

        // 2. 在私有草稿中预先移除当前待处理工作项，使“消费 1 项并派生 1 项”在满容量边界下仍合法；
        //    若事务拒绝或故障，整个草稿丢弃，原工作项完整保留在 CommitRoot 中。
        if (!root.PendingWork.TryRemoveActive(entry.Id, out _, out var pendingWithoutEntry))
        {
            var err = new InvalidOperationException($"Work '{entry.Id}' disappeared from active index before execution.");
            return new WorkStepOutcome(TransactionOutcome.Faulted, null, false, false, false, null, null, err.Message);
        }

        return ExecuteWorkCore(
            root,
            entry,
            pendingWithoutEntry,
            isFromBlocked: false,
            successKind,
            baseMicrostep: entry.OrderKey.Microstep,
            nextCurrentMicrostep: Math.Max(root.CurrentMicrostep, entry.OrderKey.Microstep),
            nextSameInstantCount: incrementSameInstantCount ? checked(root.SameInstantWorkCount + 1) : root.SameInstantWorkCount,
            nextAttempt,
            incrementSameInstantCount);
    }

    /// <summary>
    /// 显式重试一条位于阻塞集合中的工作项；成功时原子移除且永不重复成功消费。
    /// </summary>
    internal RecoveryReceipt RetryBlockedWork(WorkId workId)
    {
        var root = _getRoot();
        if (!workId.BelongsTo(_scope))
        {
            return new RecoveryReceipt(
                RecoveryStatus.Faulted,
                workId,
                null,
                null,
                null,
                workId.IsValid ? $"WorkId '{workId}' belongs to another runtime instance." : "WorkId is uninitialized (default).");
        }

        if (!root.PendingWork.TryGetBlocked(workId, out var entry))
        {
            return new RecoveryReceipt(
                RecoveryStatus.NotFound,
                workId,
                null,
                null,
                null,
                $"Work '{workId}' is not currently in the blocked set.");
        }

        var nextAttempt = checked(entry.AttemptCount + 1);

        try
        {
            if (!TransactionSession.VerifyPreconditions(root, entry.Preconditions, out var conflictReason))
            {
                var failed = SettleWorkFailure(
                    root,
                    entry,
                    isFromBlocked: true,
                    TransactionOutcome.Conflict,
                    entry.DefaultRejectionDisposition,
                    conflictReason,
                    fault: null,
                    nextAttempt,
                    incrementSameInstantCount: false);
                return MapWorkStepToRecovery(workId, failed);
            }
        }
        catch (Exception ex)
        {
            var failed = SettleWorkFailure(
                root,
                entry,
                isFromBlocked: true,
                TransactionOutcome.Faulted,
                CommandRejectionDisposition.BlockForRecovery,
                rejection: null,
                ex,
                nextAttempt,
                incrementSameInstantCount: false);
            return MapWorkStepToRecovery(workId, failed);
        }

        root.PendingWork.TryRemoveBlocked(workId, out _, out var pendingWithoutEntry);
        var step = ExecuteWorkCore(
            root,
            entry,
            pendingWithoutEntry,
            isFromBlocked: true,
            CommitKind.WorkExecution,
            baseMicrostep: root.CurrentMicrostep,
            nextCurrentMicrostep: root.CurrentMicrostep,
            nextSameInstantCount: root.SameInstantWorkCount,
            nextAttempt,
            incrementSameInstantCount: false);

        return MapWorkStepToRecovery(workId, step);
    }

    /// <summary>
    /// 在阻塞状态下经显式授权人工单步执行一条标注 <c>AllowManualExecutionWhenBlocked</c> 的活跃修复命令，
    /// 不推进逻辑时间，用于纯确定性状态修复后再调用 <see cref="RetryBlockedWork"/>。
    /// </summary>
    internal RecoveryReceipt ExecuteManualCommandWhenBlocked(WorkId workId)
    {
        var root = _getRoot();
        if (!workId.BelongsTo(_scope))
        {
            return new RecoveryReceipt(
                RecoveryStatus.Faulted,
                workId,
                null,
                null,
                null,
                workId.IsValid ? $"WorkId '{workId}' belongs to another runtime instance." : "WorkId is uninitialized (default).");
        }

        if (!root.PendingWork.TryGetActive(workId, out var entry))
        {
            return new RecoveryReceipt(
                RecoveryStatus.NotFound,
                workId,
                null,
                null,
                null,
                $"Work '{workId}' is not currently in the active pending set.");
        }

        if (!entry.AllowManualExecutionWhenBlocked)
        {
            return new RecoveryReceipt(
                RecoveryStatus.Unauthorized,
                workId,
                null,
                null,
                null,
                $"Command '{entry.Operation}' is not registered with allowManualExecutionWhenBlocked: true.");
        }

        if (entry.OrderKey.EffectiveAt > root.Now)
        {
            return new RecoveryReceipt(
                RecoveryStatus.Faulted,
                workId,
                null,
                null,
                null,
                $"Cannot manually execute future work '{workId}' scheduled at {entry.OrderKey.EffectiveAt} while Now is {root.Now}.");
        }

        var step = ExecuteActiveWork(entry, CommitKind.ManualRecoveryExecution, incrementSameInstantCount: false);
        return MapWorkStepToRecovery(workId, step);
    }

    /// <summary>
    /// 经授权终态处置并从阻塞集合中原子移除一条工作项，记录完整处置原因。
    /// </summary>
    internal RecoveryReceipt DisposeBlockedWork(WorkId workId, string reason)
    {
        var root = _getRoot();
        if (!workId.BelongsTo(_scope))
        {
            return new RecoveryReceipt(
                RecoveryStatus.Faulted,
                workId,
                null,
                null,
                null,
                workId.IsValid ? $"WorkId '{workId}' belongs to another runtime instance." : "WorkId is uninitialized (default).");
        }

        if (!root.PendingWork.TryRemoveBlocked(workId, out _, out var updatedPending))
        {
            return new RecoveryReceipt(
                RecoveryStatus.NotFound,
                workId,
                null,
                null,
                null,
                $"Work '{workId}' is not currently in the blocked set.");
        }

        Revision nextRevision;
        try
        {
            nextRevision = new Revision(checked(root.Revision.Value + 1));
        }
        catch (OverflowException ex)
        {
            var diag = $"Revision overflow while disposing blocked work '{workId}': {ex.Message}";
            _updateHealth(RuntimeStatus.Faulted, diag);
            return new RecoveryReceipt(RecoveryStatus.Faulted, workId, null, null, null, diag);
        }

        var record = new CommitRecord(
            _scope.Id,
            nextRevision,
            root.Now,
            root.Now,
            CommitKind.WorkDisposition,
            causeWorkId: workId,
            ImmutableArray<StateKeyId>.Empty,
            ImmutableArray<WorkId>.Empty,
            ImmutableArray<WorkId>.Empty,
            ImmutableArray<WorkId>.Empty,
            ImmutableArray<WorkId>.Empty,
            ImmutableArray.Create(workId),
            ImmutableArray<CommittedFact>.Empty,
            dispositionReason: reason);

        var nextRoot = new CommitRoot(
            _scope,
            root.Now,
            nextRevision,
            root.CurrentMicrostep,
            root.SameInstantWorkCount,
            root.LastOrderSequence,
            root.State,
            updatedPending,
            ImmutableArray<CommittedFact>.Empty,
            record);

        _publishRoot(nextRoot, record);
        _updateHealth(updatedPending.BlockedCount > 0 ? RuntimeStatus.Blocked : RuntimeStatus.Running, null);

        return new RecoveryReceipt(RecoveryStatus.Succeeded, workId, record, null, null, null);
    }

    /// <summary>
    /// 外部取消一条尚未消费的外部待处理工作项；若工作已消费或来自失败候选，返回未找到且不递增版本。
    /// </summary>
    internal ExternalCancelReceipt CancelExternalWork(WorkId workId)
    {
        var root = _getRoot();
        if (!workId.BelongsTo(_scope))
        {
            return new ExternalCancelReceipt(
                ExternalCancelStatus.Faulted,
                workId,
                null,
                workId.IsValid ? $"WorkId '{workId}' belongs to another runtime instance." : "WorkId is uninitialized (default).");
        }

        if (!root.PendingWork.TryGetActive(workId, out var existing))
        {
            return new ExternalCancelReceipt(
                ExternalCancelStatus.NotFoundOrAlreadySettled,
                workId,
                null,
                $"Work '{workId}' is not present in the active pending index.");
        }

        if (existing.Issuer.Kind != WorkIssuerKind.External)
        {
            return new ExternalCancelReceipt(
                ExternalCancelStatus.Unauthorized,
                workId,
                null,
                $"Work '{workId}' was issued by {existing.Issuer.Kind} and cannot be cancelled via external cancellation.");
        }

        Revision nextRevision;
        try
        {
            nextRevision = new Revision(checked(root.Revision.Value + 1));
        }
        catch (OverflowException ex)
        {
            var diag = $"Revision overflow while cancelling external work '{workId}': {ex.Message}";
            _updateHealth(RuntimeStatus.Faulted, diag);
            return new ExternalCancelReceipt(ExternalCancelStatus.Faulted, workId, null, diag);
        }

        root.PendingWork.TryRemoveActive(workId, out _, out var updatedPending);
        var record = new CommitRecord(
            _scope.Id,
            nextRevision,
            root.Now,
            root.Now,
            CommitKind.WorkCancellation,
            causeWorkId: workId,
            ImmutableArray<StateKeyId>.Empty,
            ImmutableArray<WorkId>.Empty,
            ImmutableArray.Create(workId),
            ImmutableArray<WorkId>.Empty,
            ImmutableArray<WorkId>.Empty,
            ImmutableArray<WorkId>.Empty,
            ImmutableArray<CommittedFact>.Empty);

        var nextRoot = new CommitRoot(
            _scope,
            root.Now,
            nextRevision,
            root.CurrentMicrostep,
            root.SameInstantWorkCount,
            root.LastOrderSequence,
            root.State,
            updatedPending,
            ImmutableArray<CommittedFact>.Empty,
            record);

        _publishRoot(nextRoot, record);
        return new ExternalCancelReceipt(ExternalCancelStatus.Cancelled, workId, record, null);
    }

    /// <summary>
    /// 执行单个正时长区间推进事务 <c>[Now, boundary.Interval.End)</c>：
    /// 阶段 A 依次运行区间权威演化器；阶段 B 仅派发触发器匹配的选择性边界协调器（R05）；
    /// 阶段 C 运行全部全局最终约束与 R06 状态变化路由并原子发布新根。
    /// </summary>
    internal BoundaryStepOutcome ExecuteBoundaryAdvance(BoundaryInfo boundary)
    {
        var root = _getRoot();

        // 1. 构造边界事务会话：effectiveInstant = boundary.Interval.End，baseMicrostep = 0。
        //    因此边界内新安排的同刻后续工作（effectiveAt == End）自动获得 microstep = 1，
        //    严格排在原本已定于 End 的首批到期工作（microstep = 0）之后（见指导 §7.3 第 4 步）。
        TransactionSession session;
        try
        {
            session = new TransactionSession(
                root,
                boundary.Interval.End,
                baseMicrostep: 0,
                causeWorkId: null,
                _router,
                this,
                _finalConstraints,
                _txLimits);
        }
        catch (OverflowException ex)
        {
            var diag = $"Revision overflow while starting boundary advance to {boundary.Interval.End}: {ex.Message}";
            _updateHealth(RuntimeStatus.Faulted, diag);
            var failInfo = new WorkFailureInfo("Overflow", "runtime.revision_overflow", diag, ex.GetType().FullName, root.Revision, root.Now, 1);
            return new BoundaryStepOutcome(AdvanceStatus.Faulted, null, null, failInfo, diag);
        }

        Volatile.Write(ref _activeSession, session);
        var localDispatches = 0L;
        var localSkipped = 0L;

        try
        {
            // 2. 阶段 A：按显式 (Order, RegistrationIndex) 顺序运行全部区间权威演化器。
            foreach (var evolver in _planner.Evolvers)
            {
                var res = session.ExecuteTopLevel(
                    evolver.Participant,
                    ctx => evolver.Handler(ctx, boundary.Interval, boundary));

                if (session.PoisonFault is not null)
                {
                    return MapBoundaryFault(root, session.PoisonFault);
                }

                if (res.IsRejected || session.IsRootRejected)
                {
                    var reason = res.Rejection ?? session.RootRejection
                        ?? new RejectionReason(RejectionCategory.RuleViolation, "evolution.rejected", $"Interval evolver '{evolver.Name}' rejected boundary.");
                    return new BoundaryStepOutcome(AdvanceStatus.Rejected, null, reason, null, reason.Message);
                }
            }

            // 3. 阶段 B：选择性边界协调（R05）—— 仅当 Trigger.Matches(boundary) 为 true 时才调用回调，
            //    未匹配模块零派发开销，并精确累计实际派发与跳过次数供 G06 验证。
            foreach (var coordinator in _planner.Coordinators)
            {
                if (!coordinator.Trigger.Matches(boundary))
                {
                    localSkipped++;
                    continue;
                }

                localDispatches++;
                var res = session.ExecuteTopLevel(
                    coordinator.Participant,
                    ctx => coordinator.Handler(ctx, boundary));

                if (session.PoisonFault is not null)
                {
                    return MapBoundaryFault(root, session.PoisonFault);
                }

                if (res.IsRejected || session.IsRootRejected)
                {
                    var reason = res.Rejection ?? session.RootRejection
                        ?? new RejectionReason(RejectionCategory.RuleViolation, "coordinator.rejected", $"Boundary coordinator '{coordinator.Name}' rejected boundary.");
                    return new BoundaryStepOutcome(AdvanceStatus.Rejected, null, reason, null, reason.Message);
                }
            }

            // 4. 阶段 C：运行完整全局最终约束、求值 R06 状态变化路由并构建新 CommitRoot。
            //    因时间严格前进（End > Now），新根的 CurrentMicrostep 与 SameInstantWorkCount 均重置为 0。
            var built = session.FinalizeRoot(
                CommitKind.TimeAdvance,
                nextCurrentMicrostep: 0,
                nextSameInstantWorkCount: 0,
                preconditions: default,
                isPureTruncationBoundary: boundary.IsPureTruncation,
                boundarySourceTags: boundary.ToDiagnosticTags());

            if (built.Outcome != TransactionOutcome.Committed)
            {
                return built.Outcome switch
                {
                    TransactionOutcome.Rejected => new BoundaryStepOutcome(AdvanceStatus.Rejected, null, built.Rejection, null, built.Diagnostic),
                    TransactionOutcome.BudgetExhausted => new BoundaryStepOutcome(
                        AdvanceStatus.BudgetExhausted,
                        null,
                        null,
                        new WorkFailureInfo("BudgetExhausted", "boundary.budget_exhausted", built.Diagnostic ?? "Boundary transaction budget exhausted.", built.Fault?.GetType().FullName, root.Revision, root.Now, 1),
                        built.Diagnostic),
                    _ => MapBoundaryFault(root, built.Fault ?? new InvalidOperationException(built.Diagnostic ?? "Boundary finalization failed.")),
                };
            }

            // 5. 原子发布新根，并仅在提交成功后更新非权威边界遥测计数（失败回滚不污染统计）。
            _publishRoot(built.NextRoot!, built.Record!);
            Interlocked.Increment(ref _totalBoundariesExecuted);
            Interlocked.Add(ref _totalCoordinatorDispatches, localDispatches);
            Interlocked.Add(ref _totalCoordinatorSkipped, localSkipped);
            RecordBoundarySourceHits(boundary);

            return new BoundaryStepOutcome(AdvanceStatus.Completed, built.Record, null, null, null);
        }
        catch (Exception ex)
        {
            var primary = session.PoisonFault ?? ex;
            return MapBoundaryFault(root, primary);
        }
        finally
        {
            session.CloseSession();
            Volatile.Write(ref _activeSession, null);
        }
    }

    private WorkStepOutcome ExecuteWorkCore(
        CommitRoot root,
        PendingWorkEntry entry,
        PendingWorkIndex pendingWithoutEntry,
        bool isFromBlocked,
        CommitKind successKind,
        long baseMicrostep,
        long nextCurrentMicrostep,
        long nextSameInstantCount,
        int nextAttempt,
        bool incrementSameInstantCount)
    {
        TransactionSession session;
        try
        {
            session = new TransactionSession(
                root,
                root.Now,
                baseMicrostep,
                causeWorkId: entry.Id,
                _router,
                this,
                _finalConstraints,
                _txLimits,
                initialPendingWork: pendingWithoutEntry,
                preConsumedWorkId: entry.Id);
        }
        catch (OverflowException ex)
        {
            // Revision 已达 long.MaxValue，无法再递增版本；保留原 CommitRoot 完好无损并标记 Faulted。
            var diag = $"Revision overflow before executing work '{entry.Id}': {ex.Message}";
            _updateHealth(RuntimeStatus.Faulted, diag);
            var failInfo = new WorkFailureInfo("Overflow", "runtime.revision_overflow", diag, ex.GetType().FullName, root.Revision, root.Now, nextAttempt);
            return new WorkStepOutcome(TransactionOutcome.Faulted, null, false, false, HitRootOverflow: true, null, failInfo, diag);
        }

        Volatile.Write(ref _activeSession, session);
        var effectiveDisposition = entry.DefaultRejectionDisposition;

        try
        {
            var registration = _router.ResolveCommand(entry.Operation);
            var cmdResult = session.ExecuteTopLevel(
                entry.Operation.TargetParticipant,
                ctx => registration.ExecuteFrozen(ctx, entry.FrozenPayload));

            if (cmdResult.DispositionOverride.HasValue)
            {
                effectiveDisposition = cmdResult.DispositionOverride.Value;
            }

            if (session.PoisonFault is not null)
            {
                var outcome = session.PoisonFault is TransactionBudgetExceededException
                    ? TransactionOutcome.BudgetExhausted
                    : TransactionOutcome.Faulted;
                return SettleWorkFailure(root, entry, isFromBlocked, outcome, CommandRejectionDisposition.BlockForRecovery, null, session.PoisonFault, nextAttempt, incrementSameInstantCount);
            }

            if (cmdResult.IsRejected || session.IsRootRejected)
            {
                var reason = cmdResult.Rejection ?? session.RootRejection
                    ?? new RejectionReason(RejectionCategory.RuleViolation, "command.rejected", $"Command '{entry.Operation}' rejected.");
                return SettleWorkFailure(root, entry, isFromBlocked, TransactionOutcome.Rejected, effectiveDisposition, reason, null, nextAttempt, incrementSameInstantCount);
            }

            var built = session.FinalizeRoot(
                successKind,
                nextCurrentMicrostep,
                nextSameInstantCount,
                entry.Preconditions);

            if (built.Outcome != TransactionOutcome.Committed)
            {
                var failureDisposition = built.Outcome is TransactionOutcome.Rejected or TransactionOutcome.Conflict
                    ? effectiveDisposition
                    : CommandRejectionDisposition.BlockForRecovery;

                return SettleWorkFailure(
                    root,
                    entry,
                    isFromBlocked,
                    built.Outcome,
                    failureDisposition,
                    built.Rejection,
                    built.Fault,
                    nextAttempt,
                    incrementSameInstantCount);
            }

            _publishRoot(built.NextRoot!, built.Record!);
            if (isFromBlocked)
            {
                _updateHealth(built.NextRoot!.PendingWork.BlockedCount > 0 ? RuntimeStatus.Blocked : RuntimeStatus.Running, null);
            }

            return new WorkStepOutcome(TransactionOutcome.Committed, built.Record, false, false, false, null, null, null);
        }
        catch (Exception ex)
        {
            var primary = session.PoisonFault ?? ex;
            var outcome = primary is TransactionBudgetExceededException
                ? TransactionOutcome.BudgetExhausted
                : TransactionOutcome.Faulted;
            return SettleWorkFailure(root, entry, isFromBlocked, outcome, CommandRejectionDisposition.BlockForRecovery, null, primary, nextAttempt, incrementSameInstantCount);
        }
        finally
        {
            session.CloseSession();
            Volatile.Write(ref _activeSession, null);
        }
    }

    /// <summary>
    /// 在完整丢弃失败业务草稿之后，按 §5.4 独立原子结算必要工作项（终态消费或保留阻塞）。
    /// </summary>
    private WorkStepOutcome SettleWorkFailure(
        CommitRoot root,
        PendingWorkEntry entry,
        bool isFromBlocked,
        TransactionOutcome outcome,
        CommandRejectionDisposition disposition,
        RejectionReason? rejection,
        Exception? fault,
        int attemptCount,
        bool incrementSameInstantCount)
    {
        Revision nextRevision;
        try
        {
            nextRevision = new Revision(checked(root.Revision.Value + 1));
        }
        catch (OverflowException overflowEx)
        {
            var diag = $"Revision overflow while settling failure of work '{entry.Id}': {overflowEx.Message}";
            _updateHealth(RuntimeStatus.Faulted, diag);
            var overflowInfo = new WorkFailureInfo("Overflow", "runtime.revision_overflow", diag, overflowEx.GetType().FullName, root.Revision, root.Now, attemptCount);
            return new WorkStepOutcome(TransactionOutcome.Faulted, null, false, false, HitRootOverflow: true, rejection, overflowInfo, diag);
        }

        var nextSameInstantCount = incrementSameInstantCount ? checked(root.SameInstantWorkCount + 1) : root.SameInstantWorkCount;

        // 1. 仅当为“正常拒绝或前提冲突”且处理器/注册显式允许 SettleAndConsume 时，
        //    才在完全丢弃业务草稿的前提下执行独立原子结算并移除该工作项。
        if (outcome is TransactionOutcome.Rejected or TransactionOutcome.Conflict
            && disposition == CommandRejectionDisposition.SettleAndConsume)
        {
            PendingWorkIndex updatedPending;
            if (isFromBlocked)
            {
                root.PendingWork.TryRemoveBlocked(entry.Id, out _, out updatedPending);
            }
            else
            {
                root.PendingWork.TryRemoveActive(entry.Id, out _, out updatedPending);
            }

            var reason = rejection ?? new RejectionReason(RejectionCategory.RuleViolation, "command.rejected", "Command rejected and settled.");
            var settleRecord = new CommitRecord(
                _scope.Id,
                nextRevision,
                root.Now,
                root.Now,
                CommitKind.WorkRejectionSettlement,
                causeWorkId: entry.Id,
                ImmutableArray<StateKeyId>.Empty,
                ImmutableArray<WorkId>.Empty,
                ImmutableArray<WorkId>.Empty,
                ImmutableArray.Create(entry.Id),
                ImmutableArray<WorkId>.Empty,
                ImmutableArray<WorkId>.Empty,
                ImmutableArray<CommittedFact>.Empty,
                rejection: reason);

            // 注意：StateStore 与 LastOrderSequence 完全沿用失败前的 root，绝不泄漏任何失败业务草稿修改。
            var settleRoot = new CommitRoot(
                _scope,
                root.Now,
                nextRevision,
                isFromBlocked ? root.CurrentMicrostep : Math.Max(root.CurrentMicrostep, entry.OrderKey.Microstep),
                nextSameInstantCount,
                root.LastOrderSequence,
                root.State,
                updatedPending,
                ImmutableArray<CommittedFact>.Empty,
                settleRecord);

            _publishRoot(settleRoot, settleRecord);
            if (isFromBlocked)
            {
                _updateHealth(updatedPending.BlockedCount > 0 ? RuntimeStatus.Blocked : RuntimeStatus.Running, null);
            }

            return new WorkStepOutcome(outcome, settleRecord, MovedToBlocked: false, SettledRejection: true, HitRootOverflow: false, reason, null, reason.Message);
        }

        // 2. 故障、预算耗尽或需保留恢复的拒绝/冲突：完整丢弃业务草稿，并将工作项原子迁入/更新在阻塞集合中。
        var category = fault is OverflowException
            ? "Overflow"
            : outcome switch
            {
                TransactionOutcome.Rejected => "Rejected",
                TransactionOutcome.Conflict => "Conflict",
                TransactionOutcome.BudgetExhausted => "BudgetExhausted",
                _ => "Fault",
            };

        var code = rejection?.Code
            ?? (fault is TransactionBudgetExceededException bEx
                ? $"budget.{bEx.BudgetKind}"
                : fault is UnauthorizedAccessException
                    ? "security.unauthorized"
                    : fault is OverflowException
                        ? "numeric.overflow"
                        : "runtime.fault");

        var message = rejection?.Message ?? fault?.Message ?? "Work execution failed.";
        var failureInfo = new WorkFailureInfo(
            category,
            code,
            message,
            fault?.GetType().FullName,
            root.Revision,
            root.Now,
            attemptCount);

        var blockedPending = isFromBlocked
            ? root.PendingWork.UpdateBlockedFailure(entry.Id, failureInfo)
            : root.PendingWork.MoveActiveToBlocked(entry.Id, failureInfo);

        var blockRecord = new CommitRecord(
            _scope.Id,
            nextRevision,
            root.Now,
            root.Now,
            CommitKind.WorkFaultBlock,
            causeWorkId: entry.Id,
            ImmutableArray<StateKeyId>.Empty,
            ImmutableArray<WorkId>.Empty,
            ImmutableArray<WorkId>.Empty,
            ImmutableArray<WorkId>.Empty,
            ImmutableArray.Create(entry.Id),
            ImmutableArray<WorkId>.Empty,
            ImmutableArray<CommittedFact>.Empty,
            rejection: rejection,
            failure: failureInfo);

        var blockedRoot = new CommitRoot(
            _scope,
            root.Now,
            nextRevision,
            root.CurrentMicrostep,
            root.SameInstantWorkCount,
            root.LastOrderSequence,
            root.State,
            blockedPending,
            ImmutableArray<CommittedFact>.Empty,
            blockRecord);

        _publishRoot(blockedRoot, blockRecord);
        _updateHealth(RuntimeStatus.Blocked, message);

        return new WorkStepOutcome(outcome, blockRecord, MovedToBlocked: true, SettledRejection: false, HitRootOverflow: false, rejection, failureInfo, message);
    }

    private static BoundaryStepOutcome MapBoundaryFault(CommitRoot root, Exception fault)
    {
        if (fault is TransactionBudgetExceededException bEx)
        {
            var info = new WorkFailureInfo("BudgetExhausted", $"budget.{bEx.BudgetKind}", bEx.Message, bEx.GetType().FullName, root.Revision, root.Now, 1);
            return new BoundaryStepOutcome(AdvanceStatus.BudgetExhausted, null, null, info, bEx.Message);
        }

        var category = fault is OverflowException ? "Overflow" : "Fault";
        var code = fault is OverflowException ? "numeric.overflow" : "boundary.fault";
        var fail = new WorkFailureInfo(category, code, fault.Message, fault.GetType().FullName, root.Revision, root.Now, 1);
        return new BoundaryStepOutcome(AdvanceStatus.Faulted, null, null, fail, fault.Message);
    }

    private static RecoveryReceipt MapWorkStepToRecovery(WorkId workId, WorkStepOutcome step)
    {
        if (step.HitRootOverflow)
        {
            return new RecoveryReceipt(RecoveryStatus.Faulted, workId, step.Record, step.Rejection, step.Failure, step.Diagnostic);
        }

        if (step.Outcome == TransactionOutcome.Committed)
        {
            return new RecoveryReceipt(RecoveryStatus.Succeeded, workId, step.Record, null, null, null);
        }

        if (step.SettledRejection)
        {
            return new RecoveryReceipt(RecoveryStatus.RejectedAndSettled, workId, step.Record, step.Rejection, null, step.Diagnostic);
        }

        return new RecoveryReceipt(RecoveryStatus.StillBlocked, workId, step.Record, step.Rejection, step.Failure, step.Diagnostic);
    }

    private void RecordBoundarySourceHits(BoundaryInfo boundary)
    {
        lock (_sourceTriggerCounts)
        {
            foreach (var source in boundary.Sources)
            {
                if (source.SourceId.HasValue)
                {
                    var id = source.SourceId.Value;
                    _sourceTriggerCounts[id] = _sourceTriggerCounts.TryGetValue(id, out var existing) ? existing + 1 : 1;
                }
            }
        }
    }
}
