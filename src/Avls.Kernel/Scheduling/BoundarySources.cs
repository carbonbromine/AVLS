// ============================================================================
// 模块分层：Layer 1 - Scheduling（Avls.Kernel.Scheduling）
// 文件职责：定义时间推进边界来源分类、不可伪造的边界源句柄 BoundarySourceId、
//           具体边界来源值对象 BoundarySource 及边界归因详情 BoundaryInfo（R05）。
// ============================================================================

using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Scheduling;

/// <summary>
/// 标识导致逻辑时间推进在某一时刻形成边界的来源类别（对应 R05）。
/// </summary>
public enum BoundarySourceKind
{
    /// <summary>
    /// 由外部推进调用指定的目标时刻截断产生；当该时刻无其他语义来源重合时构成纯截断边界。
    /// </summary>
    TargetTruncation = 0,

    /// <summary>
    /// 由待处理工作索引中在该时刻到期的已安排工作项产生。
    /// </summary>
    ScheduledWork = 1,

    /// <summary>
    /// 由已注册的边界预测提供者返回的有效预测时刻产生。
    /// </summary>
    Prediction = 2,

    /// <summary>
    /// 由已注册的固定采样网格计算出的下一网格刻点产生。
    /// </summary>
    SamplingGrid = 3,
}

/// <summary>
/// 表示绑定到特定运行实例的不可伪造边界来源句柄，用于唯一标识已注册的边界预测提供者或固定采样网格。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="BoundarySourceId"/> 仅能由运行时装配入口签发，外部代码无法通过公开构造器伪造。
/// 句柄内部持有运行实例独占的作用域引用令牌；即使两次重放使用相同的 <see cref="RuntimeId"/>，
/// 跨运行实例句柄也永不相等，并在注册边界触发条件时被严格拒绝。
/// </para>
/// <para>
/// <c>default(BoundarySourceId)</c> 为未初始化值，其 <see cref="IsValid"/> 返回 <see langword="false"/>。
/// </para>
/// </remarks>
[KernelProvenImmutable]
public readonly record struct BoundarySourceId : IComparable<BoundarySourceId>
{
    /// <summary>
    /// 所属运行实例的不可伪造引用令牌；<see langword="null"/> 表示未初始化默认值。
    /// </summary>
    internal readonly RuntimeScopeToken? Scope;

    /// <summary>
    /// 在所属运行实例内跨固定采样网格与预测提供者分配的稠密非负注册索引。
    /// </summary>
    internal readonly int Index;

    /// <summary>
    /// 由运行时装配器在冻结前签发新的边界来源句柄。
    /// </summary>
    /// <param name="scope">所属运行实例作用域令牌。</param>
    /// <param name="index">非负注册索引。</param>
    /// <param name="kind">来源类别，仅允许 <see cref="BoundarySourceKind.Prediction"/> 或 <see cref="BoundarySourceKind.SamplingGrid"/>。</param>
    /// <param name="ns">已校验有效的命名空间名称。</param>
    /// <param name="name">已校验有效的符号名称。</param>
    internal BoundarySourceId(
        RuntimeScopeToken scope,
        int index,
        BoundarySourceKind kind,
        NamespaceId ns,
        SymbolName name)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        if (kind is not (BoundarySourceKind.Prediction or BoundarySourceKind.SamplingGrid))
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"BoundarySourceId only supports Prediction or SamplingGrid kinds, got {kind}."),
                nameof(kind));
        }

        if (!ns.IsValid)
        {
            throw new ArgumentException("NamespaceId must be valid.", nameof(ns));
        }

        if (!name.IsValid)
        {
            throw new ArgumentException("SymbolName must be valid.", nameof(name));
        }

        Scope = scope;
        Index = index;
        Kind = kind;
        Namespace = ns;
        Name = name;
    }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化默认值返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.Id ?? default;

    /// <summary>
    /// 获取该句柄对应的边界来源类别（有效句柄恒为 <see cref="BoundarySourceKind.Prediction"/> 或 <see cref="BoundarySourceKind.SamplingGrid"/>）。
    /// </summary>
    public BoundarySourceKind Kind { get; }

    /// <summary>
    /// 获取边界来源所属的命名空间名称（仅作诊断与分组，不用于授权）。
    /// </summary>
    public NamespaceId Namespace { get; }

    /// <summary>
    /// 获取边界来源的局部符号名称。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取一个值，指示当前句柄是否由有效运行实例签发且类别合法。
    /// </summary>
    public bool IsValid =>
        Scope is not null
        && Index >= 0
        && Kind is BoundarySourceKind.Prediction or BoundarySourceKind.SamplingGrid;

    /// <summary>
    /// 判断当前边界来源句柄是否属于指定的运行实例作用域。
    /// </summary>
    /// <param name="scope">目标运行实例作用域令牌。</param>
    /// <returns>若有效且引用令牌一致则返回 <see langword="true"/>。</returns>
    internal bool BelongsTo(RuntimeScopeToken scope) => IsValid && ReferenceEquals(Scope, scope);

    /// <summary>
    /// 按运行实例作用域引用、注册索引、类别与有效性判断两个边界来源句柄是否相等。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="BoundarySourceId"/>。</param>
    /// <returns>同为未初始化或来自同一运行实例且类别与索引一致时返回 <see langword="true"/>。</returns>
    public bool Equals(BoundarySourceId other) =>
        ReferenceEquals(Scope, other.Scope)
        && Index == other.Index
        && Kind == other.Kind
        && IsValid == other.IsValid;

    /// <summary>
    /// 返回与 <see cref="Equals(BoundarySourceId)"/> 一致的哈希码。
    /// </summary>
    /// <returns>当前句柄的哈希码。</returns>
    public override int GetHashCode() =>
        !IsValid ? 0 : HashCode.Combine(RuntimeHelpers.GetHashCode(Scope!), Index, (int)Kind);

    /// <summary>
    /// 按运行实例标识、来源类别与注册索引提供稳定全序比较；未初始化实例排在所有有效实例之前。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="BoundarySourceId"/>。</param>
    /// <returns>小于 0 表示当前实例在前，0 表示相同位置，大于 0 表示当前实例在后。</returns>
    public int CompareTo(BoundarySourceId other)
    {
        if (!IsValid && !other.IsValid)
        {
            return 0;
        }

        if (!IsValid)
        {
            return -1;
        }

        if (!other.IsValid)
        {
            return 1;
        }

        var runtimeCmp = RuntimeId.CompareTo(other.RuntimeId);
        if (runtimeCmp != 0)
        {
            return runtimeCmp;
        }

        var kindCmp = Kind.CompareTo(other.Kind);
        return kindCmp != 0 ? kindCmp : Index.CompareTo(other.Index);
    }

    /// <summary>
    /// 返回与文化无关的诊断标识文本，格式为 <c>grid:{ns}/{name}#{index}</c> 或 <c>prediction:{ns}/{name}#{index}</c>。
    /// </summary>
    /// <returns>格式化后的诊断字符串；未初始化实例返回 <c>"&lt;uninitialized-boundary-source&gt;"</c>。</returns>
    public override string ToString()
    {
        if (!IsValid)
        {
            return "<uninitialized-boundary-source>";
        }

        var prefix = Kind == BoundarySourceKind.SamplingGrid ? "grid" : "prediction";
        return string.Create(CultureInfo.InvariantCulture, $"{prefix}:{Namespace}/{Name}#{Index}");
    }
}

