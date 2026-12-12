// ============================================================================
// 模块分层：K0 - Foundation.Transactions（Avls.Kernel.Foundation.Transactions）
// 文件职责：实现单次顶层事务会话 TransactionSession（含内部帧栈管理、StageSchedule、
//           投毒故障优先于业务拒绝的 FinalizeRoot 裁决及可消费拒绝结算根构造）。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Foundation.Transactions;

/// <summary>
/// 由运行时执行层实现的工作序列身份签发接口；所分配的 <see cref="WorkId"/> 永不因回滚或取消而复用。
/// </summary>
internal interface IWorkSerialIssuer
{
    /// <summary>分配下一个单调递增且作用域绑定的唯一 <see cref="WorkId"/>。</summary>
    WorkId AllocateWorkId();
}

/// <summary>
/// 由 K1 执行层实现的活跃回调作用域追踪接口，用于在当前线程进入/退出事务、演化、预测、约束、
/// 查询或可用性谓词回调时登记重入投毒防线，同时避免 K0 反向依赖 K1。
/// </summary>
internal interface ICallbackScopeTracker
{
    /// <summary>在当前线程压入活跃回调违规处理器。</summary>
    void PushScope(Action<Exception> onReentrantViolation);

    /// <summary>从当前线程弹出最近压入的活跃回调违规处理器。</summary>
    void PopScope();

    /// <summary>失效上下文被再次使用时，也通知同一实例在当前线程上仍存活的外层回调。</summary>
    void CheckCallbackReentrancyAndPoisonIfActive();
}

/// <summary>
/// 由 K1 Dispatch 层实现的内部同步分派与参数隔离接口，解耦 K0 事务会话与 K1 注册表实现。
/// </summary>
internal interface ITransactionDispatcher
{
    /// <summary>校验发起者、触发权限、内容和动态门控；仅动态不可用时返回假，协议问题直接抛出。</summary>
    bool ValidateSchedule(
        TransactionSession session,
        CallerPrincipal caller,
        TransactionHandle handle,
        EncodedValue args);
}

/// <summary>
/// 封装 <see cref="TransactionSession.FinalizeRoot"/> 产生的最终裁决与提交根。
/// </summary>
internal readonly record struct SessionFinalizeResult(
    TransactionOutcome Outcome,
    CommitRoot NewRoot,
    RejectionReason? Rejection,
    string? Diagnostic);

/// <summary>
/// 管理单次顶层事务生命周期、嵌套调用帧栈、投毒状态与整根原子提交裁决的内部会话。
/// </summary>
internal sealed class TransactionSession
{
    internal sealed class ExecutionFrame
    {
        internal ExecutionFrame(OwnerId owner, CallerPrincipal caller, int callDepth)
        {
            Owner = owner;
            Caller = caller;
            CallDepth = callDepth;
            IsActive = true;
        }

        internal OwnerId Owner { get; }

        internal CallerPrincipal Caller { get; }

        internal int CallDepth { get; }

        internal bool IsActive { get; set; }
    }

    private readonly IWorkSerialIssuer _workSerialIssuer;
    private readonly ITransactionDispatcher _dispatcher;
    private readonly ICallbackScopeTracker? _callbackScopeTracker;
    private readonly IReadOnlyList<FinalConstraintEntry> _constraints;
    private readonly int _maxPendingWork;
    private readonly int _maxInvokeDepth;
    private readonly Stack<ExecutionFrame> _frames = new();
    private Exception? _poisonFault;
    private RejectionReason? _rejection;
    // 仅在第一次撤销已接纳工作时分配。每条旧工作只能删除一次，明细的上界为本根起点的工作数。
    private List<WorkId>? _cancelledWork;
    private bool _finalized;

