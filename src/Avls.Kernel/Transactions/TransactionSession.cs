// ============================================================================
// 模块分层：Layer 1 - Transactions（Avls.Kernel.Transactions）
// 文件职责：实现单次顶层事务的核心协调会话 TransactionSession，统一管理活动帧切换、
//           毒化传染、有界嵌套候选（R02）、局部/最终约束分离（R03）、WorkId/排序分离（R01）、
//           局部前提重验、R06 派生工作原子暂存及新 CommitRoot 构建。
//           本文件不拥有并发写者锁，不直接替换运行时的公开根引用，也不依赖 Messaging/Scheduling。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;

namespace Avls.Kernel.Transactions;

/// <summary>
/// 表示 <see cref="TransactionSession.FinalizeRoot"/> 构建最终提交根时的结果。
/// </summary>
internal readonly record struct TransactionBuildResult(
    TransactionOutcome Outcome,
    CommitRoot? NextRoot,
    CommitRecord? Record,
    RejectionReason? Rejection,
    Exception? Fault,
    string? Diagnostic);

/// <summary>
/// 承载单次短时同步顶层事务全生命周期的内部执行引擎。
/// </summary>
/// <remarks>
/// <para>
/// 线程归属：严格绑定创建它的单逻辑写者线程（<see cref="_ownerThreadId"/>）。
/// 若其他线程持有逃逸上下文并发调用，<see cref="Poison"/> 通过原子 <see cref="Interlocked.CompareExchange{T}(ref T, T, T)"/>
/// 线程安全地记录首个故障，确保顶层事务必定回滚。
/// </para>
/// <para>
/// 生命周期：单次事务内创建、执行参与者/演化/协调器、调用 <see cref="FinalizeRoot"/> 后即废弃；
/// 离开所有回调时活动帧置为 <see langword="null"/>，防止任何逃逸上下文被继续使用。
/// </para>
/// </remarks>
internal sealed class TransactionSession
{
    private readonly ITransactionDispatcher _dispatcher;
    private readonly IWorkSerialIssuer _serialIssuer;
    private readonly ImmutableArray<FinalConstraintEntry> _finalConstraints;
    private readonly TransactionLimits _limits;
    private readonly WorkId? _causeWorkId;
    private readonly int _ownerThreadId;

    /// <summary>顶层私有草稿，仅在最终校验全部通过后用于构造新的 <see cref="CommitRoot"/>。</summary>
    private readonly TransactionDraft _rootDraft;

    /// <summary>当前栈顶唯一允许操作的执行帧；校验/规则求值或事务结束期间为 <see langword="null"/>。</summary>
    private TransactionFrame? _activeFrame;

    /// <summary>单次顶层事务内累计开启的候选尝试总数（不随候选拒绝回滚，防止无限试探循环）。</summary>
    private int _totalCandidateAttempts;

    /// <summary>单调毒化故障字段；一旦非空，当前顶层事务永久禁止提交。</summary>
    private Exception? _poisonFault;

    /// <summary>标记会话是否已完成结束，避免结束后任何延迟回调仍误认其活跃。</summary>
    private volatile bool _closed;

    /// <summary>
    /// 创建新的顶层事务会话，并立即以 <c>checked</c> 方式预计算目标版本号 <see cref="PendingRevision"/>。
    /// </summary>
    /// <exception cref="OverflowException">当基线版本号已达 <see cref="long.MaxValue"/> 无法递增时抛出。</exception>
    internal TransactionSession(
        CommitRoot beforeRoot,
        LogicalInstant effectiveInstant,
        long baseMicrostep,
        WorkId? causeWorkId,
        ITransactionDispatcher dispatcher,
        IWorkSerialIssuer serialIssuer,
        ImmutableArray<FinalConstraintEntry> finalConstraints,
        TransactionLimits limits,
        PendingWorkIndex? initialPendingWork = null,
        WorkId? preConsumedWorkId = null)
    {
        BeforeRoot = beforeRoot;
        PendingRevision = new Revision(checked(beforeRoot.Revision.Value + 1));
        _causeWorkId = causeWorkId;
        _dispatcher = dispatcher;
        _serialIssuer = serialIssuer;
        _finalConstraints = finalConstraints;
        _limits = limits;
        _ownerThreadId = Environment.CurrentManagedThreadId;

        _rootDraft = new TransactionDraft(
            beforeRoot.State,
            initialPendingWork ?? beforeRoot.PendingWork,
            effectiveInstant,
            baseMicrostep,
            beforeRoot.LastOrderSequence);

        if (preConsumedWorkId.HasValue)
        {
            _rootDraft.ConsumedWorkIds = _rootDraft.ConsumedWorkIds.Add(preConsumedWorkId.Value);
        }
    }

    /// <summary>所属运行实例作用域令牌。</summary>
    internal RuntimeScopeToken Scope => BeforeRoot.Scope;

    /// <summary>事务开始时固定的已提交基线根。</summary>
    internal CommitRoot BeforeRoot { get; }