/// <summary>
/// 描述在某一推进边界时刻重合触发的单个精确来源项（对应 R05）。
/// </summary>
/// <remarks>
/// <c>default(BoundarySource)</c> 与 <see cref="TargetTruncation"/> 等价。
/// 当 <see cref="Kind"/> 为 <see cref="BoundarySourceKind.Prediction"/> 或 <see cref="BoundarySourceKind.SamplingGrid"/> 时，
/// <see cref="SourceId"/> 有值；当 <see cref="Kind"/> 为 <see cref="BoundarySourceKind.ScheduledWork"/> 时，
/// <see cref="DueOperation"/> 有值。
/// </remarks>
[KernelProvenImmutable]
public readonly record struct BoundarySource
{
    private BoundarySource(BoundarySourceKind kind, BoundarySourceId? sourceId, OperationToken? dueOperation)
    {
        Kind = kind;
        SourceId = sourceId;
        DueOperation = dueOperation;
    }

    /// <summary>
    /// 获取该边界来源的类别。
    /// </summary>
    public BoundarySourceKind Kind { get; }

    /// <summary>
    /// 获取对应的预测提供者或固定采样网格句柄（仅当 <see cref="Kind"/> 为 <see cref="BoundarySourceKind.Prediction"/> 或 <see cref="BoundarySourceKind.SamplingGrid"/> 时非空）。
    /// </summary>
    public BoundarySourceId? SourceId { get; }

    /// <summary>
    /// 获取在该边界时刻到期的已安排工作操作令牌（仅当 <see cref="Kind"/> 为 <see cref="BoundarySourceKind.ScheduledWork"/> 时非空）。
    /// </summary>
    public OperationToken? DueOperation { get; }

    /// <summary>
    /// 创建表示外部推进目标时刻截断的边界来源。
    /// </summary>
    /// <returns>类别为 <see cref="BoundarySourceKind.TargetTruncation"/> 的 <see cref="BoundarySource"/>。</returns>
    public static BoundarySource TargetTruncation() =>
        new(BoundarySourceKind.TargetTruncation, sourceId: null, dueOperation: null);

    /// <summary>
    /// 创建表示指定已安排工作操作到期的边界来源。
    /// </summary>
    /// <param name="operation">有效的到期操作令牌。</param>
    /// <returns>类别为 <see cref="BoundarySourceKind.ScheduledWork"/> 的 <see cref="BoundarySource"/>。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="operation"/> 未初始化或无效时抛出。</exception>
    public static BoundarySource ScheduledWork(OperationToken operation)
    {
        if (!operation.IsValid)
        {
            throw new ArgumentException("OperationToken must be valid.", nameof(operation));
        }

        return new(BoundarySourceKind.ScheduledWork, sourceId: null, dueOperation: operation);
    }

    /// <summary>
    /// 创建表示指定边界预测提供者命中的边界来源。
    /// </summary>
    /// <param name="id">有效的预测提供者句柄（<see cref="BoundarySourceId.Kind"/> 必须为 <see cref="BoundarySourceKind.Prediction"/>）。</param>
    /// <returns>类别为 <see cref="BoundarySourceKind.Prediction"/> 的 <see cref="BoundarySource"/>。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="id"/> 无效或类别不是 <see cref="BoundarySourceKind.Prediction"/> 时抛出。</exception>
    public static BoundarySource Prediction(BoundarySourceId id)
    {
        if (!id.IsValid || id.Kind != BoundarySourceKind.Prediction)
        {
            throw new ArgumentException("BoundarySourceId must be a valid Prediction source.", nameof(id));
        }

        return new(BoundarySourceKind.Prediction, sourceId: id, dueOperation: null);
    }

    /// <summary>
    /// 创建表示指定固定采样网格命中的边界来源。
    /// </summary>
    /// <param name="id">有效的采样网格句柄（<see cref="BoundarySourceId.Kind"/> 必须为 <see cref="BoundarySourceKind.SamplingGrid"/>）。</param>
    /// <returns>类别为 <see cref="BoundarySourceKind.SamplingGrid"/> 的 <see cref="BoundarySource"/>。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="id"/> 无效或类别不是 <see cref="BoundarySourceKind.SamplingGrid"/> 时抛出。</exception>
    public static BoundarySource SamplingGrid(BoundarySourceId id)
    {
        if (!id.IsValid || id.Kind != BoundarySourceKind.SamplingGrid)
        {
            throw new ArgumentException("BoundarySourceId must be a valid SamplingGrid source.", nameof(id));
        }

        return new(BoundarySourceKind.SamplingGrid, sourceId: id, dueOperation: null);
    }

    /// <summary>
    /// 返回用于 <see cref="CommitRecord.BoundarySourceTags"/> 的稳定、与文化无关的诊断标签字符串。
    /// </summary>
    /// <returns>
    /// 形如 <c>"target"</c>、<c>"work:{ns}/{name}@{p}"</c>、<c>"grid:{ns}/{name}#{i}"</c>
    /// 或 <c>"prediction:{ns}/{name}#{i}"</c> 的标签文本。
    /// </returns>
    public string ToDiagnosticTag() => Kind switch
    {
        BoundarySourceKind.TargetTruncation => "target",
        BoundarySourceKind.ScheduledWork => DueOperation is { IsValid: true } op
            ? string.Create(CultureInfo.InvariantCulture, $"work:{op.Namespace}/{op.Name}@{op.TargetParticipant.Token}")
            : "work:<invalid>",
        BoundarySourceKind.SamplingGrid => SourceId is { IsValid: true } id ? id.ToString() : "grid:<invalid>",
        BoundarySourceKind.Prediction => SourceId is { IsValid: true } id ? id.ToString() : "prediction:<invalid>",
        _ => string.Create(CultureInfo.InvariantCulture, $"unknown:{(int)Kind}"),
    };

    /// <summary>
    /// 返回与 <see cref="ToDiagnosticTag"/> 一致的诊断字符串表示。
    /// </summary>
    /// <returns>格式化后的边界来源标签。</returns>
    public override string ToString() => ToDiagnosticTag();
}

