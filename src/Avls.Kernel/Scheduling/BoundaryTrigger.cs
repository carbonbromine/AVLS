// ============================================================================
// 模块分层：Layer 1 - Scheduling（Avls.Kernel.Scheduling）
// 文件职责：定义不可变的声明式边界触发条件 BoundaryTrigger（R05），支持按
//           语义边界、来源类别、特定网格/预测句柄、到期操作及组合析取精准筛选协调器。
// ============================================================================

using System.Collections.Immutable;
using System.Globalization;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Scheduling;

/// <summary>
/// 表示边界协调器的声明式选择性触发条件（对应 R05）。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="BoundaryTrigger"/> 彻底不可变且求值过程纯确定、无副作用。
/// 当某次推进边界不满足协调器注册的 <see cref="BoundaryTrigger"/> 时，该协调器根本不会被调用，
/// 从而避免纯目标截断边界或无关来源触发不必要的离散协调副作用。
/// </para>
/// <para>
/// 所有通过 <see cref="OnSources"/> 或 <see cref="OnDueOperations"/> 引用的句柄，
/// 均会在运行时装配或冻结校验阶段核验是否归属同一运行实例作用域，杜绝跨实例句柄混用。
/// </para>
/// </remarks>
public sealed class BoundaryTrigger
{
    private enum TriggerKind
    {
        All = 0,
        AnySemantic = 1,
        Kind = 2,
        Sources = 3,
        DueOperations = 4,
        CompositeAnyOf = 5,
    }

    private readonly TriggerKind _triggerKind;
    private readonly BoundarySourceKind _kindFilter;
    private readonly ImmutableArray<BoundarySourceId> _sources;
    private readonly ImmutableArray<OperationToken> _operations;
    private readonly ImmutableArray<BoundaryTrigger> _children;

    private BoundaryTrigger(
        TriggerKind triggerKind,
        BoundarySourceKind kindFilter = default,
        ImmutableArray<BoundarySourceId> sources = default,
        ImmutableArray<OperationToken> operations = default,
        ImmutableArray<BoundaryTrigger> children = default)
    {
        _triggerKind = triggerKind;
        _kindFilter = kindFilter;
        _sources = sources.IsDefault ? ImmutableArray<BoundarySourceId>.Empty : sources;
        _operations = operations.IsDefault ? ImmutableArray<OperationToken>.Empty : operations;
        _children = children.IsDefault ? ImmutableArray<BoundaryTrigger>.Empty : children;
    }

    /// <summary>
    /// 获取匹配所有正时长推进边界（包括纯调用目标截断边界）的触发条件。
    /// </summary>
    public static BoundaryTrigger AllBoundaries { get; } = new(TriggerKind.All);

    /// <summary>
    /// 获取仅匹配包含至少一个语义来源（采样网格、预测提供者或已安排工作）且非纯截断边界的触发条件。
    /// </summary>
    public static BoundaryTrigger AnySemanticBoundary { get; } = new(TriggerKind.AnySemantic);

    /// <summary>
    /// 获取匹配任意包含 <see cref="BoundarySourceKind.ScheduledWork"/> 来源边界的触发条件。
    /// </summary>
    public static BoundaryTrigger AnyScheduledWork { get; } = new(TriggerKind.Kind, BoundarySourceKind.ScheduledWork);

    /// <summary>
    /// 获取匹配任意包含 <see cref="BoundarySourceKind.Prediction"/> 来源边界的触发条件。
    /// </summary>
    public static BoundaryTrigger AnyPrediction { get; } = new(TriggerKind.Kind, BoundarySourceKind.Prediction);

    /// <summary>
    /// 获取匹配任意包含 <see cref="BoundarySourceKind.SamplingGrid"/> 来源边界的触发条件。
    /// </summary>
    public static BoundaryTrigger AnySamplingGrid { get; } = new(TriggerKind.Kind, BoundarySourceKind.SamplingGrid);

    /// <summary>
    /// 创建仅当指定预测提供者或固定采样网格之一命中边界时才触发的条件。
    /// </summary>
    /// <param name="sources">非空且至少包含一个有效 <see cref="BoundarySourceId"/> 的来源句柄数组。</param>
    /// <returns>持有防御性去重副本的不可变 <see cref="BoundaryTrigger"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="sources"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="sources"/> 为空或包含未初始化/无效句柄时抛出。</exception>
    public static BoundaryTrigger OnSources(params BoundarySourceId[] sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Length == 0)
        {
            throw new ArgumentException("At least one BoundarySourceId must be specified.", nameof(sources));
        }

        var builder = ImmutableArray.CreateBuilder<BoundarySourceId>(sources.Length);
        HashSet<BoundarySourceId>? seen = sources.Length > 8 ? new HashSet<BoundarySourceId>(sources.Length) : null;

        for (var i = 0; i < sources.Length; i++)
        {
            var id = sources[i];
            if (!id.IsValid)
            {
                throw new ArgumentException(
                    string.Create(CultureInfo.InvariantCulture, $"BoundarySourceId at index {i} is uninitialized or invalid."),
                    nameof(sources));
            }

            if (seen is not null)
            {
                if (seen.Add(id))
                {
                    builder.Add(id);
                }
            }
            else if (!builder.Contains(id))
            {
                builder.Add(id);
            }
        }