    /// <summary>本次事务若成功将发布的严格递增版本号。</summary>
    internal Revision PendingRevision { get; }

    /// <summary>获取首个毒化故障异常（未毒化时为 <see langword="null"/>）。</summary>
    internal Exception? PoisonFault => Volatile.Read(ref _poisonFault);

    /// <summary>获取顶层草稿是否已被正常拒绝。</summary>
    internal bool IsRootRejected => _rootDraft.IsRejected;

    /// <summary>获取顶层草稿的拒绝原因（若有）。</summary>
    internal RejectionReason? RootRejection => _rootDraft.Rejection;

    /// <summary>
    /// 线程安全地记录首个毒化异常；一旦毒化，即使调用方捕获异常也绝不允许本次事务提交。
    /// </summary>
    internal void Poison(Exception fault)
    {
        Interlocked.CompareExchange(ref _poisonFault, fault, null);
    }

    /// <summary>
    /// 永久关闭会话，使任何逃逸的 <see cref="TransactionContext"/> 失效。
    /// </summary>
    internal void CloseSession()
    {
        _closed = true;
        _activeFrame = null;
    }

    /// <summary>
    /// 在顶层草稿中以指定参与者身份执行一段同步回调（供命令处理器、演化器与边界协调器调用）。
    /// </summary>
    internal T ExecuteTopLevel<T>(ParticipantId participant, Func<TransactionContext, T> body)
    {
        EnsureSessionHealthyForTopLevel();
        var frame = new TransactionFrame(participant, _rootDraft, callDepth: 1, candidateDepth: 0);
        var context = new TransactionContext(this, frame);
        var previous = _activeFrame;
        _activeFrame = frame;
        try
        {
            return body(context);
        }
        catch (Exception ex)
        {
            Poison(ex);
            throw;
        }
        finally
        {
            _activeFrame = previous;
        }
    }

    /// <summary>
    /// 校验一组局部状态版本前提是否与 <see cref="BeforeRoot"/> 精确匹配。
    /// </summary>
    internal static bool VerifyPreconditions(
        CommitRoot beforeRoot,
        ImmutableArray<StatePrecondition> preconditions,
        out RejectionReason? conflictReason)
    {
        if (preconditions.IsDefaultOrEmpty)
        {
            conflictReason = null;
            return true;
        }

        foreach (var pre in preconditions)
        {
            if (!pre.Key.BelongsTo(beforeRoot.Scope))
            {
                throw new InvalidOperationException(
                    $"StatePrecondition references invalid or foreign state key '{pre.Key}'.");
            }

            var exists = beforeRoot.State.TryGetLastWriteRevision(pre.Key, reader: null, out var actual);
            if (!exists || actual != pre.ExpectedRevision)
            {
                conflictReason = new RejectionReason(
                    RejectionCategory.PreconditionConflict,
                    "state.precondition_mismatch",
                    $"State '{pre.Key}' expected revision {pre.ExpectedRevision}, actual {(exists ? actual.ToString() : "<missing>")}.");
                return false;
            }
        }

        conflictReason = null;
        return true;
    }

    /// <summary>
    /// 校验活动帧、线程归属、未关闭与未毒化状态；违规时立即毒化会话并抛出异常。
    /// </summary>
    private void GuardRead(TransactionFrame frame)
    {
        if (_closed
            || Environment.CurrentManagedThreadId != _ownerThreadId
            || !ReferenceEquals(_activeFrame, frame))
        {
            var error = new InvalidOperationException(
                "TransactionContext is not the active execution frame, has already expired, or was accessed from another thread.");
            Poison(error);
            throw error;
        }

        var existingFault = PoisonFault;
        if (existingFault is not null)
        {
            throw new InvalidOperationException("Transaction session has been poisoned by an earlier fault.", existingFault);
        }
    }

    /// <summary>
    /// 在 <see cref="GuardRead"/> 基础上额外校验当前草稿尚未因直接参与者拒绝而处于脏/拒绝态。
    /// </summary>
    private void GuardMutate(TransactionFrame frame)
    {
        GuardRead(frame);
        if (frame.Draft.IsRejected)
        {
            var error = new InvalidOperationException(
                $"Cannot mutate or invoke further operations in a transaction scope already rejected with {frame.Draft.Rejection}. " +
                "Use TryCandidate to isolate recoverable rejection attempts.");
            Poison(error);
            throw error;
        }
    }

    private void EnsureSessionHealthyForTopLevel()
    {
        if (_closed || Environment.CurrentManagedThreadId != _ownerThreadId)
        {
            throw new InvalidOperationException("TransactionSession is closed or invoked from the wrong thread.");
        }

        var fault = PoisonFault;
        if (fault is not null)
        {
            throw new InvalidOperationException("TransactionSession is already poisoned.", fault);
        }
    }

    internal T ReadBefore<T>(TransactionFrame frame, StateKey<T> key)
    {
        GuardRead(frame);
        try
        {
            return BeforeRoot.State.Read(key, frame.Participant);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            Poison(ex);
            throw;
        }
    }

