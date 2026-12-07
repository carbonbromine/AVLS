// ============================================================================
// 模块分层：K1 - Runtime.Execution（Avls.Kernel.Runtime.Execution）
// 文件职责：实现六阶段单步执行器 StepExecutor，统一驱动到期工作（FIFO）、可消费拒绝结算、
//           边界预测、正区间演化、边界预测动作、可选末端协调与最终原子提交。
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
    StepExecutionDetail Detail);

/// <summary>
/// 严格按照 R3 六阶段模型执行单步状态推进与事务提交的内部引擎。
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

    internal StepExecutor(
        KernelRuntimeOptions options,
        IWorkSerialIssuer workSerialIssuer,
        TransactionRegistry transactionRegistry,
        BoundaryPlanner boundaryPlanner,
        IReadOnlyList<RegisteredEvolver> evolvers,
        IReadOnlyList<RegisteredBoundaryCoordinator> boundaryCoordinators,
        IReadOnlyList<FinalConstraintEntry> constraints)
    {
        _options = options;
        _workSerialIssuer = workSerialIssuer;
        _transactionRegistry = transactionRegistry;
        _boundaryPlanner = boundaryPlanner;
        _evolvers = evolvers;
        _boundaryCoordinators = boundaryCoordinators;
        _constraints = constraints;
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
                new StepExecutionDetail(completedReceipt, null, null, null, false, null));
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
                Diagnostic: $"SameInstantWorkCount reached limit ({effectiveLimit}) at instant {currentRoot.Now}.");

            return new StepExecutionOutcome(
                currentRoot,
                RootChanged: false,
                EnteredFault: false,
                new StepExecutionDetail(budgetReceipt, null, null, null, false, null));
        }

        // 2. 在草稿初始工作表中先行物理摘除本工作项；注意若事务失败（MustSucceed/投毒），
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
                new StepExecutionDetail(faultReceipt, dueWork.Id, TransactionOutcome.Faulted, null, false, null));
        }

        if (!_transactionRegistry.TryResolve(
                dueWork.Transaction,
                TransactionPermissions.None,
                expectedArgsType: null,
                expectedResultType: null,
                out var definition,
                out var resolveError,
                out _))
        {
            var resolveFault = new StepReceipt(
                ExecutionStopReason.Faulted,
                currentRoot.Now,
                currentRoot.Revision,
                Commit: null,
                Diagnostic: resolveError);

            return new StepExecutionOutcome(
                currentRoot,
                RootChanged: false,
                EnteredFault: true,
                new StepExecutionDetail(resolveFault, dueWork.Id, TransactionOutcome.Faulted, null, false, null));
        }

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
            remainingPendingWork);

        object? isolatedResult = null;
        var hasResult = false;

        try
        {
            isolatedResult = definition!.ExecuteFrozenInSession(session, dueWork.FrozenArgs);
            hasResult = true;
        }
        catch (TransactionRejectedException)
        {
            // Reject 已在会话上不可逆地记录 _rejection；交由 FinalizeRoot 依据 RejectionPolicy 统一裁决。
        }
        catch (Exception ex)
        {
            session.Poison(ex);
        }

        // 3. 统一执行最终裁决：Committed / Consumable RejectionSettlement / Faulted。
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
                new StepExecutionDetail(
                    faultReceipt,
                    dueWork.Id,
                    TransactionOutcome.Faulted,
                    IsolatedResult: null,
                    HasIsolatedResult: false,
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

        var detail = new StepExecutionDetail(
            stepReceipt,
            dueWork.Id,
            committedOutcome,
            committedOutcome == TransactionOutcome.Committed ? isolatedResult : null,
            committedOutcome == TransactionOutcome.Committed && hasResult,
            finalized.Rejection);

        return new StepExecutionOutcome(
            nextRoot,
            RootChanged: true,
            EnteredFault: false,
            detail);
    }

    private StepExecutionOutcome ExecuteTimeBoundary(CommitRoot currentRoot, LogicalInstant target)
    {
        // 1. 先基于最新已提交根全量重算边界预测；若任一预测器或候选非法，立即故障停机且 Now 不变。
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
                new StepExecutionDetail(faultReceipt, null, null, null, false, null));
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
                new StepExecutionDetail(faultReceipt, null, null, null, false, null));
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
                new StepExecutionDetail(faultReceipt, null, null, null, false, null));
        }

        // 2. 在统一边界草稿（拟提交时刻 Now = To）上按固定阶段顺序执行：
        //    (a) 全部正区间演化回调（基于 Before 结算过去区间）；
        //    (b) 同刻选中的全部预测事务处理器（按注册序 + 返回序）；
        //    (c) 可选边界末端协调回调；
        //    (d) 纯最终约束与原子根发布（同时重置 SameInstantWorkCount = 0）。
        var session = new TransactionSession(
            currentRoot,
            nextInstant,
            _workSerialIssuer,
            _transactionRegistry,
            _constraints,
            _options.MaxPendingWork,
            _options.MaxInvokeDepth);

        try
        {
            for (var i = 0; i < _evolvers.Count; i++)
            {
                var evolver = _evolvers[i];
                session.ExecuteInFrame(evolver.Owner, ctx => evolver.Handler(ctx, interval));
            }

            for (var i = 0; i < selection.Predictions.Count; i++)
            {
                var prediction = selection.Predictions[i];
                if (!_transactionRegistry.TryResolve(
                        prediction.Token,
                        TransactionPermissions.Predictable,
                        expectedArgsType: null,
                        expectedResultType: null,
                        out var predDef,
                        out var predErr,
                        out _))
                {
                    throw new InvalidOperationException(predErr);
                }

                predDef!.ExecuteFrozenInSession(session, prediction.FrozenArgs);
            }

            for (var i = 0; i < _boundaryCoordinators.Count; i++)
            {
                var coordinator = _boundaryCoordinators[i];
                session.ExecuteInFrame(coordinator.Owner, ctx => coordinator.Handler(ctx, interval));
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
                new StepExecutionDetail(faultReceipt, null, null, null, false, finalized.Rejection));
        }

        var committedRoot = finalized.NewRoot;
        var receipt = new StepReceipt(
            ExecutionStopReason.StepExecuted,
            committedRoot.Now,
            committedRoot.Revision,
            committedRoot.LastCommitRecord,
            Diagnostic: null);

        return new StepExecutionOutcome(
            committedRoot,
            RootChanged: true,
            EnteredFault: false,
            new StepExecutionDetail(receipt, null, null, null, false, null));
    }
}
