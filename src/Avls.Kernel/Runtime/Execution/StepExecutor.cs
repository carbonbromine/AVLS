// ============================================================================
// 模块分层：K1 - Runtime.Execution（Avls.Kernel.Runtime.Execution）
// 文件职责：实现六阶段单步执行器 StepExecutor，统一驱动到期工作（含执行期权限与动态可用性
//           复核）、可消费拒绝结算、边界预测（含跨所有者公开预测安全跳过）、正区间演化与原子提交。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Scheduling;

namespace Avls.Kernel.Runtime.Execution;

/// <summary>
/// 单步执行器结果的内部传递包，包含待替换的新提交根与详细的单步回执信息。
/// </summary>
internal readonly record struct StepExecutionOutcome(
    CommitRoot NextRoot,
    bool RootChanged,
    bool EnteredFault,
    DriverStepResult Detail);

/// <summary>
/// 严格按照 R3/R3.1 六阶段模型执行单步状态推进与事务提交的内部引擎。
/// </summary>
internal sealed class StepExecutor
{
    private readonly KernelRuntimeOptions _options;
    private readonly IWorkSerialIssuer _workSerialIssuer;
    private readonly TransactionRegistry _transactionRegistry;
    private readonly BoundaryPlanner _boundaryPlanner;
    private readonly IReadOnlyList<RegisteredEvolver> _evolvers;
    private readonly IReadOnlyList<RegisteredBoundaryCoordinator> _boundaryCoordinators;
    private readonly IReadOnlyList<FinalConstraintEntry> _constraints;
    private readonly ICallbackScopeTracker? _callbackScopeTracker;

    internal StepExecutor(
        KernelRuntimeOptions options,
        IWorkSerialIssuer workSerialIssuer,
        TransactionRegistry transactionRegistry,
        BoundaryPlanner boundaryPlanner,
        IReadOnlyList<RegisteredEvolver> evolvers,
        IReadOnlyList<RegisteredBoundaryCoordinator> boundaryCoordinators,
        IReadOnlyList<FinalConstraintEntry> constraints,
        ICallbackScopeTracker? callbackScopeTracker = null)
    {
        _options = options;
        _workSerialIssuer = workSerialIssuer;
        _transactionRegistry = transactionRegistry;
        _boundaryPlanner = boundaryPlanner;
        _evolvers = evolvers;
        _boundaryCoordinators = boundaryCoordinators;
        _constraints = constraints;
        _callbackScopeTracker = callbackScopeTracker;
    }

    /// <summary>
    /// 在目标时刻 <paramref name="target"/>（已确保 <c>target &gt;= currentRoot.Now</c>）上执行至多一次根提交。
    /// </summary>
    internal StepExecutionOutcome ExecuteStep(
        CommitRoot currentRoot,
        LogicalInstant target,
        long extraSameInstantWorkAllowance)
    {
        // 阶段 2：优先检查当前时刻或之前已到期的待处理工作（FIFO：(DueAt, OrderSequence) 升序）。
        // 必须先清理到期工作，才允许考虑正时间边界推进。
        if (currentRoot.PendingWork.TryPeekEarliestDue(currentRoot.Now, out var dueWork) && dueWork is not null)
        {
            return ExecuteDueWork(currentRoot, dueWork, extraSameInstantWorkAllowance);
        }

        // 阶段 3：若无到期工作且当前逻辑时刻已等于推进目标，返回 Completed（不制造虚假提交）。
        if (currentRoot.Now == target)
        {
            var completedReceipt = new StepReceipt(
                ExecutionStopReason.Completed,
                currentRoot.Now,
                currentRoot.Revision,
                Commit: null,
                Diagnostic: null);

            return new StepExecutionOutcome(
                currentRoot,
                RootChanged: false,
                EnteredFault: false,
                new DriverStepResult(completedReceipt, null, null, null, false, null));
        }

        // 阶段 4–6：无到期工作且 Now < target，必须通过全量预测选定下一个正时间边界并执行统一边界提交。
        return ExecuteTimeBoundary(currentRoot, target);
    }