    internal bool TryReadBefore<T>(TransactionFrame frame, StateKey<T> key, out T value, out Revision lastWriteRevision)
    {
        GuardRead(frame);
        try
        {
            return BeforeRoot.State.TryRead(key, frame.Participant, out value, out lastWriteRevision);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            Poison(ex);
            throw;
        }
    }

    internal Revision GetBeforeRevision<T>(TransactionFrame frame, StateKey<T> key)
    {
        GuardRead(frame);
        try
        {
            if (!BeforeRoot.State.TryGetLastWriteRevision(key.Id, frame.Participant, out var rev))
            {
                throw new KeyNotFoundException($"State '{key}' has not been initialized in Before snapshot.");
            }

            return rev;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            Poison(ex);
            throw;
        }
    }

    internal T ReadCurrent<T>(TransactionFrame frame, StateKey<T> key)
    {
        GuardRead(frame);
        try
        {
            return frame.Draft.CurrentState.Read(key, frame.Participant);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            Poison(ex);
            throw;
        }
    }

    internal bool TryReadCurrent<T>(TransactionFrame frame, StateKey<T> key, out T value, out Revision lastWriteRevision)
    {
        GuardRead(frame);
        try
        {
            return frame.Draft.CurrentState.TryRead(key, frame.Participant, out value, out lastWriteRevision);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            Poison(ex);
            throw;
        }
    }

    internal Revision GetCurrentRevision<T>(TransactionFrame frame, StateKey<T> key)
    {
        GuardRead(frame);
        try
        {
            if (!frame.Draft.CurrentState.TryGetLastWriteRevision(key.Id, frame.Participant, out var rev))
            {
                throw new KeyNotFoundException($"State '{key}' has not been initialized in Current draft.");
            }

            return rev;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            Poison(ex);
            throw;
        }
    }

    internal void Write<T>(TransactionFrame frame, StateKey<T> key, T value)
    {
        GuardMutate(frame);
        try
        {
            // 1. 通过 StateStore.WithWrite 校验键归属、准确类型、唯一写入者所有权并完成值冻结。
            //    一旦越权或编码失败，先毒化顶层事务再抛出，避免调用方吞掉异常提交脏草稿。
            var nextState = frame.Draft.CurrentState.WithWrite(key, value, PendingRevision, frame.Participant);

            // 2. 更新当前帧草稿状态并记录显式写入槽位（同值写入亦计入 WrittenSlots 与 LastWriteRevision）。
            frame.Draft.CurrentState = nextState;
            frame.Draft.WrittenSlots = frame.Draft.WrittenSlots.Add(key.SlotIndex);
        }
        catch (Exception ex)
        {
            Poison(ex);
            throw;
        }
    }

    internal bool CancelWork(TransactionFrame frame, WorkId workId)
    {
        GuardMutate(frame);
        try
        {
            // 1. 严格校验 WorkId 必须有效且属于本运行实例；伪造、default 或跨实例句柄一律毒化拒绝。
            if (!workId.BelongsTo(Scope))
            {
                throw new InvalidOperationException(
                    workId.IsValid
                        ? $"WorkId '{workId}' belongs to a different runtime instance ({workId.RuntimeId})."
                        : "WorkId is uninitialized (default).");
            }

            // 2. 在当前草稿的活跃索引中查找完整 WorkId（含永不复用的 IssuanceSerial）。
            //    若工作来自被拒候选、已消费、已取消或已阻塞，直接返回 false，绝不误命中后续新项（R01）。
            if (!frame.Draft.PendingWork.TryGetActive(workId, out var existing))
            {
                return false;
            }

            // 3. 校验最小取消权限：事务内仅允许原发行参与者取消自己安排的工作。
            if (existing.Issuer.Kind != WorkIssuerKind.Participant || !existing.Issuer.Participant.Equals(frame.Participant))
            {
                throw new UnauthorizedAccessException(
                    $"Participant '{frame.Participant}' is not authorized to cancel work '{workId}' issued by {existing.Issuer.Kind}.");
            }

            // 4. 从持久化双索引中原子移除并记入取消日志；若外层候选稍后回滚，该取消也会完整撤销。
            frame.Draft.PendingWork.TryRemoveActive(workId, out _, out var updatedIndex);
            frame.Draft.PendingWork = updatedIndex;
            frame.Draft.CancelledWorkIds = frame.Draft.CancelledWorkIds.Add(workId);
            return true;
        }
        catch (Exception ex)
        {
            Poison(ex);
            throw;
        }
    }

