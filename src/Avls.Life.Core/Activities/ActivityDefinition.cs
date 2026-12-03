// ============================================================================
// 模块分层：A1 - 生活活动装配契约 (Avls.Life.Core.Activities)
// 文件职责：定义活动允许的有限模式、环境条件及领域产出率，不持有资源账本。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Operations;
using Avls.Life.Core.Profiles;

namespace Avls.Life.Core.Activities;

/// <summary>一个经 Life Core 或宿主登记的可执行模式，不代表活动已获得资源。</summary>
public sealed class ActivityModeDefinition
{
    /// <summary>前景、后台或降级；暂停属于协调结果而不是运行 profile。</summary>
    public ExecutionMode Mode { get; }
    /// <summary>五维需求与是否需争取唯一前景。</summary>
    public ResourceDemandProfile Demand { get; }
    /// <summary>分配完全满足时每逻辑 tick 产生的整数工作量；零表示不产生。</summary>
    public long WorkPerTick { get; }
    /// <summary>已登记的额外物理资源需求；与人的感知和焦点无关。</summary>
    public ImmutableArray<ActivityPhysicalDemand> Physical { get; }

    /// <summary>冻结模式所需的 profile、工作量及物理需求。</summary>
    /// <param name="mode">有效且不是 Paused 的运行模式。</param>
    /// <param name="demand">经过领域校准、不可变的五维需求。</param>
    /// <param name="workPerTick">整数工作量速率，非负。</param>
    /// <param name="physical">可选的不同物理资源需求，按 ID 唯一。</param>
    /// <exception cref="ArgumentException">模式、前景语义或物理需求不符契约。</exception>
    /// <exception cref="ArgumentNullException">需求不能为空。</exception>
    /// <exception cref="ArgumentOutOfRangeException">产出率不能为负数。</exception>
    public ActivityModeDefinition(ExecutionMode mode, ResourceDemandProfile demand, long workPerTick = 0,
        IEnumerable<ActivityPhysicalDemand>? physical = null)
    {
        ArgumentNullException.ThrowIfNull(demand);
        ArgumentOutOfRangeException.ThrowIfNegative(workPerTick);
        if (!Enum.IsDefined(mode) || mode == ExecutionMode.Paused ||
            (mode == ExecutionMode.Foreground && !demand.RequiresForeground) ||
            (mode == ExecutionMode.Background && demand.RequiresForeground))
            throw new ArgumentException("执行模式与前景需求不一致。", nameof(mode));
        Physical = physical?.ToImmutableArray() ?? [];
        if (Physical.Any(x => !x.Id.IsValid || string.IsNullOrWhiteSpace(x.Amount.Unit) || x.Amount.Ticks <= 0) ||
            Physical.Select(x => x.Id).Distinct().Count() != Physical.Length)
            throw new ArgumentException("物理需求必须是独立且非零的有效资源。", nameof(physical));
        Mode = mode;
        Demand = demand;
        WorkPerTick = workPerTick;
    }
}

/// <summary>一种活动模式对既有设备或环境资源的请求。</summary>
/// <param name="Id">装配时预登记的物理资源标识。</param>
/// <param name="Amount">使用登记单位的精确数量。</param>
/// <param name="RetainWhilePaused">是否明确在软暂停中保留该物理资源。</param>
public readonly record struct ActivityPhysicalDemand(ResourceId Id, ResourceQuantity Amount, bool RetainWhilePaused = false);

/// <summary>领域活动定义；模式和规则由可信内容装配，运行状态另存于协调事务。</summary>
public sealed class ActivityDefinition
{
    /// <summary>稳定活动类型键。</summary>
    public string Key { get; }
    /// <summary>按优先尝试顺序排列的有限模式，每种模式至多一次。</summary>
    public ImmutableArray<ActivityModeDefinition> Modes { get; }
    /// <summary>为 true 时，活动必须时刻有仍有效的关联情境。</summary>
    public bool RequiresContext { get; }
    /// <summary>该活动执行或恢复时要求的地点；空表示无独立地点要求。</summary>
    public string? RequiredPlace { get; }
    /// <summary>是否允许软暂停。</summary>
    public bool CanPause { get; }
    /// <summary>可选工作量单位；无单位的活动没有有效工作量。</summary>
    public string? WorkUnit { get; }
    /// <summary>可选完成阈值；达到后仍需显式确认完成。</summary>
    public long? CompletionTarget { get; }

    /// <summary>验证模式、进度与环境约束，构造不可变活动定义。</summary>
    /// <param name="key">活动类型键。</param>
    /// <param name="modes">从首选到替代的模式，不能为空。</param>
    /// <param name="requiresContext">是否要求有效情境。</param>
    /// <param name="requiredPlace">可选执行地点。</param>
    /// <param name="canPause">是否允许软暂停。</param>
    /// <param name="workUnit">可选的准确工作量单位。</param>
    /// <param name="completionTarget">可选正整数完成阈值。</param>
    /// <exception cref="ArgumentException">模式表重复或进度契约无效。</exception>
    /// <exception cref="ArgumentNullException">没有提供模式表。</exception>
    public ActivityDefinition(string key, IEnumerable<ActivityModeDefinition> modes, bool requiresContext = false,
        string? requiredPlace = null, bool canPause = true, string? workUnit = null, long? completionTarget = null)
    {
        ArgumentNullException.ThrowIfNull(modes);
        Key = RequireLocalKey(key, nameof(key));
        Modes = [.. modes];
        if (Modes.IsEmpty || Modes.Any(x => x is null) || Modes.Select(x => x.Mode).Distinct().Count() != Modes.Length)
            throw new ArgumentException("活动需提供不重复的有限模式。", nameof(modes));
        if ((completionTarget is not null && (workUnit is null || completionTarget <= 0)) ||
            (workUnit is null && Modes.Any(x => x.WorkPerTick != 0)))
            throw new ArgumentException("工作量必须绑定单位，完成阈值必须为正。", nameof(completionTarget));
        RequiresContext = requiresContext;
        RequiredPlace = requiredPlace is null ? null : RequireLocalKey(requiredPlace, nameof(requiredPlace));
        CanPause = canPause;
        WorkUnit = workUnit is null ? null : RequireLocalKey(workUnit, nameof(workUnit));
        CompletionTarget = completionTarget;
    }

    internal static string RequireLocalKey(string? value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 96 || value != value.Trim() || value.Any(char.IsControl))
            throw new ArgumentException("本地键不能为空、带首尾空白或控制字符，且最长 96 字符。", parameter);
        return value;
    }
}