    private StepExecutionOutcome ExecuteDueWork(
        CommitRoot currentRoot,
        PendingWorkEntry dueWork,
        long extraSameInstantWorkAllowance)
    {
        // 1. 检查同刻连续工作预算；即使跨多次 AdvanceTo 调用，只要未推进正时间就持续累计。
        var effectiveLimit = checked((long)_options.MaxSameInstantWork + extraSameInstantWorkAllowance);
        if (currentRoot.SameInstantWorkCount >= effectiveLimit)
        {
            var budgetReceipt = new StepReceipt(
                ExecutionStopReason.BudgetExhausted,
                currentRoot.Now,
                currentRoot.Revision,
                Commit: null,
                Diagnostic: $"SameInstantWorkCount reached limit ({effectiveLimit}) at instant {currentRoot.Now}.") { Limit = BudgetLimit.SameInstant };

            return new StepExecutionOutcome(
                currentRoot,
                RootChanged: false,
                EnteredFault: false,
                new DriverStepResult(budgetReceipt, null, null, null, false, null));
        }

        // 2. 在草稿初始工作表中先行物理摘除本工作项；若事务失败（MustSucceed/投毒），
        //    FinalizeRoot 将完整保留包含本工作项的 BeforeRoot，绝不跳过或丢失必要工作。
        if (!currentRoot.PendingWork.TryRemove(dueWork.Id, out _, out var remainingPendingWork))
        {
            var missingDiag = $"PendingWorkIndex could not remove due work '{dueWork.Id}'.";
            var faultReceipt = new StepReceipt(
                ExecutionStopReason.Faulted,
                currentRoot.Now,
                currentRoot.Revision,
                Commit: null,
                Diagnostic: missingDiag);

            return new StepExecutionOutcome(
                currentRoot,
                RootChanged: false,
                EnteredFault: true,
                new DriverStepResult(faultReceipt, dueWork.Id, TransactionOutcome.Faulted, null, false, null));
        }

        var requiredMode = dueWork.IsImmediateExecute ? CapabilityAccessModes.Execute : CapabilityAccessModes.Schedule;
        var origin = dueWork.Issuer.Origin.IsValid ? dueWork.Issuer.Origin : dueWork.Issuer.Principal;
        var commitSource = dueWork.IsImmediateExecute ? CommitSource.Execute : CommitSource.ScheduledWork;
        var session = new TransactionSession(
            currentRoot,
            currentRoot.Now,
            _workSerialIssuer,
            _transactionRegistry,
            _constraints,
            _options.MaxPendingWork,
            _options.MaxInvokeDepth,
            dueWork.Id,
            remainingPendingWork,
            origin,
            _callbackScopeTracker);

        EncodedValue? result = null;
        try
        {
            // 3. 工作可能已在队列驻留很久。用实际发行者重新鉴权，禁止借用目标所有者的权限。
            var caller = dueWork.Issuer.Principal;
            if (!_transactionRegistry.TryAuthorize(caller, dueWork.Transaction, requiredMode, out var error))
            {
                session.Poison(new UnauthorizedAccessException(error));
            }
            else if (!_transactionRegistry.IsAvailable(caller, dueWork.Transaction, requiredMode,
                session.Draft.CurrentState, session.Draft.Now, session.PendingRevision, _callbackScopeTracker))
            {
                session.MarkRejected(new RejectionReason("CAPABILITY_UNAVAILABLE",
                    "Capability is no longer available.", dueWork.Transaction.Owner));
            }
            else
            {
                // 4. 接纳时已经验证不可变入参，返回值在帧内验证，只有整根提交才能对外可见。
                result = _transactionRegistry.ExecuteInSession(session, caller, dueWork.Transaction, dueWork.Args);
            }
        }
        catch (TransactionRejectedException)
        {
            // Reject 已在会话上不可逆地记录 _rejection；交由 FinalizeRoot 依据 RejectionPolicy 统一裁决。
        }
        catch (Exception ex)
        {
            session.Poison(ex);
        }

        // 5. 统一执行最终裁决：Committed / Consumable RejectionSettlement / Faulted。
        var finalized = session.FinalizeRoot(
            commitSource,
            dueWork.Id,
            dueWork.Transaction,
            dueWork.RejectionPolicy,
            incrementSameInstantWorkCount: true);

        if (finalized.Outcome == TransactionOutcome.Faulted)
        {
            var faultReceipt = new StepReceipt(
                ExecutionStopReason.Faulted,
                currentRoot.Now,
                currentRoot.Revision,
                Commit: null,
                Diagnostic: finalized.Diagnostic);

            return new StepExecutionOutcome(
                currentRoot,
                RootChanged: false,
                EnteredFault: true,
                new DriverStepResult(
                    faultReceipt,
                    dueWork.Id,
                    TransactionOutcome.Faulted,
                    Result: null,
                    HasResult: false,
                    finalized.Rejection));
        }

        var nextRoot = finalized.NewRoot;
        var committedOutcome = finalized.Outcome;
        var stepReceipt = new StepReceipt(
            ExecutionStopReason.StepExecuted,
            nextRoot.Now,
            nextRoot.Revision,
            nextRoot.LastCommitRecord,
            Diagnostic: null);

        var detail = new DriverStepResult(
            stepReceipt,
            dueWork.Id,
            committedOutcome,
            committedOutcome == TransactionOutcome.Committed ? result : null,
            committedOutcome == TransactionOutcome.Committed && result is not null,
            finalized.Rejection);

        return new StepExecutionOutcome(
            nextRoot,
            RootChanged: true,
            EnteredFault: false,
            detail);
    }

