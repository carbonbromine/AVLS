// ============================================================================
// 模块分层：A0 生活领域纯数据契约层 - 有限资源需求 profile (Avls.Life.Core.Profiles)
// 文件职责：定义有限档位（None/Light/Moderate/Heavy/Full）与不可变五维资源需求
//           profile；只声明 Executive/Visual/Auditory/Verbal/Motor 需求与前景需求，
//           不包含任何实际分配、容量、求分或抢占结果。
// ============================================================================

using Avls.Life.Core.Common;

namespace Avls.Life.Core.Profiles;

/// <summary>
/// 定义 Life Core 内部统一的有限资源需求档位，并固定映射到 <c>0/10/30/60/100</c>。
/// </summary>
/// <remarks>
/// <para>该档位只是领域声明，不是内核分配单位，也不表示实际获得的资源数量。</para>
/// <para>枚举底层整数即需求值，构造 <see cref="ResourceDemandProfile"/> 时可直接复用；
/// 禁止业务方在核心 profile 中散落浮点魔法值。</para>
/// </remarks>
public enum ResourceDemandLevel
{
    /// <summary>
    /// 无需求，映射值 <c>0</c>。
    /// </summary>
    None = 0,

    /// <summary>
    /// 轻量需求，映射值 <c>10</c>。
    /// </summary>
    Light = 10,

    /// <summary>
    /// 中度需求，映射值 <c>30</c>。
    /// </summary>
    Moderate = 30,

    /// <summary>
    /// 重度需求，映射值 <c>60</c>。
    /// </summary>
    Heavy = 60,

    /// <summary>
    /// 满额需求，映射值 <c>100</c>。
    /// </summary>
    Full = 100
}

/// <summary>
/// 表示一个活动模式对五维认知资源的不可变需求 profile。
/// </summary>
/// <remarks>
/// <para>语义边界：本类型只声明“需要多少”，不声明“已经分配多少”。<see cref="RequiresForeground"/>
/// 表示该模式主观上需要主要前景焦点，而不是已经获得前景资源；实际分配仍由内核资源账本与
/// 后续 A1 计划决定。</para>
/// <para>数值边界：五个维度均为闭区间 <c>[0, 100]</c> 的整数，构造期越界直接抛异常，
/// 不做静默钳制；不存在 <c>double</c>、<c>NaN</c> 或无穷大。</para>
/// <para>不可变性：属性全部只读，无集合、无分配表、无容量或刷新方法；可作为只读需求声明安全共享。</para>
/// <para>A0 不实现资源注册、模式注册表、求分、分配或降级/抢占算法。</para>
/// </remarks>
public sealed record ResourceDemandProfile
{
    /// <summary>
    /// 获取 Executive（受控决策、工作记忆与思考）维度的相对需求，取值闭区间 <c>[0, 100]</c>。
    /// </summary>
    public int Executive { get; }

    /// <summary>
    /// 获取 Visual（视觉处理）维度的相对需求，取值闭区间 <c>[0, 100]</c>。
    /// </summary>
    public int Visual { get; }

    /// <summary>
    /// 获取 Auditory（听觉处理）维度的相对需求，取值闭区间 <c>[0, 100]</c>。
    /// </summary>
    public int Auditory { get; }

    /// <summary>
    /// 获取 Verbal（语言加工）维度的相对需求，取值闭区间 <c>[0, 100]</c>。
    /// </summary>
    public int Verbal { get; }

    /// <summary>
    /// 获取 Motor（动作控制）维度的相对需求，取值闭区间 <c>[0, 100]</c>。
    /// </summary>
    public int Motor { get; }

    /// <summary>
    /// 指示该模式是否需要主要前景焦点；这是领域需求标记，不是实际分配结果，
    /// 也不保证一定能获得前景。
    /// </summary>
    public bool RequiresForeground { get; }

    /// <summary>
    /// 使用五个具体整数需求量构造 profile。
    /// </summary>
    /// <param name="executive">Executive 需求，必须落在闭区间 <c>[0, 100]</c>。</param>
    /// <param name="visual">Visual 需求，必须落在闭区间 <c>[0, 100]</c>。</param>
    /// <param name="auditory">Auditory 需求，必须落在闭区间 <c>[0, 100]</c>。</param>
    /// <param name="verbal">Verbal 需求，必须落在闭区间 <c>[0, 100]</c>。</param>
    /// <param name="motor">Motor 需求，必须落在闭区间 <c>[0, 100]</c>。</param>
    /// <param name="requiresForeground">是否需要主要前景焦点；仅表示需求，不表示已分配。</param>
    /// <exception cref="ArgumentOutOfRangeException">当任一维度小于 <c>0</c> 或大于 <c>100</c> 时抛出。</exception>
    public ResourceDemandProfile(
        int executive,
        int visual,
        int auditory,
        int verbal,
        int motor,
        bool requiresForeground)
    {
        Executive = DomainGuard.RequireDemand(executive, nameof(executive));
        Visual = DomainGuard.RequireDemand(visual, nameof(visual));
        Auditory = DomainGuard.RequireDemand(auditory, nameof(auditory));
        Verbal = DomainGuard.RequireDemand(verbal, nameof(verbal));
        Motor = DomainGuard.RequireDemand(motor, nameof(motor));
        RequiresForeground = requiresForeground;
    }

    /// <summary>
    /// 使用有限语义档位构造 profile，并按枚举固定映射转换为 <c>[0, 100]</c> 整数需求。
    /// </summary>
    /// <param name="executive">Executive 档位，必须是已定义枚举值。</param>
    /// <param name="visual">Visual 档位，必须是已定义枚举值。</param>
    /// <param name="auditory">Auditory 档位，必须是已定义枚举值。</param>
    /// <param name="verbal">Verbal 档位，必须是已定义枚举值。</param>
    /// <param name="motor">Motor 档位，必须是已定义枚举值。</param>
    /// <param name="requiresForeground">是否需要主要前景焦点；仅表示需求，不表示已分配。</param>
    /// <returns>按固定档位映射得到的新不可变需求 profile。</returns>
    /// <exception cref="ArgumentOutOfRangeException">当任一档位不是已定义枚举值时抛出。</exception>
    public static ResourceDemandProfile FromLevels(
        ResourceDemandLevel executive,
        ResourceDemandLevel visual,
        ResourceDemandLevel auditory,
        ResourceDemandLevel verbal,
        ResourceDemandLevel motor,
        bool requiresForeground)
    {
        DomainGuard.RequireDefined(executive, nameof(executive));
        DomainGuard.RequireDefined(visual, nameof(visual));
        DomainGuard.RequireDefined(auditory, nameof(auditory));
        DomainGuard.RequireDefined(verbal, nameof(verbal));
        DomainGuard.RequireDefined(motor, nameof(motor));

        return new ResourceDemandProfile(
            (int)executive,
            (int)visual,
            (int)auditory,
            (int)verbal,
            (int)motor,
            requiresForeground);
    }
}