    internal TransactionSession(
        CommitRoot beforeRoot,
        LogicalInstant proposedNow,
        IWorkSerialIssuer workSerialIssuer,
        ITransactionDispatcher dispatcher,
        IReadOnlyList<FinalConstraintEntry> constraints,
        int maxPendingWork,
        int maxInvokeDepth,
        WorkId? currentWorkId = null,
        PendingWorkIndex? initialPendingWorkOverride = null,
        CallerPrincipal origin = default,
        ICallbackScopeTracker? callbackScopeTracker = null)
    {
        ArgumentNullException.ThrowIfNull(beforeRoot);
        ArgumentNullException.ThrowIfNull(workSerialIssuer);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(constraints);

        BeforeRoot = beforeRoot;
        _workSerialIssuer = workSerialIssuer;
        _dispatcher = dispatcher;
        _callbackScopeTracker = callbackScopeTracker;
        _constraints = constraints;
        _maxPendingWork = maxPendingWork;
        _maxInvokeDepth = maxInvokeDepth;
        OwnerThreadId = Environment.CurrentManagedThreadId;
        CurrentWorkId = currentWorkId;
        _origin = origin;

        var initialPending = initialPendingWorkOverride ?? beforeRoot.PendingWork;
        Draft = new TransactionDraft(beforeRoot, proposedNow, initialPending);

        // 若基线版本号已达 long.MaxValue，则保留原值并在 FinalizeRoot 阶段统一报告溢出故障。
        PendingRevision = beforeRoot.Revision.Value < long.MaxValue
            ? new Revision(beforeRoot.Revision.Value + 1)
            : beforeRoot.Revision;
    }

    internal RuntimeScopeToken Scope => BeforeRoot.Scope;

    internal CommitRoot BeforeRoot { get; }

    internal TransactionDraft Draft { get; }

    internal Revision PendingRevision { get; }

    internal int OwnerThreadId { get; }

    internal WorkId? CurrentWorkId { get; }

    // 来源属于整条同步调用链。边界中的独立入口各自使用最外层帧的 Caller，
    // 外部工作的真实来源优先。嵌套只保留帧引用，避免每层重复复制完整主体。
    private readonly CallerPrincipal _origin;
    private ExecutionFrame? _entry;
    internal CallerPrincipal Origin => _origin.IsValid || _entry is null ? _origin : _entry.Caller;

    internal ICallbackScopeTracker? CallbackScopeTracker => _callbackScopeTracker;

    internal ITransactionDispatcher Dispatcher => _dispatcher;

    // 1. 只读回调不能通过捕获外层上下文绕过自身权限。暂停帧不产生新的事务或身份。
    // 2. 失败先投毒，finally 只恢复调用方生命周期，不能撤销本次投毒。
    internal T RunReadOnly<T>(Func<T> action)
    {
        _frames.TryPeek(out var parent);
        if (parent is not null)
        {
            parent.IsActive = false;
        }

        try
        {
            return action();
        }
        catch (Exception ex)
        {
            Poison(ex);
            throw;
        }
        finally
        {
            if (parent is not null)
            {
                parent.IsActive = true;
            }
        }
    }

    internal bool IsFinalized => _finalized;

    internal bool IsPoisoned => _poisonFault is not null;

    internal bool IsRejected => _rejection is not null;

    internal Exception? PoisonFault => _poisonFault;

    internal RejectionReason? Rejection => _rejection;

    /// <summary>
    /// 不可逆地投毒当前顶层事务，仅保留首个触发故障。
    /// </summary>
    internal void Poison(Exception fault)
    {
        ArgumentNullException.ThrowIfNull(fault);
        Interlocked.CompareExchange(ref _poisonFault, fault, null);
    }

    /// <summary>
    /// 记录当前事务的显式业务拒绝原因（若尚未记录）。
    /// </summary>
    internal void MarkRejected(RejectionReason reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        _rejection ??= reason;
    }