    internal bool InvokeParticipant(
        TransactionFrame callerFrame,
        OperationToken operation,
        object? frozenRequest,
        out object? frozenResult,
        out RejectionReason? rejection)
    {
        GuardMutate(callerFrame);
        try
        {
            // 1. 先检查同步调用深度预算，防止 A -> B -> A 环路触发 StackOverflowException。
            var nextDepth = checked(callerFrame.CallDepth + 1);
            if (nextDepth > _limits.MaxParticipantCallDepth)
            {
                throw new TransactionBudgetExceededException(
                    "MaxParticipantCallDepth",
                    _limits.MaxParticipantCallDepth,
                    $"Participant invocation depth {nextDepth} exceeds limit {_limits.MaxParticipantCallDepth}.");
            }

            // 2. 通过窄调度器校验目标操作归属与显式调用白名单，并在切换后的受限子帧中执行目标参与者。
            //    子帧共享 callerFrame.Draft（不开启独立事务）；父帧在执行期间暂停，返回/异常时在 finally 恢复。
            var accepted = _dispatcher.InvokeParticipant(
                operation,
                callerFrame.Participant,
                frozenRequest,
                (targetParticipant, targetAction) =>
                {
                    var childFrame = new TransactionFrame(targetParticipant, callerFrame.Draft, nextDepth, callerFrame.CandidateDepth);
                    var childCtx = new TransactionContext(this, childFrame);
                    _activeFrame = childFrame;
                    try
                    {
                        var outcome = targetAction(childCtx);
                        if (PoisonFault is not null)
                        {
                            throw new InvalidOperationException("Transaction was poisoned during participant invocation.", PoisonFault);
                        }

                        return outcome;
                    }
                    finally
                    {
                        // 无论正常返回还是抛出异常，必须恢复调用方帧上下文。
                        _activeFrame = callerFrame;
                    }
                },
                out frozenResult,
                out rejection);

            // 3. 若被调参与者正常拒绝，立即将当前草稿标记为拒绝态，
            //    防止被调方拒绝前的局部写入被忽略后溜进提交；若调用方希望回退试探，必须显式使用 TryCandidate。
            if (!accepted)
            {
                var reason = rejection ?? new RejectionReason(RejectionCategory.RuleViolation, "participant.rejected", "Participant rejected invocation.");
                rejection = reason;
                callerFrame.Draft.MarkRejected(reason);
            }

            return accepted;
        }
        catch (Exception ex)
        {
            Poison(ex);
            throw;
        }
    }

    internal WorkId Defer(
        TransactionFrame frame,
        OperationToken command,
        object? frozenPayload,
        LogicalInstant? effectiveAt,
        ImmutableArray<StatePrecondition> preconditions)
    {
        GuardMutate(frame);
        try
        {
            // 1. 校验目标命令归属及当前参与者的内部延迟安排权限。
            _dispatcher.AuthorizeDeferredCommand(command, frame.Participant, out var defaultDisposition, out var allowManualWhenBlocked);

            // 2. 校验逻辑生效时刻不得早于当前草稿时刻（单时间轴不倒退，不变量 I08）。
            var targetTime = effectiveAt ?? frame.Draft.Now;
            if (targetTime < frame.Draft.Now)
            {
                throw new InvalidOperationException(
                    $"Cannot defer command '{command}' into the past (target={targetTime}, now={frame.Draft.Now}).");
            }

            // 3. 校验局部状态版本前提归属本运行实例。
            if (!preconditions.IsDefaultOrEmpty)
            {
                foreach (var pre in preconditions)
                {
                    if (!pre.Key.BelongsTo(Scope))
                    {
                        throw new InvalidOperationException($"StatePrecondition key '{pre.Key}' is invalid or belongs to another runtime.");
                    }
                }
            }

            // 4. 先校验单事务派生工作上限与总待处理容量（活跃 + 阻塞 <= MaxPendingWork），
            //    再推进排序序号与永不复用发行序号；超限时毒化并回滚，绝不静默丢弃必要工作。
            var nextDerivedCount = checked(frame.Draft.DerivedWorkCount + 1);
            if (nextDerivedCount > _limits.MaxDerivedWorkPerTransaction)
            {
                throw new TransactionBudgetExceededException(
                    "MaxDerivedWorkPerTransaction",
                    _limits.MaxDerivedWorkPerTransaction,
                    $"Derived work count {nextDerivedCount} exceeds per-transaction limit {_limits.MaxDerivedWorkPerTransaction}.");
            }

            if (frame.Draft.PendingWork.TotalCount >= _limits.MaxPendingWork)
            {
                throw new TransactionBudgetExceededException(
                    "MaxPendingWork",
                    _limits.MaxPendingWork,
                    $"Pending work capacity {_limits.MaxPendingWork} reached; cannot defer '{command}'.");
            }

            // 5. 计算逻辑排序键（可随候选回滚）与微步骤：
            //    同刻后续命令延迟执行 checked(BaseMicrostep + 1)（不得抢占当前批次，且不阻塞无派生的极值工作项）；
            //    未来命令从 microstep 0 起算。
            var nextOrderSeq = checked(frame.Draft.LastOrderSequence + 1);
            var microstep = targetTime == frame.Draft.Now ? frame.Draft.ComputeFollowUpMicrostep() : 0;
            var orderKey = new WorkOrderKey(targetTime, microstep, nextOrderSeq);

            // 6. 从草稿外的单调发行器签发永不复用的 WorkId（R01：即使本候选随后被拒绝，此序号也永久作废）。
            var workId = new WorkId(Scope, _serialIssuer.IssueNextSerial());

            var entry = new PendingWorkEntry(
                workId,
                command,
                frozenPayload,
                orderKey,
                _causeWorkId,
                WorkIssuer.FromParticipant(frame.Participant),
                preconditions.IsDefault ? ImmutableArray<StatePrecondition>.Empty : preconditions,
                defaultDisposition,
                allowManualWhenBlocked);

            frame.Draft.PendingWork = frame.Draft.PendingWork.AddActive(entry);
            frame.Draft.LastOrderSequence = nextOrderSeq;
            frame.Draft.DerivedWorkCount = nextDerivedCount;
            frame.Draft.ScheduledWorkIds = frame.Draft.ScheduledWorkIds.Add(workId);
            return workId;
        }
        catch (Exception ex)
        {
            Poison(ex);
            throw;
        }
    }

