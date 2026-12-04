// ============================================================================
// 模块分层：Layer 1 - Scheduling（Avls.Kernel.Scheduling）
// 文件职责：实现冻结不可变的边界规划器 BoundaryPlanner，负责在无副作用前提下
//           综合待处理工作、固定采样网格、预测提供者与目标时刻选定下一确定性边界（R05）。
// ============================================================================

using System.Collections.Immutable;
using System.Globalization;
using Avls.Kernel.Primitives;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Scheduling;

/// <summary>
/// 表示 <see cref="BoundaryPlanner.SelectNextBoundary"/> 的边界规划结果状态。
/// </summary>
internal enum BoundarySelectionStatus
{
    /// <summary>成功选定严格正时长的下一推进边界，并完成全部重合来源归因。</summary>
    Selected = 0,

    /// <summary>某个边界预测提供者返回了越界时刻（小于等于当前时刻或大于推进目标上界）。</summary>
    InvalidPrediction = 1,

    /// <summary>某个边界预测提供者在同步求值过程中抛出未处理异常。</summary>
    ProviderFaulted = 2,

    /// <summary>当前时刻到推进目标时刻的刻度差超出 <see cref="TimeSpan.MaxValue"/> 可表示范围。</summary>
    SpanOverflow = 3,
}

/// <summary>
/// 封装单次下一推进边界规划的结构化结果；规划失败时不修改任何权威提交根状态。
/// </summary>
/// <param name="Status">边界规划状态分类。</param>
/// <param name="Boundary">当 <see cref="Status"/> 为 <see cref="BoundarySelectionStatus.Selected"/> 时非空的不可变边界归因对象。</param>
/// <param name="FaultingSource">当预测提供者返回非法时刻或抛出异常时对应的来源句柄；其余情况为 <see langword="null"/>。</param>
/// <param name="Exception">当 <see cref="Status"/> 为 <see cref="BoundarySelectionStatus.ProviderFaulted"/> 时捕获的异常实例；其余情况为 <see langword="null"/>。</param>
/// <param name="Diagnostic">规划失败时的文化无关诊断说明；成功时为 <see langword="null"/>。</param>
internal readonly record struct BoundarySelectionResult(
    BoundarySelectionStatus Status,
    BoundaryInfo? Boundary,
    BoundarySourceId? FaultingSource,
    Exception? Exception,
    string? Diagnostic);

/// <summary>
/// 持有装配期冻结并预排序的调度条目集合，并负责确定性选定下一正时长推进边界的内部规划器。
/// </summary>
/// <remarks>
/// 本类型一经构造完全不可变，不包含任何可变运行期队列或第二调度权威；
/// 所有待处理工作时刻均直接从当前 <see cref="CommitRoot.PendingWork"/> 只读查询。
/// </remarks>
internal sealed class BoundaryPlanner
{
    /// <summary>
    /// 共享的空边界规划器实例（无采样网格、预测提供者、演化处理器与边界协调器）。
    /// </summary>
    internal static readonly BoundaryPlanner Empty = new(
        ImmutableArray<FixedSamplingGridEntry>.Empty,
        ImmutableArray<PredictionProviderEntry>.Empty,
        ImmutableArray<IntervalEvolverEntry>.Empty,
        ImmutableArray<BoundaryCoordinatorEntry>.Empty);

    private readonly ImmutableArray<FixedSamplingGridEntry> _grids;
    private readonly ImmutableArray<PredictionProviderEntry> _predictions;

    /// <summary>
    /// 使用装配期收集的调度条目构造冻结规划器，并按确定性全序预先排序。
    /// </summary>
    /// <param name="grids">固定采样网格条目集合（按 <see cref="BoundarySourceId.Index"/> 升序冻结）。</param>
    /// <param name="predictions">边界预测提供者条目集合（按 <c>(Order, RegistrationIndex)</c> 升序冻结）。</param>
    /// <param name="evolvers">区间演化处理器条目集合（按 <c>(Order, RegistrationIndex)</c> 升序冻结）。</param>
    /// <param name="coordinators">边界协调器条目集合（按 <c>(Order, RegistrationIndex)</c> 升序冻结）。</param>
    internal BoundaryPlanner(
        ImmutableArray<FixedSamplingGridEntry> grids,
        ImmutableArray<PredictionProviderEntry> predictions,
        ImmutableArray<IntervalEvolverEntry> evolvers,
        ImmutableArray<BoundaryCoordinatorEntry> coordinators)
    {
        _grids = NormalizeAndSort(
            grids,
            static (a, b) => a.Id.Index.CompareTo(b.Id.Index),
            nameof(grids));

        _predictions = NormalizeAndSort(
            predictions,
            static (a, b) =>
            {
                var orderCmp = a.Order.CompareTo(b.Order);
                return orderCmp != 0 ? orderCmp : a.RegistrationIndex.CompareTo(b.RegistrationIndex);
            },
            nameof(predictions));

        Evolvers = NormalizeAndSort(
            evolvers,
            static (a, b) =>
            {
                var orderCmp = a.Order.CompareTo(b.Order);
                return orderCmp != 0 ? orderCmp : a.RegistrationIndex.CompareTo(b.RegistrationIndex);
            },
            nameof(evolvers));

        Coordinators = NormalizeAndSort(
            coordinators,
            static (a, b) =>
            {
                var orderCmp = a.Order.CompareTo(b.Order);
                return orderCmp != 0 ? orderCmp : a.RegistrationIndex.CompareTo(b.RegistrationIndex);
            },
            nameof(coordinators));
    }