    /// <summary>
    /// 在当前草稿上压入目标所有者的同步执行帧并运行委托，记录直接调用主体，异常时自动投毒并在退出时恢复外层帧激活状态。
    /// </summary>
    internal TResult ExecuteInFrame<TResult>(
        OwnerId owner,
        Func<TransactionContext, TResult> action,
        CallerPrincipal caller = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (_finalized)
        {
            throw new InvalidOperationException("Cannot enter execution frame on a finalized TransactionSession.");
        }

        if (Environment.CurrentManagedThreadId != OwnerThreadId)
        {
            var threadEx = new InvalidOperationException(
                $"TransactionSession cannot execute on thread {Environment.CurrentManagedThreadId}; expected {OwnerThreadId}.");
            Poison(threadEx);
            throw threadEx;
        }

        if (!owner.IsValid || !ReferenceEquals(owner.Scope, Scope))
        {
            var ownerEx = new ArgumentException("Execution frame owner is invalid or belongs to another runtime.", nameof(owner));
            Poison(ownerEx);
            throw ownerEx;
        }

        // 1. 先检查嵌套调用深度预算，越界立即投毒，防止无限递归 Invoke 耗尽栈空间。
        if (_frames.Count >= _maxInvokeDepth)
        {
            var depthEx = new InvalidOperationException(
                $"Transaction Invoke call depth exceeded MaxInvokeDepth ({_maxInvokeDepth}).");
            Poison(depthEx);
            throw depthEx;
        }

        // 2. 暂停当前外层帧的激活状态，防止被调用期间外层保存的旧 Context 被越帧使用。
        ExecutionFrame? parentFrame = _frames.Count > 0 ? _frames.Peek() : null;
        if (parentFrame is not null)
        {
            parentFrame.IsActive = false;
        }

        var effectiveCaller = caller.IsValid
            ? caller
            : (parentFrame is not null
                ? CallerPrincipal.FromOwner(parentFrame.Owner)
                : (Origin.IsValid ? Origin : CallerPrincipal.FromOwner(owner)));

        // 外部工作具有固定来源；演化、预测及末端协调各自从其真实入口调用者建立来源。
        var frame = new ExecutionFrame(owner, effectiveCaller, _frames.Count + 1);
        if (parentFrame is null) _entry = frame;
        _frames.Push(frame);
        var context = new TransactionContext(this, frame);

        _callbackScopeTracker?.PushScope(Poison);
        try
        {
            return action(context);
        }
        catch (TransactionRejectedException ex)
        {
            MarkRejected(ex.Reason);
            throw;
        }
        catch (Exception ex)
        {
            Poison(ex);
            throw;
        }
        finally
        {
            _callbackScopeTracker?.PopScope();

            // 3. 无论正常返回还是抛出异常，必须失效并弹出当前帧，随后恢复父帧（若仍存在）。
            frame.IsActive = false;
            if (_frames.Count > 0 && ReferenceEquals(_frames.Peek(), frame))
            {
                _frames.Pop();
            }

            if (parentFrame is not null)
            {
                parentFrame.IsActive = true;
            }
            else
            {
                // 清空入口，防止一个预测的来源被同边界内的后续演化或协调继承。
                _entry = null;
            }
        }
    }

    /// <summary>
    /// 在当前草稿上压入目标所有者的同步执行帧并运行无返回值委托。
    /// </summary>
    internal void ExecuteInFrame(OwnerId owner, Action<TransactionContext> action, CallerPrincipal caller = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ExecuteInFrame(owner, ctx =>
        {
            action(ctx);
            return Unit.Value;
        }, caller);
    }

    /// <summary>
    /// 在当前草稿中暂存一条新的待执行工作安排；校验时间单调性、队列容量、序号溢出、调用者授权与参数隔离。
    /// </summary>
    internal WorkId StageSchedule(
        OwnerId issuerOwner,
        WorkIssuerKind issuerKind,
        TransactionHandle token,
        EncodedValue args,
        LogicalInstant dueAt,
        RejectionPolicy? rejectionPolicyOverride,
        WorkId? causeWorkId)
    {
        try
        {
            // 1. 必达路径保留原有时间、满表与计数异常，绝不改成可消费的容量失败。
            EnsureSchedulingThread();
            if (dueAt < Draft.Now) throw new ArgumentOutOfRangeException(nameof(dueAt));
            if (Draft.CurrentPendingWork.Count >= _maxPendingWork)
                throw new InvalidOperationException($"Pending work count reached MaxPendingWork ({_maxPendingWork}).");
            var sequence = checked(Draft.LastOrderSequence + 1);

            // 2. 两种入口都经同一调度器校验。单项动态不可用仍须显式拒绝整个根。
            var request = new ScheduleRequest(token, args, dueAt, rejectionPolicyOverride);
            var issuer = SchedulingIssuer(issuerKind, issuerOwner);
            if (!ValidateScheduledRequest(issuer, request))
            {
                var reason = new RejectionReason("CAPABILITY_UNAVAILABLE", "Capability unavailable.", token.Owner);
                MarkRejected(reason);
                throw new TransactionRejectedException(reason);
            }

            // 3. 工作身份独立于可回滚的顺序号。索引构造成功后才替换草稿。
            Draft.CurrentPendingWork = AppendScheduled(Draft.CurrentPendingWork, issuer, request,
                sequence, causeWorkId, out var workId);
            Draft.LastOrderSequence = sequence;
            return workId;
        }
        catch (TransactionRejectedException) when (IsRejected)
        {
            throw;
        }
        catch (Exception ex)
        {
            Poison(ex);
            throw;
        }
    }