/// <summary>
/// 封装单次正时长逻辑时间推进选定边界的不可变区间与完整来源归因信息（对应 R05）。
/// </summary>
/// <remarks>
/// <see cref="Sources"/> 完整保留所有在 <see cref="Interval"/> 终点 <see cref="LogicalInterval.End"/>
/// 重合触发的来源，避免多个来源落在同一时刻时丢失归因信息；<see cref="IsPureTruncation"/> 仅在没有任何
/// 采样网格、预测提供者或已安排工作命中终点时为 <see langword="true"/>。
/// </remarks>
public sealed class BoundaryInfo
{
    /// <summary>
    /// 由边界规划器构造不可变边界归因对象。
    /// </summary>
    /// <param name="interval">本次推进的严格正时长半开区间 <c>[Start, End)</c>。</param>
    /// <param name="sources">按确定性顺序排列的全部重合边界来源。</param>
    /// <param name="isTargetReached">指示 <see cref="LogicalInterval.End"/> 是否已抵达本次调用的目标时刻。</param>
    /// <param name="isPureTruncation">指示本次边界是否仅为纯目标截断（无任何语义来源命中）。</param>
    internal BoundaryInfo(
        LogicalInterval interval,
        ImmutableArray<BoundarySource> sources,
        bool isTargetReached,
        bool isPureTruncation)
    {
        Interval = interval;
        Sources = sources.IsDefault ? ImmutableArray<BoundarySource>.Empty : sources;
        IsTargetReached = isTargetReached;
        IsPureTruncation = isPureTruncation;
    }

