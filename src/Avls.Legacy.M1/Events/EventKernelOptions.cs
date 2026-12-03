// ============================================================================
// 模块分层：Layer 3 - 事件微内核顶层装配与门面聚合层 (Avls.Kernel.Events)
// 文件职责：定义事件子系统统一组合配置模型 (EventKernelOptions)，直接复用底层强类型
//           CognitiveInboxOptions 与 SchmittMonitorOptions 消除重复散装参数，并提供面向
//           毫秒级确定性测试与自定义防抖窗口的静态预设工厂。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Events.Gatekeeping;
using Avls.Kernel.Events.Routing;

namespace Avls.Kernel.Events;

/// <summary>
/// 表示组装微内核事件与持续进程子系统（<see cref="EventKernelSubsystem"/>）时的统一可调参数配置包。
/// </summary>
/// <remarks>
/// <para>配置收敛设计：</para>
/// <list type="bullet">
///   <item><description>直接聚合 <see cref="CognitiveInboxOptions"/> 与 <see cref="SchmittMonitorOptions"/>，消除顶层门面与子组件之间的重复平铺属性。</description></item>
///   <item><description>内置 <see cref="DeterministicTest"/> 零防抖静态预设与 <see cref="WithDebounce"/> 快捷工厂，替代历史多参数散装工厂重载。</description></item>
/// </list>
/// </remarks>
public sealed record EventKernelOptions
{
    /// <summary>
    /// 默认最大批次合并等待时长常量（8 秒），用于在 <see cref="WithDebounce"/> 中自适应对齐上限。
    /// </summary>
    private static readonly TimeSpan DefaultMaxBatchWait = TimeSpan.FromSeconds(8);

    /// <summary>
    /// 获取面向毫秒级无抖动确定性单元测试的零延迟预设配置（<c>DebounceWindow = 0</c> 且 <c>MaxBatchWait = 0</c>）。
    /// </summary>
    public static EventKernelOptions DeterministicTest { get; } = WithDebounce(TimeSpan.Zero, TimeSpan.Zero);

    /// <summary>
    /// 获取单飞认知邮箱的滑动防抖时间窗与批次最长合并等待配置（默认 3 秒防抖 / 8 秒上限）。
    /// </summary>
    public CognitiveInboxOptions Inbox { get; init; } = new();

    /// <summary>
    /// 获取施密特紧迫度监测器的三级标准水位阈值、冷却周期与迟滞复位裕量配置。
    /// </summary>
    public SchmittMonitorOptions Monitor { get; init; } = new();

    /// <summary>
    /// 获取可选的自定义紧迫度水位带规则列表（按阈值严格升序排列）；
    /// 当非 <see langword="null"/> 时优先使用该自定义档位表并结合 <see cref="Monitor"/> 的 <see cref="SchmittMonitorOptions.HysteresisMargin"/> 构造监测器。
    /// </summary>
    public IReadOnlyList<UrgencyBandRule>? CustomUrgencyBands { get; init; }

    /// <summary>
    /// 获取可选的各插件命名空间初始紧迫度缩放权重字典；未配置的命名空间默认按权重 <c>1.0</c> 处理。
    /// </summary>
    public IReadOnlyDictionary<NamespaceId, double>? NamespaceUrgencyWeights { get; init; }

    /// <summary>
    /// 获取可选的插件事件订阅异常外部观测回调（当任一订阅处理器抛出未捕获异常被总线沙箱隔离时同步触发）。
    /// </summary>
    public Action<SubscriberFaultRecord>? FaultObserver { get; init; }

    /// <summary>
    /// 快速创建指定防抖时间窗的 <see cref="EventKernelOptions"/> 配置实例，并自动对齐合法的 <see cref="CognitiveInboxOptions.MaxBatchWait"/>。
    /// </summary>
    /// <param name="debounceWindow">目标滑动防抖时间窗（非负；传入 <see cref="TimeSpan.Zero"/> 且未指定 <paramref name="maxBatchWait"/> 时自动将最大等待同步置零）。</param>
    /// <param name="maxBatchWait">可选显式指定的单批次最大合并等待时长；为空时自动按 <paramref name="debounceWindow"/> 与默认 8 秒上限取较大合理值。</param>
    /// <returns>校验合法的 <see cref="EventKernelOptions"/> 实例。</returns>
    /// <exception cref="ArgumentOutOfRangeException">当时间窗为负数，或显式传入的 <paramref name="maxBatchWait"/> 小于 <paramref name="debounceWindow"/> 时抛出。</exception>
    public static EventKernelOptions WithDebounce(TimeSpan debounceWindow, TimeSpan? maxBatchWait = null)
    {
        if (debounceWindow < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounceWindow), debounceWindow, "滑动防抖时间窗不能为负数。");
        }

        var resolvedMaxWait = maxBatchWait
            ?? (debounceWindow == TimeSpan.Zero
                ? TimeSpan.Zero
                : (debounceWindow > DefaultMaxBatchWait ? debounceWindow : DefaultMaxBatchWait));

        if (resolvedMaxWait < debounceWindow)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxBatchWait),
                resolvedMaxWait,
                $"最大批处理等待时间 ({resolvedMaxWait}) 不能小于滑动防抖时间窗 ({debounceWindow})。");
        }

        return new EventKernelOptions
        {
            Inbox = new CognitiveInboxOptions
            {
                DebounceWindow = debounceWindow,
                MaxBatchWait = resolvedMaxWait
            }
        };
    }

    /// <summary>
    /// 完整校验内部 <see cref="Inbox"/> 与 <see cref="Monitor"/> 子配置项的合法性不变式。
    /// </summary>
    /// <exception cref="ArgumentNullException">当 <see cref="Inbox"/> 或 <see cref="Monitor"/> 被显式置为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当内部任一时间窗、水位阈值或冷却参数越界时抛出。</exception>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Inbox);
        ArgumentNullException.ThrowIfNull(Monitor);

        Inbox.Validate();
        if (CustomUrgencyBands is null)
        {
            Monitor.Validate();
        }
    }
}