        return new BoundaryTrigger(TriggerKind.Sources, sources: builder.ToImmutable());
    }

    /// <summary>
    /// 创建仅当指定已安排工作操作之一在边界终点到期时才触发的条件。
    /// </summary>
    /// <param name="operations">非空且至少包含一个有效 <see cref="OperationToken"/> 的操作令牌数组。</param>
    /// <returns>持有防御性去重副本的不可变 <see cref="BoundaryTrigger"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="operations"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="operations"/> 为空或包含未初始化/无效令牌时抛出。</exception>
    public static BoundaryTrigger OnDueOperations(params OperationToken[] operations)
    {
        ArgumentNullException.ThrowIfNull(operations);
        if (operations.Length == 0)
        {
            throw new ArgumentException("At least one OperationToken must be specified.", nameof(operations));
        }

        var builder = ImmutableArray.CreateBuilder<OperationToken>(operations.Length);
        HashSet<OperationToken>? seen = operations.Length > 8 ? new HashSet<OperationToken>(operations.Length) : null;

        for (var i = 0; i < operations.Length; i++)
        {
            var op = operations[i];
            if (!op.IsValid)
            {
                throw new ArgumentException(
                    string.Create(CultureInfo.InvariantCulture, $"OperationToken at index {i} is uninitialized or invalid."),
                    nameof(operations));
            }

            if (seen is not null)
            {
                if (seen.Add(op))
                {
                    builder.Add(op);
                }
            }
            else if (!builder.Contains(op))
            {
                builder.Add(op);
            }
        }

        return new BoundaryTrigger(TriggerKind.DueOperations, operations: builder.ToImmutable());
    }

    /// <summary>
    /// 创建组合析取（逻辑“或”）触发条件；只要任一子条件匹配当前边界即触发。
    /// </summary>
    /// <param name="triggers">非空且不含 <see langword="null"/> 元素的子触发条件数组。</param>
    /// <returns>扁平化保存全部叶子子条件的不可变 <see cref="BoundaryTrigger"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="triggers"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="triggers"/> 为空或包含 <see langword="null"/> 元素时抛出。</exception>
    public static BoundaryTrigger AnyOf(params BoundaryTrigger[] triggers)
    {
        ArgumentNullException.ThrowIfNull(triggers);
        if (triggers.Length == 0)
        {
            throw new ArgumentException("At least one BoundaryTrigger must be specified.", nameof(triggers));
        }

        // 展平嵌套的 AnyOf 以保持求值与作用域校验深度恒为 O(1)，同时保留全部叶子节点以确保跨实例句柄不会因短路折叠被漏检。
        var builder = ImmutableArray.CreateBuilder<BoundaryTrigger>(triggers.Length);
        for (var i = 0; i < triggers.Length; i++)
        {
            var child = triggers[i];
            if (child is null)
            {
                throw new ArgumentException(
                    string.Create(CultureInfo.InvariantCulture, $"BoundaryTrigger at index {i} cannot be null."),
                    nameof(triggers));
            }

            if (child._triggerKind == TriggerKind.CompositeAnyOf)
            {
                builder.AddRange(child._children);
            }
            else
            {
                builder.Add(child);
            }
        }

        return builder.Count == 1
            ? builder[0]
            : new BoundaryTrigger(TriggerKind.CompositeAnyOf, children: builder.ToImmutable());
    }

    /// <summary>
    /// 以纯函数方式确定性判断给定边界是否满足当前触发条件。
    /// </summary>
    /// <param name="boundary">待匹配的不可变边界归因信息。</param>
    /// <returns>若匹配则返回 <see langword="true"/>（调度器将调用对应协调器）；否则返回 <see langword="false"/>（完全跳过调用）。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="boundary"/> 为 <see langword="null"/> 时抛出。</exception>
    public bool Matches(BoundaryInfo boundary)
    {
        ArgumentNullException.ThrowIfNull(boundary);

        switch (_triggerKind)
        {
            case TriggerKind.All:
                return true;

            case TriggerKind.AnySemantic:
                return !boundary.IsPureTruncation;

            case TriggerKind.Kind:
                return boundary.HasKind(_kindFilter);

            case TriggerKind.Sources:
                foreach (var source in _sources)
                {
                    if (boundary.HasSource(source))
                    {
                        return true;
                    }
                }

                return false;

            case TriggerKind.DueOperations:
                foreach (var op in _operations)
                {
                    if (boundary.HasDueOperation(op))
                    {
                        return true;
                    }
                }

                return false;

            case TriggerKind.CompositeAnyOf:
                foreach (var child in _children)
                {
                    if (child.Matches(boundary))
                    {
                        return true;
                    }
                }

                return false;

            default:
                return false;
        }
    }

    /// <summary>
    /// 校验当前触发条件及其所有子条件引用的全部 <see cref="BoundarySourceId"/> 与 <see cref="OperationToken"/>
    /// 均有效且归属指定的运行实例作用域（供装配期/冻结期调用）。
    /// </summary>
    /// <param name="scope">目标运行实例的不可伪造作用域令牌。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="scope"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="InvalidOperationException">当存在未初始化或归属其他运行实例的句柄时抛出。</exception>
    internal void ValidateScope(RuntimeScopeToken scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        switch (_triggerKind)
        {
            case TriggerKind.Sources:
                foreach (var source in _sources)
                {
                    if (!source.BelongsTo(scope))
                    {
                        throw new InvalidOperationException(
                            $"BoundarySourceId '{source}' is uninitialized or belongs to another runtime.");
                    }
                }

                break;

            case TriggerKind.DueOperations:
                foreach (var op in _operations)
                {
                    if (!op.BelongsTo(scope))
                    {
                        throw new InvalidOperationException(
                            $"OperationToken '{op}' is uninitialized or belongs to another runtime.");
                    }
                }

                break;

            case TriggerKind.CompositeAnyOf:
                foreach (var child in _children)
                {
                    child.ValidateScope(scope);
                }

                break;
        }
    }
}