    /// <summary>冻结整批请求，预检结束前不签发身份；候选不可变索引构造完成前不更新草稿。</summary>
    internal ScheduleBatchReceipt StageScheduleBatch(OwnerId owner, ReadOnlySpan<ScheduleRequest> requests)
    {
        try
        {
            // 1. 限制调用方提供的项数，复制后再触发用户回调，避免验证期间改写后续条目。
            EnsureSchedulingThread();
            if (requests.Length is < 1 or > TransactionContext.MaxScheduleBatchSize)
                throw new ArgumentOutOfRangeException(nameof(requests));
            var batch = requests.ToArray();
            var issuer = SchedulingIssuer(WorkIssuerKind.Owner, owner);

            // 2. 不对不可用结果短路。即使首条暂不可用，后续越权、非法载荷和计数溢出也必须投毒。
            var available = true;
            foreach (var item in batch)
                available &= ValidateScheduledRequest(issuer, item);
            var last = checked(Draft.LastOrderSequence + batch.Length);
            if (!available) return new(ScheduleBatchStatus.NotAvailable);
            if (batch.Length > _maxPendingWork - Draft.CurrentPendingWork.Count)
                return new(ScheduleBatchStatus.CapacityExceeded);

            // 3. 签号器不可回滚。即使中途抛错，现有索引与排序计数也保持原状，已签发的号永久作废。
            var candidate = Draft.CurrentPendingWork;
            var ids = new WorkId[batch.Length];
            for (int i = 0; i < batch.Length; i++)
            {
                candidate = AppendScheduled(candidate, issuer, batch[i], checked(Draft.LastOrderSequence + i + 1),
                    CurrentWorkId, out ids[i]);
            }

            // 4. 内核单驱动保证两次赋值之间没有回调或观察者。拒绝或最终约束失败仍会丢弃整个草稿。
            var result = new ScheduleBatchReceipt(ScheduleBatchStatus.Accepted, ids);
            Draft.CurrentPendingWork = candidate;
            Draft.LastOrderSequence = last;
            return result;
        }
        catch (Exception ex)
        {
            Poison(ex);
            throw;
        }
    }

    // 外层已经验证活动帧；此处继续守住内部调用边界，不允许跨线程或在结算期分配工作号。
    private void EnsureSchedulingThread()
    {
        if (_finalized || Environment.CurrentManagedThreadId != OwnerThreadId)
            throw new InvalidOperationException("Cannot stage scheduled work outside the owning active session thread.");
    }

    // 签发者始终取当前所有者，原始来源只供因果追溯，不会借给当前帧用于授权。
    private WorkIssuer SchedulingIssuer(WorkIssuerKind kind, OwnerId owner)
    {
        var principal = CallerPrincipal.FromOwner(owner);
        var origin = Origin.IsValid ? Origin : principal;
        return new WorkIssuer(kind, principal, origin);
    }