    /// <summary>
    /// 获取本次推进对应的半开逻辑时间区间 <c>[Start, End)</c>。
    /// </summary>
    public LogicalInterval Interval { get; }

    /// <summary>
    /// 获取在 <see cref="LogicalInterval.End"/> 时刻重合的全部边界来源，按确定性顺序排列：
    /// 先为按注册顺序排列的 <see cref="BoundarySourceKind.SamplingGrid"/>，
    /// 其次为按 <c>(Order, RegistrationIndex)</c> 顺序排列的 <see cref="BoundarySourceKind.Prediction"/>，
    /// 再次为按工作索引顺序去重收集的 <see cref="BoundarySourceKind.ScheduledWork"/>，
    /// 若抵达调用目标时刻则末尾附加 <see cref="BoundarySourceKind.TargetTruncation"/>。
    /// </summary>
    public ImmutableArray<BoundarySource> Sources { get; }

    /// <summary>
    /// 获取一个值，指示 <see cref="LogicalInterval.End"/> 是否等于本次推进请求的目标时刻。
    /// </summary>
    public bool IsTargetReached { get; }

    /// <summary>
    /// 获取一个值，指示本次边界是否为纯调用目标截断边界（当且仅当没有任何采样网格、预测提供者或已安排工作命中终点时为 <see langword="true"/>）。
    /// </summary>
    public bool IsPureTruncation { get; }

    /// <summary>
    /// 判断指定的预测提供者或采样网格句柄是否在本次边界重合触发。
    /// </summary>
    /// <param name="sourceId">待查询的边界来源句柄。</param>
    /// <returns>若 <paramref name="sourceId"/> 有效且出现在 <see cref="Sources"/> 中则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool HasSource(BoundarySourceId sourceId)
    {
        if (!sourceId.IsValid)
        {
            return false;
        }

        foreach (var source in Sources)
        {
            if (source.SourceId is { } id && id.Equals(sourceId))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 判断是否存在任意属于指定 <paramref name="kind"/> 的边界来源在本次边界触发。
    /// </summary>
    /// <param name="kind">待查询的边界来源类别。</param>
    /// <returns>若 <see cref="Sources"/> 中至少有一项匹配 <paramref name="kind"/> 则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool HasKind(BoundarySourceKind kind)
    {
        foreach (var source in Sources)
        {
            if (source.Kind == kind)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 判断指定的已安排工作操作是否在本次边界终点到期。
    /// </summary>
    /// <param name="operation">待查询的操作令牌。</param>
    /// <returns>若 <paramref name="operation"/> 有效且出现在 <see cref="Sources"/> 的到期工作来源中则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool HasDueOperation(OperationToken operation)
    {
        if (!operation.IsValid)
        {
            return false;
        }

        foreach (var source in Sources)
        {
            if (source.DueOperation is { } due && due.Equals(operation))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 按 <see cref="Sources"/> 的确定性顺序生成稳定的诊断来源标签数组，用于写入 <see cref="CommitRecord.BoundarySourceTags"/>。
    /// </summary>
    /// <returns>不可变的诊断标签数组。</returns>
    public ImmutableArray<string> ToDiagnosticTags()
    {
        if (Sources.IsEmpty)
        {
            return ImmutableArray<string>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<string>(Sources.Length);
        foreach (var source in Sources)
        {
            builder.Add(source.ToDiagnosticTag());
        }

        return builder.MoveToImmutable();
    }
}
