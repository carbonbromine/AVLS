// ============================================================================
// 模块分层：K1 - Runtime.Execution（Avls.Kernel.Runtime.Execution）
// 文件职责：定义核心运行实例装配配置 KernelRuntimeOptions 及其边界校验逻辑，仅承载内核
//           核心预算（待处理工作、同刻执行链、调用深度、同步推进与历史缓冲），不含宿主队列配置。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Runtime.Execution;

/// <summary>
/// 配置单个 <see cref="KernelRuntime"/> 的核心安全预算与初始逻辑时间参数。
/// </summary>
/// <remarks>
/// <para>
/// 依 R3.1 宿主拆分决策（R31-D01），并发外部队列容量、批次接纳、切片步数与异步推进请求预算
/// 已迁至独立程序集 <c>Avls.Hosting</c> 的 <c>BoundedKernelHostOptions</c>；本类型仅保留核心事务机预算。
/// </para>
/// <para>
/// 所有正整数容量与预算配置均在装配期（<see cref="KernelRuntimeBuilder"/> 构造与 <c>Build</c> 时）
/// 严格验证，禁止在运行期以截断或静默降级代替显式参数校验。
/// </para>
/// </remarks>
public sealed record KernelRuntimeOptions
{
    /// <summary>
    /// 获取或初始化运行实例的诊断标识；默认为 <see cref="RuntimeId.Default"/>。
    /// </summary>
    public RuntimeId RuntimeId { get; init; } = RuntimeId.Default;

    /// <summary>
    /// 获取或初始化运行实例启动时的唯一初始逻辑时刻；默认为 <see cref="LogicalInstant.Zero"/>。
    /// </summary>
    public LogicalInstant InitialInstant { get; init; } = LogicalInstant.Zero;

    /// <summary>
    /// 获取或初始化待处理工作索引允许保留的最大并发条目数（必须严格大于 0；默认 4096）。
    /// </summary>
    public int MaxPendingWork { get; init; } = 4096;

    /// <summary>
    /// 获取或初始化同一逻辑时刻内允许连续执行的到期工作预算上限（必须严格大于 0；默认 256）。
    /// 该计数跨 <c>AdvanceTo</c> 调用保持，仅在正时间推进提交或显式授予额外额度后重置/放宽。
    /// </summary>
    public int MaxSameInstantWork { get; init; } = 256;

    /// <summary>
    /// 获取或初始化单次顶层事务内允许同步嵌套 <c>Invoke</c> 的最大调用栈深度（必须严格大于 0；默认 16）。
    /// </summary>
    public int MaxInvokeDepth { get; init; } = 16;

    /// <summary>
    /// 获取或初始化单次同步 <c>AdvanceTo</c> 调用默认允许执行的最大步数（必须严格大于 0；默认 1024）。
    /// </summary>
    public int MaxStepsPerAdvance { get; init; } = 1024;

    /// <summary>
    /// 获取或初始化有界循环提交历史缓冲区保留的最近提交记录上限（必须大于或等于 0；默认 256）。
    /// </summary>
    public int CommitHistoryCapacity { get; init; } = 256;

    /// <summary>每个业务值独立的字节上限，初值、输入、写入与回执共享此预算。</summary>
    /// <value>默认 65536 字节，必须为正数，空序列仍合法。</value>
    public int MaxEncodedValueBytes { get; init; } = 65_536;

    internal void Validate()
    {
        if (!RuntimeId.IsValid)
        {
            throw new ArgumentException("KernelRuntimeOptions.RuntimeId must be valid.", nameof(RuntimeId));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxPendingWork);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxEncodedValueBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxSameInstantWork);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxInvokeDepth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxStepsPerAdvance);
        ArgumentOutOfRangeException.ThrowIfNegative(CommitHistoryCapacity);
    }
}
