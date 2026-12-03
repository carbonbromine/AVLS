// ============================================================================
// 模块分层：Layer 1 - 逻辑边界与宿主配置 (Avls.Kernel.Hosting)
// 文件职责：声明宿主的确定性区间处理器、事实监听器及运行时预算。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Common;
using Avls.Kernel.Operations;

namespace Avls.Kernel.Hosting;

/// <summary>表示按上一已提交状态演化的半开逻辑区间。</summary>
/// <param name="Start">区间起点，含。</param>
/// <param name="End">区间终点，不含；最终转换在此逻辑时刻执行。</param>
public readonly record struct RuntimeInterval(DateTimeOffset Start, DateTimeOffset End)
{
    /// <summary>区间的逻辑时长，而非真实耗时。</summary>
    public TimeSpan Duration => End - Start;
}

/// <summary>绑定一个模块的可选区间处理器；每个模块至多注册一个。</summary>
public sealed class RuntimeIntervalRegistration
{
    /// <summary>可信宿主选择的状态所有者。</summary>
    public NamespaceId Owner { get; }

    /// <summary>稳定处理顺序，低值在先；相同顺序按模块标识比较。</summary>
    public int Order { get; }

    internal Func<RuntimeTransaction, RuntimeInterval, bool> Handle { get; }

    /// <summary>注册一个在逻辑区间边界上同步运行、无外部副作用的处理器。</summary>
    /// <param name="owner">有效的非内核保留命名空间。</param>
    /// <param name="handle">短时回调；返回 false 则取消整个边界，不提交已暂存修改。</param>
    /// <param name="order">用于跨模块稳定排序的序号。</param>
    /// <exception cref="ArgumentException">命名空间未初始化或为保留值。</exception>
    /// <exception cref="ArgumentNullException">回调未提供。</exception>
    public RuntimeIntervalRegistration(NamespaceId owner, Func<RuntimeTransaction, RuntimeInterval, bool> handle, int order = 0)
    {
        if (!owner.IsValid || owner.IsKernel)
            throw new ArgumentException("模块命名空间无效或为保留值。", nameof(owner));
        ArgumentNullException.ThrowIfNull(handle);
        Owner = owner;
        Handle = handle;
        Order = order;
    }
}

/// <summary>在宿主装配期拍下的运行时服务配置，不包含领域默认值。</summary>
public sealed class RuntimeBoundaryOptions
{
    /// <summary>由宿主提供的区间处理器，按顺序与命名空间排序。</summary>
    public ImmutableArray<RuntimeIntervalRegistration> Intervals { get; }

    /// <summary>独立于写入循环、按注册顺序调用的事实监听器。</summary>
    public ImmutableArray<Func<RuntimeFact, ValueTask>> Observers { get; }

    /// <summary>单次推进最多提交的非空区间数，正整数。</summary>
    public int MaxBoundariesPerAdvance { get; }

    /// <summary>提交后等待或正在分发的最大事实总数；单次边界也不能超此上限。</summary>
    public int OutboxCapacity { get; }

    /// <summary>监听器从首次事实触发后续命令或推进的最大深度；零表示禁止因果提交。</summary>
    public int MaxCausalDepth { get; }

    /// <summary>显式允许跨所有者协调既有任务和资源的绑定关系，不包含领域状态写权限。</summary>
    public ImmutableHashSet<RuntimePlanGrant> PlanGrants { get; }

    /// <summary>验证并冻结宿主配置，缺省不安装任何回调。</summary>
    /// <param name="intervals">区间处理器，模块不能重复；空表示没有区间处理。</param>
    /// <param name="observers">事实监听器；空表示不保留事实历史。</param>
    /// <param name="maxBoundariesPerAdvance">每条推进调用的非空边界数上限，必须为正。</param>
    /// <param name="outboxCapacity">等待和 in-flight 的事实条目容量，必须为正。</param>
    /// <param name="maxCausalDepth">监听器派生的命令深度上限，必须非负。</param>
    /// <param name="planGrants">可信宿主可选的跨所有者计划授权。两端必须为非保留命名空间。</param>
    /// <exception cref="ArgumentException">注册项无效或区间模块重复。</exception>
    /// <exception cref="ArgumentOutOfRangeException">预算不合法。</exception>
    public RuntimeBoundaryOptions(IEnumerable<RuntimeIntervalRegistration>? intervals = null,
        IEnumerable<Func<RuntimeFact, ValueTask>>? observers = null,
        int maxBoundariesPerAdvance = 1024, int outboxCapacity = 256, int maxCausalDepth = 8,
        IEnumerable<RuntimePlanGrant>? planGrants = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBoundariesPerAdvance);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outboxCapacity);
        ArgumentOutOfRangeException.ThrowIfNegative(maxCausalDepth);
        var registered = intervals?.ToArray() ?? [];
        Observers = observers?.ToImmutableArray() ?? [];
        if (registered.Any(x => x is null) || Observers.Any(x => x is null))
            throw new ArgumentException("区间处理器和事实监听器不能为空元素。");
        if (registered.Select(x => x.Owner).Distinct().Count() != registered.Length)
            throw new ArgumentException("每个模块最多注册一个区间处理器。", nameof(intervals));
        Intervals = [.. registered.OrderBy(x => x.Order).ThenBy(x => x.Owner)];
        MaxBoundariesPerAdvance = maxBoundariesPerAdvance;
        OutboxCapacity = outboxCapacity;
        MaxCausalDepth = maxCausalDepth;
        PlanGrants = planGrants?.ToImmutableHashSet() ?? ImmutableHashSet<RuntimePlanGrant>.Empty;
        if (PlanGrants.Any(x => !x.Coordinator.IsValid || x.Coordinator.IsKernel || !x.Owner.IsValid || x.Owner.IsKernel))
            throw new ArgumentException("计划授权的双方必须是有效且非保留的命名空间。", nameof(planGrants));
    }
}