    internal void RecordFact(TransactionFrame frame, int factKeyIndex, object? frozenPayload)
    {
        GuardMutate(frame);
        try
        {
            // 1. 校验单事务事实记录上限，防止失控回调耗尽内存。
            var nextCount = checked(frame.Draft.StagedFacts.Count + 1);
            if (nextCount > _limits.MaxFactsPerTransaction)
            {
                throw new TransactionBudgetExceededException(
                    "MaxFactsPerTransaction",
                    _limits.MaxFactsPerTransaction,
                    $"Staged facts count {nextCount} exceeds per-transaction limit {_limits.MaxFactsPerTransaction}.");
            }

            // 2. 校验当前参与者是否为该 FactKey 的唯一授权签发者，并将已冻结事实暂存到草稿。
            _dispatcher.AuthorizeFact(factKeyIndex, frame.Participant, out var ns, out var name, out var isolation);
            frame.Draft.StagedFacts = frame.Draft.StagedFacts.Add(
                new StagedFact(factKeyIndex, ns, name, frame.Participant, frozenPayload, isolation));
        }
        catch (Exception ex)
        {
            Poison(ex);
            throw;
        }
    }

    internal object? ExecuteQuery(TransactionFrame frame, int queryKeyIndex, bool useCurrent, object? frozenRequest)
    {
        GuardRead(frame);
        // 查询期间暂停活动事务帧，防止查询处理器通过捕获的 TransactionContext 偷写状态。
        var store = useCurrent ? frame.Draft.CurrentState : BeforeRoot.State;
        var instant = useCurrent ? frame.Draft.Now : BeforeRoot.Now;
        var revision = useCurrent ? PendingRevision : BeforeRoot.Revision;
        var view = new ScopedReadOnlyStateView(store, instant, revision, frame.Participant, _ownerThreadId, Poison);
        _activeFrame = null;
        try
        {
            return _dispatcher.ExecuteQuery(queryKeyIndex, view, frozenRequest);
        }
        catch (Exception ex)
        {
            Poison(ex);
            throw;
        }
        finally
        {
            view.Invalidate();
            _activeFrame = frame;
        }
    }

