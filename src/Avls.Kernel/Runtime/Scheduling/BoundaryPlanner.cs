// ============================================================================
// 模块分层：K1 - Runtime.Scheduling（Avls.Kernel.Runtime.Scheduling）
// 文件职责：实现全量边界规划器 BoundaryPlanner，负责计算本轮 horizon、为每个预测器
//           构造受限只读视图、全量校验所有候选（禁止提前短路掩盖后续非法候选）并选出最早边界。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;

namespace Avls.Kernel.Runtime.Scheduling;

/// <summary>
/// 表示经全量验证并已冻结入参、准备在选中时间边界触发的预测事务动作。
/// </summary>
internal sealed record ValidatedPredictionAction(
    TransactionToken Token,
    object? FrozenArgs,
    RejectionPolicy EffectiveRejectionPolicy);

/// <summary>
/// 标识单次边界规划的结果类型。
/// </summary>
internal enum BoundarySelectionKind
{
    /// <summary>已成功选定下一个正时间推进边界（可能包含零个或多个同刻预测动作）。</summary>
    Selected = 0,

    /// <summary>预测器执行或任意候选校验失败，必须阻断推进并进入故障停机状态。</summary>
    Faulted = 1
}

/// <summary>
/// 封装边界规划结果、目标边界时刻、固定顺序的同刻预测动作列表及故障诊断信息。
/// </summary>
internal sealed record BoundarySelectionResult(
    BoundarySelectionKind Kind,
    LogicalInstant TargetInstant,
    IReadOnlyList<ValidatedPredictionAction> Predictions,
    string? Diagnostic);

/// <summary>
/// 在每轮正时间推进前基于最新已提交根全量重算预测并确定下一个唯一逻辑时间边界。
/// </summary>
internal sealed class BoundaryPlanner
{
    private readonly RuntimeScopeToken _scope;
    private readonly TransactionRegistry _transactionRegistry;
    private readonly IReadOnlyList<RegisteredPredictor> _predictors;

    internal BoundaryPlanner(
        RuntimeScopeToken scope,
        TransactionRegistry transactionRegistry,
        IReadOnlyList<RegisteredPredictor> predictors)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(transactionRegistry);
        ArgumentNullException.ThrowIfNull(predictors);

