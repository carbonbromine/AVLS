// ============================================================================
// 模块分层：Layer 4 - 事件微内核顶层装配与门面聚合层 (Avls.Kernel.Events)
// 文件职责：定义事件子系统统一配置选项记录 (EventKernelOptions)，集中管理单飞邮箱
//           防抖时间窗、最大批等待时长、施密特回差、自定义紧迫度水位带、命名空间权重
//           及插件订阅异常可观测回调钩子。
//
// 设计说明：
//   采用不可变初始化属性记录（sealed record + init），既提供开箱即用的生产级默认参数
//   （3s 防抖 / 8s 最大合并等待 / 0.05 施密特回差），又支持通过 with 表达式为倍速仿真
//   或毫秒级确定性单元测试派生无抖动定制配置。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Events.Gatekeeping;
using Avls.Kernel.Events.Routing;

namespace Avls.Kernel.Events;

/// <summary>
/// 表示组装微内核事件与持续进程子系统（<see cref="EventKernelSubsystem"/>）时的全局可调参数配置包。
/// </summary>
public sealed record EventKernelOptions
{
    /// <summary>
    /// 获取认知邮箱的滑动防抖合并时间窗（默认 3 秒；单元测试可设为 <see cref="TimeSpan.Zero"/> 实现无等待立即封帧）。
    /// </summary>
    public TimeSpan DebounceWindow { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 获取认知邮箱自首条唤醒事件进入起允许合并等待的最大上限时长（默认 8 秒，须大于等于 <see cref="DebounceWindow"/>）。
    /// </summary>
    public TimeSpan MaxBatchWait { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// 获取施密特紧迫度监测器的退档回差裕度（区间 <c>[0.0, 1.0]</c>，默认 <c>0.05</c>）。
    /// </summary>
    public double SchmittHysteresisMargin { get; init; } = 0.05;

    /// <summary>
    /// 获取可选的自定义施密特紧迫度水位带规则列表（须按阈值严格升序排列）；为 <see langword="null"/> 时采用内置三档默认配置。
    /// </summary>
    public IReadOnlyList<UrgencyBandRule>? CustomUrgencyBands { get; init; }

    /// <summary>
    /// 获取可选的各插件命名空间初始紧迫度缩放权重字典；未配置的命名空间默认权重为 <c>1.0</c>。
    /// </summary>
    public IReadOnlyDictionary<NamespaceId, double>? NamespaceUrgencyWeights { get; init; }

    /// <summary>
    /// 获取可选的插件事件订阅异常外部观测回调（当任一订阅处理器抛出未捕获异常被总线沙箱隔离时同步通知）。
    /// </summary>
    public Action<SubscriberFaultRecord>? FaultObserver { get; init; }
}