    internal CandidateResult<TResult> TryCandidate<TResult>(
        TransactionFrame parentFrame,
        CandidateValidationMode mode,
        Func<TransactionContext, ParticipantResult<TResult>> action,
        IValueCodec<TResult>? resultCodec,
        LocalCandidateValidator? localValidator)
    {
        ArgumentNullException.ThrowIfNull(action);
        GuardMutate(parentFrame);

        try
        {
            // 1. 先检查返回类型隔离策略（无 codec 时强制执行 DirectValueSafety 证明），
            //    防止候选返回值把可变引用泄漏到父作用域。
            var resultIsolation = resultCodec is null
                ? ValueSlotIsolation<TResult>.CreateDirect(allowNull: false)
                : ValueSlotIsolation<TResult>.CreateCodec(resultCodec, allowNull: false);

            // 2. 检查候选嵌套深度与单事务累计尝试次数预算（后者不随拒绝回滚，阻止无限试探循环，对应 R02）。
            var nextCandidateDepth = checked(parentFrame.CandidateDepth + 1);
            if (nextCandidateDepth > _limits.MaxCandidateDepth)
            {
                throw new TransactionBudgetExceededException(
                    "MaxCandidateDepth",
                    _limits.MaxCandidateDepth,
                    $"Candidate nesting depth {nextCandidateDepth} exceeds limit {_limits.MaxCandidateDepth}.");
            }

            var nextAttempts = checked(_totalCandidateAttempts + 1);
            if (nextAttempts > _limits.MaxCandidateAttemptsPerTransaction)
            {
                throw new TransactionBudgetExceededException(
                    "MaxCandidateAttemptsPerTransaction",
                    _limits.MaxCandidateAttemptsPerTransaction,
                    $"Total candidate attempts {nextAttempts} exceeds per-transaction limit {_limits.MaxCandidateAttemptsPerTransaction}.");
            }

            _totalCandidateAttempts = nextAttempts;

            // 3. 在 O(1) 内以直接父草稿为基线派生隔离的子草稿，并暂停父帧（捕获父上下文访问将触发毒化）。
            var childDraft = parentFrame.Draft.CreateChild();
            var childFrame = new TransactionFrame(parentFrame.Participant, childDraft, parentFrame.CallDepth, nextCandidateDepth);
            var childCtx = new TransactionContext(this, childFrame);

            ParticipantResult<TResult> decision;
            _activeFrame = childFrame;
            try
            {
                decision = action(childCtx);
            }
            finally
            {
                _activeFrame = parentFrame;
            }

            // 4. 若子候选执行过程中触发了任何毒化故障（例如父帧逃逸、跨 Owner 写、预算超限），
            //    立即中止并向上传播，严禁伪装为普通拒绝。
            if (PoisonFault is not null)
            {
                throw new InvalidOperationException("Candidate execution poisoned the transaction session.", PoisonFault);
            }

            // 5. 若子草稿已被直接调用的参与者拒绝，或回调主动返回拒绝，直接丢弃子草稿。
            //    状态、待处理工作、取消记录、事实及 OrderSequence 全部保持父草稿原状；已发行的 WorkId 永久作废。
            if (decision.IsRejected)
            {
                return CandidateResult<TResult>.Rejected(decision.Rejection!.Value);
            }

            if (childDraft.IsRejected)
            {
                return CandidateResult<TResult>.Rejected(childDraft.Rejection!.Value);
            }

            // 6. 冻结并重新物化暂存返回值，确保候选内部保留的引用修改不会影响调用方拿到的结果。
            var frozenResult = resultIsolation.Freeze(decision.Value);

            // 7. 按 R03 模式执行校验：Local 仅执行可选局部校验器；Full 额外运行全部全局最终约束。
            var validation = ValidateDraft(childDraft, localValidator, runFinalConstraints: mode == CandidateValidationMode.Full, resumeFrame: parentFrame);
            if (!validation.IsValid)
            {
                return CandidateResult<TResult>.Rejected(validation.Reason!.Value);
            }

            // 8. 校验通过后仅合并到直接父草稿（不对外发布；若外层候选随后拒绝，本次合并会一并撤销）。
            parentFrame.Draft.AdoptChild(childDraft);
            var isolatedResult = resultIsolation.Materialize(frozenResult);
            return CandidateResult<TResult>.Accepted(isolatedResult);
        }
        catch (Exception ex)
        {
            Poison(ex);
            throw;
        }
    }

    /// <summary>
    /// 在暂停所有活动事务帧的条件下，对指定草稿运行可选局部校验器与（可选）全部全局最终约束。
    /// </summary>
    private ValidationResult ValidateDraft(
        TransactionDraft draft,
        LocalCandidateValidator? localValidator,
        bool runFinalConstraints,
        TransactionFrame? resumeFrame)
    {
        if (localValidator is null && (!runFinalConstraints || _finalConstraints.IsEmpty))
        {
            return ValidationResult.Valid;
        }

        var view = new TransactionValidationView(
            Scope,
            BeforeRoot.State,
            BeforeRoot.Now,
            BeforeRoot.Revision,
            draft.CurrentState,
            draft.Now,
            PendingRevision,
            draft.WrittenSlots,
            _ownerThreadId,
            Poison);

        _activeFrame = null;
        try
        {
            if (localValidator is not null)
            {
                var localRes = localValidator(view);
                if (PoisonFault is not null)
                {
                    throw new InvalidOperationException("Transaction poisoned during local candidate validation.", PoisonFault);
                }

                if (!localRes.IsValid)
                {
                    return ValidationResult.Reject(
                        localRes.Reason ?? new RejectionReason(RejectionCategory.ConstraintViolation, "candidate.local_rejected", "Local candidate validator rejected draft."));
                }
            }

            if (runFinalConstraints)
            {
                // 按 (Order, RegistrationIndex) 确定性顺序执行全部最终约束。
                foreach (var entry in _finalConstraints)
                {
                    var res = entry.Handler(view);
                    if (PoisonFault is not null)
                    {
                        throw new InvalidOperationException($"Transaction poisoned during final constraint '{entry.Name}'.", PoisonFault);
                    }

                    if (!res.IsValid)
                    {
                        return ValidationResult.Reject(
                            res.Reason ?? new RejectionReason(RejectionCategory.ConstraintViolation, $"constraint.{entry.Name}", $"Final constraint '{entry.Name}' rejected draft."));
                    }
                }
            }

            return ValidationResult.Valid;
        }
        catch (Exception ex)
        {
            Poison(ex);
            throw;
        }
        finally
        {
            view.Invalidate();
            _activeFrame = resumeFrame;
        }
    }