    /// <summary>
    /// 获取按 <c>(Order, RegistrationIndex)</c> 预排序的不可变区间演化处理器列表。
    /// </summary>
    internal ImmutableArray<IntervalEvolverEntry> Evolvers { get; }

    /// <summary>
    /// 获取按 <c>(Order, RegistrationIndex)</c> 预排序的不可变边界协调器列表。
    /// </summary>
    internal ImmutableArray<BoundaryCoordinatorEntry> Coordinators { get; }

    /// <summary>
    /// 基于当前权威提交根 <paramref name="root"/> 与目标时刻 <paramref name="target"/>，
    /// 以纯只读方式确定性选定最早的下一正时长边界并归因全部重合来源。
    /// </summary>
    /// <param name="root">当前已提交的不可变权威根。</param>
    /// <param name="target">推进目标逻辑时刻，必须严格晚于 <see cref="CommitRoot.Now"/>。</param>
    /// <returns>包含选定 <see cref="BoundaryInfo"/> 或结构化故障诊断的 <see cref="BoundarySelectionResult"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="root"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="target"/> 小于或等于 <see cref="CommitRoot.Now"/> 时抛出。</exception>
    internal BoundarySelectionResult SelectNextBoundary(CommitRoot root, LogicalInstant target)
    {
        ArgumentNullException.ThrowIfNull(root);

        // 1. 校验目标时刻严格晚于当前时刻，并在 Int128 域预检整段跨度不超过 TimeSpan.MaxValue；
        //    一旦 (root.Now, target] 跨度合法，后续任意满足 root.Now < earliest <= target 的子区间必然也不会溢出。
        if (target <= root.Now)
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"SelectNextBoundary requires target ({target}) to be strictly greater than root.Now ({root.Now})."),
                nameof(target));
        }

        if (!LogicalInterval.TryComputeNonNegativeSpan(root.Now, target, out _, out var spanError))
        {
            return new BoundarySelectionResult(
                BoundarySelectionStatus.SpanOverflow,
                Boundary: null,
                FaultingSource: null,
                Exception: null,
                Diagnostic: spanError);
        }

        // 2. 以调用方目标时刻作为初始最早候选边界；若无任何更早语义来源命中，则最终在 target 形成纯截断边界。
        var earliest = target;

        // 3. 在 O(log N) 内窥视最早活跃待处理工作；正常推进路径中 RuntimeCore 会先排空所有 <= root.Now 的到期工作，
        //    此处仍显式守卫 > root.Now 以防止构造零时长或负时长区间。
        if (root.PendingWork.TryPeekEarliestActive(out var earliestWork))
        {
            var workInstant = earliestWork.OrderKey.EffectiveAt;
            if (workInstant > root.Now && workInstant < earliest)
            {
                earliest = workInstant;
            }
        }

        // 4. 按注册顺序求值所有固定采样网格在 (root.Now, target] 内的下一刻点并缓存，便于后续精确收集重合来源。
        LogicalInstant?[]? gridCandidates = null;
        if (!_grids.IsEmpty)
        {
            gridCandidates = new LogicalInstant?[_grids.Length];
            for (var i = 0; i < _grids.Length; i++)
            {
                var candidate = _grids[i].ComputeNext(root.Now, target);
                gridCandidates[i] = candidate;
                if (candidate is { } instant && instant < earliest)
                {
                    earliest = instant;
                }
            }
        }

        // 5. 按确定性 (Order, RegistrationIndex) 顺序求值所有边界预测提供者；每次调用均颁发独立临时只读视图并在 finally 中立即失效，
        //    防止视图逃逸或跨线程误用。这里故意将 horizon 固定为调用方 target 而不在循环中收缩为当前 earliest：
        //    若提供者 P1 在 AdvanceTo(20) 中正确预测阈值 T=10，而某定时器或更早提供者落在 T=5，传入 target=20 可确保 P1 返回 10 仍合法，
        //    随后由规划器取 min(5, 10)=5；若中途收缩 horizon 为 5，则 P1 的合法性会错误地依赖注册顺序或无关定时器/网格。
        //    只有当提供者返回 <= root.Now 或 > target 时，才真正违反了 (state.Instant, horizon] 契约并归类为 InvalidPrediction。
        LogicalInstant?[]? predictionCandidates = null;
        if (!_predictions.IsEmpty)
        {
            predictionCandidates = new LogicalInstant?[_predictions.Length];
            var ownerThreadId = Environment.CurrentManagedThreadId;

            for (var i = 0; i < _predictions.Length; i++)
            {
                var entry = _predictions[i];
                var view = new ScopedReadOnlyStateView(
                    root.State,
                    root.Now,
                    root.Revision,
                    reader: null,
                    ownerThreadId,
                    onViolation: null);

                LogicalInstant? predicted;
                try
                {
                    predicted = entry.Handler(view, target);
                }
                catch (Exception ex)
                {
                    return new BoundarySelectionResult(
                        BoundarySelectionStatus.ProviderFaulted,
                        Boundary: null,
                        FaultingSource: entry.Id,
                        Exception: ex,
                        Diagnostic: string.Create(
                            CultureInfo.InvariantCulture,
                            $"Prediction provider '{entry.Id}' threw {ex.GetType().FullName}: {ex.Message}"));
                }
                finally
                {
                    view.Invalidate();
                }

                if (predicted is { } instant)
                {
                    if (instant <= root.Now || instant > target)
                    {
                        return new BoundarySelectionResult(
                            BoundarySelectionStatus.InvalidPrediction,
                            Boundary: null,
                            FaultingSource: entry.Id,
                            Exception: null,
                            Diagnostic: string.Create(
                                CultureInfo.InvariantCulture,
                                $"Prediction provider '{entry.Id}' returned invalid instant {instant}; expected strictly within ({root.Now}, {target}]."));
                    }

                    predictionCandidates[i] = instant;
                    if (instant < earliest)
                    {
                        earliest = instant;
                    }
                }
            }
        }

        // 6. 按严格确定性顺序收集所有在 earliest 恰好重合的边界来源：
        //    SamplingGrid（注册序） -> Prediction（(Order, RegistrationIndex) 序） -> ScheduledWork（索引去重序） -> TargetTruncation（若抵达 target）。
        //    isPureTruncation 仅在不存在任何前三种语义来源时为 true，确保与 target 重合的语义边界不会被误判为纯截断。
        var sourcesBuilder = ImmutableArray.CreateBuilder<BoundarySource>();
        var hasSemanticSource = false;

        if (gridCandidates is not null)
        {
            for (var i = 0; i < _grids.Length; i++)
            {
                if (gridCandidates[i] is { } instant && instant == earliest)
                {
                    sourcesBuilder.Add(BoundarySource.SamplingGrid(_grids[i].Id));
                    hasSemanticSource = true;
                }
            }
        }

        if (predictionCandidates is not null)
        {
            for (var i = 0; i < _predictions.Length; i++)
            {
                if (predictionCandidates[i] is { } instant && instant == earliest)
                {
                    sourcesBuilder.Add(BoundarySource.Prediction(_predictions[i].Id));
                    hasSemanticSource = true;
                }
            }
        }

        var dueOperations = root.PendingWork.CollectDueOperationsAtEarliest(earliest);
        foreach (var op in dueOperations)
        {
            sourcesBuilder.Add(BoundarySource.ScheduledWork(op));
            hasSemanticSource = true;
        }

        var isTargetReached = earliest == target;
        if (isTargetReached)
        {
            sourcesBuilder.Add(BoundarySource.TargetTruncation());
        }

        var isPureTruncation = !hasSemanticSource;

        // 7. 构造不可变正时长区间与边界归因对象并返回成功结果。
        var interval = new LogicalInterval(root.Now, earliest);
        var boundary = new BoundaryInfo(interval, sourcesBuilder.ToImmutable(), isTargetReached, isPureTruncation);
        return new BoundarySelectionResult(
            BoundarySelectionStatus.Selected,
            boundary,
            FaultingSource: null,
            Exception: null,
            Diagnostic: null);
    }

    /// <summary>
    /// 校验不可变数组不含空元素并按指定比较器返回规范排序后的冻结副本。
    /// </summary>
    private static ImmutableArray<T> NormalizeAndSort<T>(
        ImmutableArray<T> source,
        Comparison<T> comparison,
        string paramName)
        where T : class
    {
        if (source.IsDefaultOrEmpty)
        {
            return ImmutableArray<T>.Empty;
        }

        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] is null)
            {
                throw new ArgumentException(
                    string.Create(CultureInfo.InvariantCulture, $"Entry at index {i} cannot be null."),
                    paramName);
            }
        }

        return source.Length == 1 ? source : source.Sort(Comparer<T>.Create(comparison));
    }
}