    // 只读预检复用 K1 的句柄校验、静态授权、输入契约与动态谓词。切换视图期间暂停父帧。
    private bool ValidateScheduledRequest(WorkIssuer issuer, ScheduleRequest request)
    {
        if (request.DueAt < Draft.Now)
            throw new ArgumentOutOfRangeException(nameof(request.DueAt));
        if (request.RejectionPolicyOverride is { } policy)
        {
            if (request.Handle.Owner != issuer.Owner)
                throw new UnauthorizedAccessException("Only the target owner can override the rejection policy.");
            if (!Enum.IsDefined(policy))
                throw new ArgumentOutOfRangeException(nameof(request.RejectionPolicyOverride));
        }

        var available = RunReadOnly(() =>
            _dispatcher.ValidateSchedule(this, issuer.Principal, request.Handle, request.Args));
        if (IsPoisoned) throw new InvalidOperationException("Cannot schedule work from a poisoned transaction.");
        return available;
    }

    // 每次仅构造不可变候选值；无论何种排期路径，关联、排序、拒绝策略都在这里一次确定。
    private PendingWorkIndex AppendScheduled(PendingWorkIndex pending, WorkIssuer issuer, ScheduleRequest request,
        long sequence, WorkId? causeWorkId, out WorkId id)
    {
        id = _workSerialIssuer.AllocateWorkId();
        return pending.Add(new PendingWorkEntry(id, request.Handle, request.Args,
            new WorkOrderKey(request.DueAt, sequence), issuer,
            request.RejectionPolicyOverride ?? request.Handle.DefaultRejectionPolicy, causeWorkId));
    }

    /// <summary>将撤销明细和索引更新作为同一草稿操作；尚未对外接纳的工作不产生取消历史。</summary>
    internal bool StageCancellation(WorkId id)
    {
        if (!Draft.CurrentPendingWork.TryRemove(id, out _, out var updated)) return false;
        if (BeforeRoot.PendingWork.TryGet(id, out _)) (_cancelledWork ??= []).Add(id);
        Draft.CurrentPendingWork = updated;
        return true;
    }