        _scope = scope;
        _transactionRegistry = transactionRegistry;
        _predictors = predictors;
    }

    /// <summary>
    /// 计算推进目标 <paramref name="target"/> 之前的下一个必要逻辑时间边界。
    /// 前置条件：<c>beforeRoot.Now &lt; target</c> 且当前无到期工作（<c>DueAt &lt;= Now</c>）。
    /// </summary>
    internal BoundarySelectionResult SelectNextBoundary(CommitRoot beforeRoot, LogicalInstant target)
    {
        ArgumentNullException.ThrowIfNull(beforeRoot);

        // 1. 先计算本轮预测视野上限 horizon = min(target, earliestScheduledWork)。
        //    因前置已确保无 DueAt <= Now 的工作，任何存在的最早待处理工作必严格晚于 Now。
        var horizon = target;
        if (beforeRoot.PendingWork.TryPeekEarliest(out var earliestPending) &&
            earliestPending is not null &&
            earliestPending.OrderKey.DueAt < horizon)
        {
            horizon = earliestPending.OrderKey.DueAt;
        }

        if (_predictors.Count == 0)
        {
            return new BoundarySelectionResult(
                BoundarySelectionKind.Selected,
                horizon,
                Array.Empty<ValidatedPredictionAction>(),
                null);
        }

        var hasEarliest = false;
        var earliestAt = default(LogicalInstant);
        var coincidentActions = new List<ValidatedPredictionAction>();
        var currentThreadId = Environment.CurrentManagedThreadId;

        // 2. 依注册顺序遍历所有预测器并全量重算；即使先前已发现较早候选，也绝不对后续预测器或候选提前短路，
        //    确保任何隐藏在序列后段的越界时间、跨实例句柄或类型错误都能被确定性捕获（满足 F14）。
        for (var i = 0; i < _predictors.Count; i++)
        {
            var entry = _predictors[i];
            string? violationMessage = null;

            // 为每个预测器构建独立的、绑定到其 Owner 与当前线程的只读视图，
            // 防止预测器越权读取受限状态或在委托返回/抛出后继续持有视图。
            var scopedView = new ScopedReadOnlyStateView(
                _scope,
                beforeRoot.Now,
                beforeRoot.Revision,
                beforeRoot.State,
                entry.Owner,
                currentThreadId,
                msg => violationMessage ??= msg);

            try
            {
                var candidates = entry.Predictor(scopedView, beforeRoot.Now, horizon);
                if (violationMessage is not null)
                {
                    return Faulted(beforeRoot.Now, $"Predictor for '{entry.Owner}' violated read view rules: {violationMessage}");
                }

                if (candidates is null)
                {
                    return Faulted(beforeRoot.Now, $"Predictor for '{entry.Owner}' returned null instead of an empty sequence.");
                }

                // 3. 在视图仍有效期间完成枚举（兼容惰性 yield return），并逐条校验全部候选的合法性与参数隔离。
                foreach (var candidate in candidates)
                {
                    if (violationMessage is not null)
                    {
                        return Faulted(beforeRoot.Now, $"Predictor for '{entry.Owner}' violated read view rules during enumeration: {violationMessage}");
                    }

                    if (!ValidateCandidate(beforeRoot.Now, horizon, candidate, out var action, out var error))
                    {
                        return Faulted(beforeRoot.Now, $"Predictor for '{entry.Owner}' returned an invalid candidate: {error}");
                    }

                    if (!hasEarliest || candidate.At < earliestAt)
                    {
                        earliestAt = candidate.At;
                        hasEarliest = true;
                        coincidentActions.Clear();
                        coincidentActions.Add(action!);
                    }
                    else if (candidate.At == earliestAt)
                    {
                        // 同刻多个预测按 (预测器注册顺序, 候选返回顺序) 稳定追加，保证可重放确定性。
                        coincidentActions.Add(action!);
                    }
                }

                if (violationMessage is not null)
                {
                    return Faulted(beforeRoot.Now, $"Predictor for '{entry.Owner}' violated read view rules: {violationMessage}");
                }
            }
            catch (Exception ex)
            {
                return Faulted(beforeRoot.Now, $"Predictor for '{entry.Owner}' threw {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                // 4. 无论预测器正常完成还是异常退出，立即吊销只读视图以阻断任何引用逃逸。
                scopedView.Invalidate();
            }
        }

        if (!hasEarliest)
        {
            return new BoundarySelectionResult(
                BoundarySelectionKind.Selected,
                horizon,
                Array.Empty<ValidatedPredictionAction>(),
                null);
        }

        return new BoundarySelectionResult(
            BoundarySelectionKind.Selected,
            earliestAt,
            coincidentActions,
            null);
    }

    private bool ValidateCandidate(
        LogicalInstant now,
        LogicalInstant horizon,
        PredictionCandidate candidate,
        out ValidatedPredictionAction? action,
        out string error)
    {
        if (!candidate.IsValid)
        {
            action = null;
            error = "Candidate handle is uninitialized or has mismatched generic type arguments.";
            return false;
        }

        if (!ReferenceEquals(candidate.Token.Scope, _scope))
        {
            action = null;
            error = $"Candidate transaction '{candidate.Token}' belongs to a different runtime instance.";
            return false;
        }

        if (candidate.At <= now)
        {
            action = null;
            error = $"Candidate instant ({candidate.At}) must be strictly greater than current Now ({now}).";
            return false;
        }

        if (candidate.At > horizon)
        {
            action = null;
            error = $"Candidate instant ({candidate.At}) exceeds prediction horizon ({horizon}).";
            return false;
        }

        if (!_transactionRegistry.TryValidateAndFreezePredictionArgs(
                candidate.Token,
                candidate.RawArgs,
                candidate.ProvidedArgsType,
                out var frozenArgs,
                out error))
        {
            action = null;
            return false;
        }

        var effectivePolicy = candidate.RejectionPolicyOverride ?? candidate.Token.DefaultRejectionPolicy;
        action = new ValidatedPredictionAction(candidate.Token, frozenArgs, effectivePolicy);
        error = string.Empty;
        return true;
    }

    private static BoundarySelectionResult Faulted(LogicalInstant currentNow, string diagnostic) =>
        new(BoundarySelectionKind.Faulted, currentNow, Array.Empty<ValidatedPredictionAction>(), diagnostic);
}
