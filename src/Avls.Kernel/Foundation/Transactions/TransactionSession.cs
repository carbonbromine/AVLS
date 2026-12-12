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
        Origin = origin;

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

    internal CallerPrincipal Origin { get; }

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

        var frame = new ExecutionFrame(owner, effectiveCaller, _frames.Count + 1);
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
        if (_finalized || Environment.CurrentManagedThreadId != OwnerThreadId)
        {
            var ex = new InvalidOperationException("Cannot stage scheduled work outside the owning active session thread.");
            Poison(ex);
            throw ex;
        }

        // 1. 严格禁止安排早于当前草稿时刻的历史工作；违反时投毒并抛出 ArgumentOutOfRangeException。
        if (dueAt < Draft.Now)
        {
            var ex = new ArgumentOutOfRangeException(
                nameof(dueAt),
                dueAt,
                $"Scheduled dueAt ({dueAt}) cannot be earlier than current transaction Now ({Draft.Now}).");
            Poison(ex);
            throw ex;
        }

        // 2. 校验待处理工作容量上限，防止无限同刻或未来派生撑爆工作表。
        if (Draft.CurrentPendingWork.Count >= _maxPendingWork)
        {
            var ex = new InvalidOperationException(
                $"Pending work count reached MaxPendingWork ({_maxPendingWork}).");
            Poison(ex);
            throw ex;
        }

        // 3. 校验安排序号不发生有符号 64 位回绕溢出；该序号仅随草稿提交而生效。
        if (Draft.LastOrderSequence == long.MaxValue)
        {
            var ex = new OverflowException("OrderSequence overflowed Int64.MaxValue.");
            Poison(ex);
            throw ex;
        }

        var issuerPrincipal = CallerPrincipal.FromOwner(issuerOwner);

        // 4. 非目标所有者禁止覆盖拒绝策略（防止外部/跨 Owner 把普通可消费能力篡改为会停机的 MustSucceed）。
        if (rejectionPolicyOverride.HasValue && !token.Owner.Equals(issuerOwner))
        {
            var ex = new UnauthorizedAccessException(
                $"Owner '{issuerOwner}' cannot override RejectionPolicy when scheduling another owner's transaction '{token}'.");
            Poison(ex);
            throw ex;
        }

        // 5. 授权与验证先于工作号签发。动态不可用沿用业务拒绝；其他异常不可降级为拒绝。
        WorkId workId;
        try
        {
            if (rejectionPolicyOverride is { } policy && !Enum.IsDefined(policy))
            {
                throw new ArgumentOutOfRangeException(nameof(rejectionPolicyOverride));
            }

            if (!RunReadOnly(() => _dispatcher.ValidateSchedule(this, issuerPrincipal, token, args)))
            {
                var reason = new RejectionReason("CAPABILITY_UNAVAILABLE", "Capability unavailable.", token.Owner);
                MarkRejected(reason);
                throw new TransactionRejectedException(reason);
            }

            workId = _workSerialIssuer.AllocateWorkId();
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

        var nextSeq = checked(Draft.LastOrderSequence + 1);
        var effectivePolicy = rejectionPolicyOverride ?? token.DefaultRejectionPolicy;
        var origin = Origin.IsValid ? Origin : issuerPrincipal;
        var entry = new PendingWorkEntry(
            workId,
            token,
            args,
            new WorkOrderKey(dueAt, nextSeq),
            new WorkIssuer(issuerKind, issuerPrincipal, origin),
            effectivePolicy,
            causeWorkId,
            isImmediateExecute: false);

        Draft.CurrentPendingWork = Draft.CurrentPendingWork.Add(entry);
        Draft.LastOrderSequence = nextSeq;
        return workId;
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
            null);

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