    private StepExecutionOutcome ExecuteTimeBoundary(CommitRoot currentRoot, LogicalInstant target)
    {
        // 1. 先基于最新已提交根全量重算边界预测；若任一预测器或候选非法/越权，立即故障停机且 Now 不变。
        var selection = _boundaryPlanner.SelectNextBoundary(currentRoot, target);
        if (selection.Kind == BoundarySelectionKind.Faulted)
        {
            var faultReceipt = new StepReceipt(
                ExecutionStopReason.Faulted,
                currentRoot.Now,
                currentRoot.Revision,
                Commit: null,
                Diagnostic: selection.Diagnostic);

            return new StepExecutionOutcome(
                currentRoot,
                RootChanged: false,
                EnteredFault: true,
                new DriverStepResult(faultReceipt, null, null, null, false, null));
        }

        var nextInstant = selection.TargetInstant;
        if (nextInstant <= currentRoot.Now)
        {
            var nonMonotonicDiag = $"Selected boundary instant ({nextInstant}) is not strictly greater than Now ({currentRoot.Now}).";
            var faultReceipt = new StepReceipt(
                ExecutionStopReason.Faulted,
                currentRoot.Now,
                currentRoot.Revision,
                Commit: null,
                Diagnostic: nonMonotonicDiag);

            return new StepExecutionOutcome(
                currentRoot,
                RootChanged: false,
                EnteredFault: true,
                new DriverStepResult(faultReceipt, null, null, null, false, null));
        }

        LogicalInterval interval;
        try
        {
            interval = new LogicalInterval(currentRoot.Now, nextInstant);
        }
        catch (Exception ex)
        {
            var faultReceipt = new StepReceipt(
                ExecutionStopReason.Faulted,
                currentRoot.Now,
                currentRoot.Revision,
                Commit: null,
                Diagnostic: ex.Message);

            return new StepExecutionOutcome(
                currentRoot,
                RootChanged: false,
                EnteredFault: true,
                new DriverStepResult(faultReceipt, null, null, null, false, null));
        }

        // 2. 在统一边界草稿（拟提交时刻 Now = To）上按固定阶段顺序执行：
        //    (a) 全部正区间演化回调（基于 Before 结算过去区间）；
        //    (b) 同刻选中的全部预测事务处理器（按注册序 + 返回序；跨所有者公开预测在 Current 不可用时安全跳过）；
        //    (c) 可选边界末端协调回调；
        //    (d) 纯最终约束与原子根发布（同时重置 SameInstantWorkCount = 0）。
        var session = new TransactionSession(
            currentRoot,
            nextInstant,
            _workSerialIssuer,
            _transactionRegistry,
            _constraints,
            _options.MaxPendingWork,
            _options.MaxInvokeDepth,
            callbackScopeTracker: _callbackScopeTracker);

        string? boundaryDiagnostic = null;
        try
        {
            for (var i = 0; i < _evolvers.Count; i++)
            {
                var evolver = _evolvers[i];
                session.ExecuteInFrame(
                    evolver.Owner,
                    ctx => evolver.Handler(ctx, interval),
                    CallerPrincipal.FromOwner(evolver.Owner));
            }

            for (var i = 0; i < selection.Predictions.Count; i++)
            {
                var prediction = selection.Predictions[i];
                var caller = CallerPrincipal.FromOwner(prediction.PredictorOwner);
                var handle = prediction.Handle;
                // 演化已改变草稿。每项预测都读取上一个动作之后的实际视图，包括同一所有者的公开动作。
                if (!_transactionRegistry.TryAuthorize(caller, handle, CapabilityAccessModes.Predict, out var error))
                {
                    throw new UnauthorizedAccessException(error);
                }

                if (!_transactionRegistry.IsAvailable(caller, handle, CapabilityAccessModes.Predict,
                    session.Draft.CurrentState, session.Draft.Now, session.PendingRevision, _callbackScopeTracker))
                {
                    if (prediction.EffectiveRejectionPolicy == RejectionPolicy.MustSucceed)
                    {
                        throw new InvalidOperationException("Required prediction is unavailable.");
                    }

                    boundaryDiagnostic = "Skipped unavailable prediction.";
                    continue;
                }

                _transactionRegistry.ExecuteInSession(session, caller, handle, prediction.Args);
            }

            for (var i = 0; i < _boundaryCoordinators.Count; i++)
            {
                var coordinator = _boundaryCoordinators[i];
                session.ExecuteInFrame(
                    coordinator.Owner,
                    ctx => coordinator.Handler(ctx, interval),
                    CallerPrincipal.FromOwner(coordinator.Owner));
            }
        }
        catch (TransactionRejectedException)
        {
            // 边界内无已消费的 WorkItem，交由 FinalizeRoot 按 MustSucceed 统一回滚并置为 Faulted。
        }
        catch (Exception ex)
        {
            session.Poison(ex);
        }

        // 边界失败绝不允许跳过失败时刻继续推进，必须保留 BeforeRoot（Now = From）。
        var finalized = session.FinalizeRoot(
            CommitSource.TimeBoundary,
            workId: null,
            transaction: null,
            RejectionPolicy.MustSucceed,
            incrementSameInstantWorkCount: false,
            resetSameInstantWorkCount: true);

        if (finalized.Outcome != TransactionOutcome.Committed)
        {
            var faultReceipt = new StepReceipt(
                ExecutionStopReason.Faulted,
                currentRoot.Now,
                currentRoot.Revision,
                Commit: null,
                Diagnostic: finalized.Diagnostic);

            return new StepExecutionOutcome(
                currentRoot,
                RootChanged: false,
                EnteredFault: true,
                new DriverStepResult(faultReceipt, null, null, null, false, finalized.Rejection));
        }

        var committedRoot = finalized.NewRoot;
        var receipt = new StepReceipt(
            ExecutionStopReason.StepExecuted,
            committedRoot.Now,
            committedRoot.Revision,
            committedRoot.LastCommitRecord,
            Diagnostic: boundaryDiagnostic);

        return new StepExecutionOutcome(
            committedRoot,
            RootChanged: true,
            EnteredFault: false,
            new DriverStepResult(receipt, null, null, null, false, null));
    }
}
