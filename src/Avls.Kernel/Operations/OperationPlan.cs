// ============================================================================
// 模块分层：Layer 1 - 资源账本和计划契约 (Avls.Kernel.Operations)
// 文件职责：定义定单位数量、注册及可原子验证的显式变更计划。
// ============================================================================

using System.Collections.Immutable;

namespace Avls.Kernel.Operations;

/// <summary>资源容量的量化方式；不使用浮点量。</summary>
public enum ResourceKind
{
    /// <summary>非负独占额度 0 或 1。</summary>
    Exclusive,
    /// <summary>按整数个单位计数。</summary>
    Discrete,
    /// <summary>用每单位固定刻度表达连续容量。</summary>
    Continuous
}

/// <summary>携带单位的精确资源数量。</summary>
/// <param name="Unit">须与已登记资源单位按 ordinal 匹配。</param>
/// <param name="Ticks">以该资源的每单位刻度计量，必须非负。</param>
public readonly record struct ResourceQuantity(string Unit, long Ticks);

/// <summary>请求显式登记一个尚不存在的资源。</summary>
/// <param name="Id">由注册模块拥有的稳定资源 ID。</param>
/// <param name="Kind">容量类型。</param>
/// <param name="Capacity">初始单位与容量刻度。</param>
/// <param name="TicksPerUnit">每单位刻度；独占及离散必须等于 1，连续为正数。</param>
public readonly record struct ResourceRegistration(ResourceId Id, ResourceKind Kind, ResourceQuantity Capacity,
    long TicksPerUnit = 1);

/// <summary>修改已登记资源的最终容量。</summary>
/// <param name="Id">已登记且获得变更权的资源。</param>
/// <param name="Capacity">保持原单位的最终容量。</param>
public readonly record struct ResourceCapacityChange(ResourceId Id, ResourceQuantity Capacity);

/// <summary>将一对任务和资源的最终持有量设为指定数量，不是增量。</summary>
/// <param name="Operation">需要参与分配的已登记任务。</param>
/// <param name="Resource">已注册资源。</param>
/// <param name="Amount">匹配单位及非负刻度；零表示释放。</param>
public readonly record struct ResourceAllocationChange(OperationId Operation, ResourceId Resource, ResourceQuantity Amount);

/// <summary>已提交的资源容量快照。</summary>
/// <param name="Id">稳定资源 ID。</param>
/// <param name="Kind">不可在注册后改变的量化类型。</param>
/// <param name="Capacity">当前容量及不可改变的注册单位。</param>
/// <param name="TicksPerUnit">注册后的刻度精度。</param>
/// <param name="Revision">最近一次资源定义写入的提交版本。</param>
public sealed record ResourceSnapshot(ResourceId Id, ResourceKind Kind, ResourceQuantity Capacity, long TicksPerUnit, long Revision);

/// <summary>资源账本实际分配的一行，不代表领域需求或优先级。</summary>
/// <param name="Operation">持有者。</param>
/// <param name="Resource">占用的资源。</param>
/// <param name="Amount">正的实际占用数量。</param>
public readonly record struct ResourceAllocation(OperationId Operation, ResourceId Resource, ResourceQuantity Amount);

/// <summary>请求在一个共同草稿内应用的一整套作业与账本变化。</summary>
/// <remarks>每类内同一个键只能出现一次；成功只是暂存，最终是否发布与模块状态、事实一起决定。</remarks>
public sealed class OperationPlan
{
    /// <summary>需要显式注册的新资源。</summary>
    public ImmutableArray<ResourceRegistration> Resources { get; }
    /// <summary>资源最终容量变更。</summary>
    public ImmutableArray<ResourceCapacityChange> Capacities { get; }
    /// <summary>需要新建的任务。</summary>
    public ImmutableArray<OperationStart> Starts { get; }
    /// <summary>已经存在的任务的生命周期变更。</summary>
    public ImmutableArray<OperationChange> Changes { get; }
    /// <summary>任务的显式有效工作量增量。</summary>
    public ImmutableArray<OperationWork> Work { get; }
    /// <summary>资源与任务配对的目标分配。</summary>
    public ImmutableArray<ResourceAllocationChange> Allocations { get; }

    /// <summary>复制全部集合，构造一次不可变计划。</summary>
    /// <param name="resources">新资源注册。</param>
    /// <param name="capacities">最终容量调整。</param>
    /// <param name="starts">需要新建的任务。</param>
    /// <param name="changes">任务生命周期转换。</param>
    /// <param name="work">任务有效工作增量。</param>
    /// <param name="allocations">最终分配或释放。</param>
    public OperationPlan(IEnumerable<ResourceRegistration>? resources = null,
        IEnumerable<ResourceCapacityChange>? capacities = null, IEnumerable<OperationStart>? starts = null,
        IEnumerable<OperationChange>? changes = null, IEnumerable<OperationWork>? work = null,
        IEnumerable<ResourceAllocationChange>? allocations = null)
    {
        Resources = resources?.ToImmutableArray() ?? [];
        Capacities = capacities?.ToImmutableArray() ?? [];
        Starts = starts?.ToImmutableArray() ?? [];
        Changes = changes?.ToImmutableArray() ?? [];
        Work = work?.ToImmutableArray() ?? [];
        Allocations = allocations?.ToImmutableArray() ?? [];
    }
}

/// <summary>计划裁决；拒绝时该边界的其他写入也不可提交。</summary>
public enum OperationPlanCode
{
    /// <summary>全部变更已暂存，待协调边界提交。</summary>
    Applied,
    /// <summary>标识、理由、容量或字段参数不合法。</summary>
    InvalidInput,
    /// <summary>绑定调用者对相关任务或资源没有权限。</summary>
    Unauthorized,
    /// <summary>计划重复键，或尝试重新登记资源或复用任务身份。</summary>
    Duplicate,
    /// <summary>计划引用了不存在的任务。</summary>
    MissingOperation,
    /// <summary>计划引用了未登记资源。</summary>
    MissingResource,
    /// <summary>任务当前阶段与请求的转换或分配不兼容。</summary>
    IllegalState,
    /// <summary>暂停计划未明确说明原有资源是否保留或释放。</summary>
    MissingPauseDisposition,
    /// <summary>数量没有使用登记时的单位。</summary>
    UnitMismatch,
    /// <summary>最终账本的占用超出资源容量。</summary>
    OverCapacity,
    /// <summary>工作量非法、超出刻度可表示范围，或完成条件未满足。</summary>
    InvalidProgress
}

/// <summary>计划裁决和第一个可定位的失败目标。</summary>
/// <param name="Code">暂存成功或非法原因。</param>
/// <param name="Operation">相关任务（如有）。</param>
/// <param name="Resource">相关资源（如有）。</param>
public readonly record struct OperationPlanResult(OperationPlanCode Code, OperationId? Operation = null, ResourceId? Resource = null)
{
    /// <summary>表示此计划所有项均已进入草稿，不表示草稿一定会提交。</summary>
    public bool IsApplied => Code == OperationPlanCode.Applied;
}