    /// <summary>
    /// 执行最终裁决（投毒优先级 > 业务拒绝 > 纯最终约束）并构造结果提交根。
    /// </summary>
    internal SessionFinalizeResult FinalizeRoot(
        CommitSource source,
        WorkId? workId,
        TransactionHandle? transaction,
        RejectionPolicy effectiveRejectionPolicy,
        bool incrementSameInstantWorkCount,
        bool resetSameInstantWorkCount = false)
    {
        if (_finalized)
        {
            throw new InvalidOperationException("TransactionSession has already been finalized.");
        }

        _finalized = true;
        while (_frames.Count > 0)
        {
            _frames.Pop().IsActive = false;
        }

        // 1. 投毒故障拥有绝对最高优先级：即使存在 Consumable 业务拒绝，也必须视为协议/系统 Faulted，
        //    完整保留 BeforeRoot 与当前待处理工作，绝不消费工作项或发布部分草稿。
        if (_poisonFault is not null)
        {
            return new SessionFinalizeResult(
                TransactionOutcome.Faulted,
                BeforeRoot,
                _rejection,
                _poisonFault.Message);
        }

        // 2. 无投毒但存在显式业务拒绝：依据声明的 RejectionPolicy 决定消费结算还是停机故障。
        if (_rejection is not null)
        {
            if (effectiveRejectionPolicy == RejectionPolicy.Consumable && workId is not null)
            {
                if (BeforeRoot.Revision.Value == long.MaxValue)
                {
                    return new SessionFinalizeResult(
                        TransactionOutcome.Faulted,
                        BeforeRoot,
                        _rejection,
                        "Revision overflowed Int64.MaxValue during rejection settlement.");
                }

                if (BeforeRoot.SameInstantWorkCount == long.MaxValue)
                {
                    return new SessionFinalizeResult(
                        TransactionOutcome.Faulted,
                        BeforeRoot,
                        _rejection,
                        "SameInstantWorkCount overflowed Int64.MaxValue during rejection settlement.");
                }

                if (!BeforeRoot.PendingWork.TryRemove(workId.Value, out _, out var settledPendingWork))
                {
                    return new SessionFinalizeResult(
                        TransactionOutcome.Faulted,
                        BeforeRoot,
                        _rejection,
                        $"Cannot settle consumable rejection because WorkId '{workId}' was missing from BeforeRoot.");
                }

                // 丢弃业务草稿一切状态/调度变更，仅基于 BeforeRoot 移除本 WorkId 并同步递增版本号与同刻计数。
                var settlementRevision = new Revision(checked(BeforeRoot.Revision.Value + 1));
                var settlementSameInstantCount = checked(BeforeRoot.SameInstantWorkCount + 1);
                var settlementRecord = new CommitRecord(
                    settlementRevision,
                    BeforeRoot.Now,
                    CommitSource.RejectionSettlement,
                    workId,
                    transaction,
                    TransactionOutcome.Rejected,
                    _rejection,
                    null);

                var settlementRoot = new CommitRoot(
                    BeforeRoot.Scope,
                    BeforeRoot.Now,
                    settlementRevision,
                    BeforeRoot.State,
                    settledPendingWork,
                    BeforeRoot.OrderSequence,
                    settlementSameInstantCount,
                    settlementRecord);

                return new SessionFinalizeResult(
                    TransactionOutcome.Rejected,
                    settlementRoot,
                    _rejection,
                    null);
            }

            return new SessionFinalizeResult(
                TransactionOutcome.Faulted,
                BeforeRoot,
                _rejection,
                $"Required transaction rejected [{_rejection.Code}]: {_rejection.Message}");
        }

        // 3. 在完整草稿上运行所有纯最终约束；使用受限只读视图并在 finally 立即失效，防止引用逃逸。
        var written = Draft.WrittenKeys.ToImmutable();
        _callbackScopeTracker?.PushScope(Poison);
        try
        {
            foreach (var constraint in _constraints)
            {
                constraint.Validate(BeforeRoot, Draft.CurrentState, Draft.Now, PendingRevision, written,
                    msg => Poison(new InvalidOperationException(msg)), _callbackScopeTracker);
                if (_poisonFault is not null)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Poison(ex);
        }
        finally
        {
            _callbackScopeTracker?.PopScope();
        }

        if (_poisonFault is not null)
        {
            return new SessionFinalizeResult(
                TransactionOutcome.Faulted,
                BeforeRoot,
                null,
                _poisonFault.Message);
        }

        // 4. 校验版本与同刻计数无溢出后，构造不可变新提交根并统一对外发布。
        if (BeforeRoot.Revision.Value == long.MaxValue)
        {
            return new SessionFinalizeResult(
                TransactionOutcome.Faulted,
                BeforeRoot,
                null,
                "Revision overflowed Int64.MaxValue.");
        }

        long nextSameInstantWorkCount;
        if (resetSameInstantWorkCount)
        {
            nextSameInstantWorkCount = 0;
        }
        else if (incrementSameInstantWorkCount)
        {
            if (BeforeRoot.SameInstantWorkCount == long.MaxValue)
            {
                return new SessionFinalizeResult(
                    TransactionOutcome.Faulted,
                    BeforeRoot,
                    null,
                    "SameInstantWorkCount overflowed Int64.MaxValue.");
            }

            nextSameInstantWorkCount = checked(BeforeRoot.SameInstantWorkCount + 1);
        }
        else
        {
            nextSameInstantWorkCount = BeforeRoot.SameInstantWorkCount;
        }

        var committedRevision = new Revision(checked(BeforeRoot.Revision.Value + 1));
        var committedRecord = new CommitRecord(
            committedRevision,
            Draft.Now,
            source,
            workId,
            transaction,
            TransactionOutcome.Committed,
            null,
            null)
        {
            // 此处已经通过所有拒绝、投毒和约束检查。复制隔断会话可变列表，历史读者只取得不可修改视图。
            CancelledWork = _cancelledWork is null
                ? Array.Empty<WorkId>()
                : Array.AsReadOnly(_cancelledWork.ToArray())
        };

        var committedRoot = new CommitRoot(
            BeforeRoot.Scope,
            Draft.Now,
            committedRevision,
            Draft.CurrentState,
            Draft.CurrentPendingWork,
            Draft.LastOrderSequence,
            nextSameInstantWorkCount,
            committedRecord);

        return new SessionFinalizeResult(
            TransactionOutcome.Committed,
            committedRoot,
            null,
            null);
    }
}