    /// <summary>
    /// 在运行时初始化（Revision 0）阶段无条件执行全部全局最终约束（见指导 §5.3）。
    /// </summary>
    internal static void ValidateInitialState(
        CommitRoot initialRoot,
        ImmutableArray<FinalConstraintEntry> finalConstraints)
    {
        if (finalConstraints.IsEmpty)
        {
            return;
        }

        var view = new TransactionValidationView(
            initialRoot.Scope,
            initialRoot.State,
            initialRoot.Now,
            initialRoot.Revision,
            initialRoot.State,
            initialRoot.Now,
            initialRoot.Revision,
            ImmutableSortedSet<int>.Empty,
            Environment.CurrentManagedThreadId,
            onViolation: null);

        try
        {
            foreach (var entry in finalConstraints)
            {
                var res = entry.Handler(view);
                if (!res.IsValid)
                {
                    throw new InvalidOperationException(
                        $"Initial runtime state violated final constraint '{entry.Name}': {res.Reason}.");
                }
            }
        }
        finally
        {
            view.Invalidate();
        }
    }

    /// <summary>
    /// 完成顶层提交前的最终校验、R06 状态变化路由派生、事实坐标分配与新 <see cref="CommitRoot"/> 构造。
    /// </summary>
    /// <remarks>
    /// 本方法绝不修改运行时对外暴露的当前根引用；真正原子发布由单逻辑写者（<c>Runtime</c>）统一执行。
    /// </remarks>
    internal TransactionBuildResult FinalizeRoot(
        CommitKind kind,
        long nextCurrentMicrostep,
        long nextSameInstantWorkCount,
        ImmutableArray<StatePrecondition> preconditions = default,
        bool isPureTruncationBoundary = false,
        ImmutableArray<string> boundarySourceTags = default)
    {
        try
        {
            // 1. 先检查会话是否已被任何越权、异常、逃逸或预算超限毒化。
            var fault = PoisonFault;
            if (fault is not null)
            {
                var outcome = fault is TransactionBudgetExceededException
                    ? TransactionOutcome.BudgetExhausted
                    : TransactionOutcome.Faulted;
                return new TransactionBuildResult(outcome, null, null, null, fault, fault.Message);
            }

            // 2. 若顶层草稿已被直接调用的参与者标记拒绝，拒绝提交并完整放弃草稿。
            if (_rootDraft.IsRejected)
            {
                return new TransactionBuildResult(
                    TransactionOutcome.Rejected,
                    null,
                    null,
                    _rootDraft.Rejection,
                    null,
                    _rootDraft.Rejection?.Message);
            }

            // 3. 最终提交前再次验证局部状态版本前提（不变量：禁止应用过时前提变更）。
            if (!VerifyPreconditions(BeforeRoot, preconditions, out var conflictReason))
            {
                return new TransactionBuildResult(
                    TransactionOutcome.Conflict,
                    null,
                    null,
                    conflictReason,
                    null,
                    conflictReason?.Message);
            }

            // 4. 无条件运行全部全局最终约束（即使所有候选曾使用 Local 模式，此处也强制收口，对应 R03）。
            var constraintResult = ValidateDraft(_rootDraft, localValidator: null, runFinalConstraints: true, resumeFrame: null);
            if (!constraintResult.IsValid)
            {
                return new TransactionBuildResult(
                    TransactionOutcome.Rejected,
                    null,
                    null,
                    constraintResult.Reason,
                    null,
                    constraintResult.Reason?.Message);
            }

            // 5. 仅在全局最终约束通过后，基于稳定的显式已写状态集合求值 R06 状态变化路由规则。
            //    这样规则永远只观察合法的 Current 状态，且若约束失败不会浪费 WorkId 发行序号。
            //    规则产生的必要后续工作与本事务写入共享同一原子提交/回滚边界；容量不足则整体失败，不静默丢弃。
            if (!_rootDraft.WrittenSlots.IsEmpty)
            {
                var ruleView = new TransactionValidationView(
                    Scope,
                    BeforeRoot.State,
                    BeforeRoot.Now,
                    BeforeRoot.Revision,
                    _rootDraft.CurrentState,
                    _rootDraft.Now,
                    PendingRevision,
                    _rootDraft.WrittenSlots,
                    _ownerThreadId,
                    Poison);

                ImmutableArray<DerivedWorkSpec> derivedSpecs;
                _activeFrame = null;
                try
                {
                    derivedSpecs = _dispatcher.EvaluateStateChangeRules(_rootDraft.WrittenSlots, ruleView);
                }
                finally
                {
                    ruleView.Invalidate();
                }

                if (PoisonFault is not null)
                {
                    var pf = PoisonFault;
                    return new TransactionBuildResult(TransactionOutcome.Faulted, null, null, null, pf, pf.Message);
                }

                foreach (var spec in derivedSpecs)
                {
                    var nextDerivedCount = checked(_rootDraft.DerivedWorkCount + 1);
                    if (nextDerivedCount > _limits.MaxDerivedWorkPerTransaction)
                    {
                        var budgetEx = new TransactionBudgetExceededException(
                            "MaxDerivedWorkPerTransaction",
                            _limits.MaxDerivedWorkPerTransaction,
                            $"State-change rule #{spec.RuleIndex} exceeded per-transaction derived work limit {_limits.MaxDerivedWorkPerTransaction}.");
                        Poison(budgetEx);
                        return new TransactionBuildResult(TransactionOutcome.BudgetExhausted, null, null, null, budgetEx, budgetEx.Message);
                    }

                    if (_rootDraft.PendingWork.TotalCount >= _limits.MaxPendingWork)
                    {
                        var capEx = new TransactionBudgetExceededException(
                            "MaxPendingWork",
                            _limits.MaxPendingWork,
                            $"State-change rule #{spec.RuleIndex} reached pending work capacity {_limits.MaxPendingWork}; transaction rolled back without dropping derived work.");
                        Poison(capEx);
                        return new TransactionBuildResult(TransactionOutcome.BudgetExhausted, null, null, null, capEx, capEx.Message);
                    }

                    var nextOrderSeq = checked(_rootDraft.LastOrderSequence + 1);
                    var followUpMicrostep = _rootDraft.ComputeFollowUpMicrostep();
                    var orderKey = new WorkOrderKey(_rootDraft.Now, followUpMicrostep, nextOrderSeq);
                    var workId = new WorkId(Scope, _serialIssuer.IssueNextSerial());

                    var entry = new PendingWorkEntry(
                        workId,
                        spec.TargetCommand,
                        spec.FrozenPayload,
                        orderKey,
                        _causeWorkId,
                        WorkIssuer.FromStateChangeRule(spec.RuleIndex),
                        ImmutableArray<StatePrecondition>.Empty,
                        spec.DefaultRejectionDisposition,
                        spec.AllowManualExecutionWhenBlocked);

                    _rootDraft.PendingWork = _rootDraft.PendingWork.AddActive(entry);
                    _rootDraft.LastOrderSequence = nextOrderSeq;
                    _rootDraft.DerivedWorkCount = nextDerivedCount;
                    _rootDraft.ScheduledWorkIds = _rootDraft.ScheduledWorkIds.Add(workId);
                }
            }

            // 6. 为本次提交暂存的全部事实赋予确定性坐标 (RuntimeId, PendingRevision, ordinal)。
            ImmutableArray<CommittedFact> committedFacts;
            if (_rootDraft.StagedFacts.IsEmpty)
            {
                committedFacts = ImmutableArray<CommittedFact>.Empty;
            }
            else
            {
                var factBuilder = ImmutableArray.CreateBuilder<CommittedFact>(_rootDraft.StagedFacts.Count);
                for (var i = 0; i < _rootDraft.StagedFacts.Count; i++)
                {
                    factBuilder.Add(_rootDraft.StagedFacts[i].ToCommitted(Scope.Id, PendingRevision, i));
                }

                committedFacts = factBuilder.MoveToImmutable();
            }

            // 7. 构造有序已写状态键列表、统一 CommitRecord 与全新不可变 CommitRoot。
            ImmutableArray<StateKeyId> writtenKeys;
            if (_rootDraft.WrittenSlots.IsEmpty)
            {
                writtenKeys = ImmutableArray<StateKeyId>.Empty;
            }
            else
            {
                var keyBuilder = ImmutableArray.CreateBuilder<StateKeyId>(_rootDraft.WrittenSlots.Count);
                foreach (var slot in _rootDraft.WrittenSlots)
                {
                    keyBuilder.Add(_rootDraft.CurrentState.Registry.GetByIndex(slot).KeyId);
                }

                writtenKeys = keyBuilder.MoveToImmutable();
            }

            var record = new CommitRecord(
                Scope.Id,
                PendingRevision,
                BeforeRoot.Now,
                _rootDraft.Now,
                kind,
                _causeWorkId,
                writtenKeys,
                _rootDraft.ScheduledWorkIds.ToImmutableArray(),
                _rootDraft.CancelledWorkIds.ToImmutableArray(),
                _rootDraft.ConsumedWorkIds.ToImmutableArray(),
                ImmutableArray<WorkId>.Empty,
                ImmutableArray<WorkId>.Empty,
                committedFacts,
                isPureTruncationBoundary: isPureTruncationBoundary,
                boundarySourceTags: boundarySourceTags);

            var nextRoot = new CommitRoot(
                Scope,
                _rootDraft.Now,
                PendingRevision,
                nextCurrentMicrostep,
                nextSameInstantWorkCount,
                _rootDraft.LastOrderSequence,
                _rootDraft.CurrentState,
                _rootDraft.PendingWork,
                committedFacts,
                record);

            return new TransactionBuildResult(TransactionOutcome.Committed, nextRoot, record, null, null, null);
        }
        catch (TransactionBudgetExceededException budgetEx)
        {
            Poison(budgetEx);
            return new TransactionBuildResult(TransactionOutcome.BudgetExhausted, null, null, null, budgetEx, budgetEx.Message);
        }
        catch (Exception ex)
        {
            Poison(ex);
            return new TransactionBuildResult(TransactionOutcome.Faulted, null, null, null, ex, ex.Message);
        }
        finally
        {
            CloseSession();
        }
    }
}
