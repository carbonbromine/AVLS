// ============================================================================
// 模块分层：Host / Adapter - 独立宿主配置（Avls.Hosting）
// 文件职责：定义内核外并发有界宿主配置 BoundedKernelHostOptions，承载外部队列物理容量、
//           安全点批次接纳上限、单切片步数上限以及异步推进请求的步数与提交记录双预算。
// ============================================================================

namespace Avls.Hosting;

/// <summary>
/// 配置 <see cref="BoundedKernelHost"/> 的物理队列容量、安全点切片公平性参数及异步推进双预算。
/// </summary>
/// <remarks>
/// 依 R3.1 决策 R31-D01 与 R31-D03：本配置仅属于内核外宿主程序集 <c>Avls.Hosting</c>，
/// 与核心事务机的 <c>KernelRuntimeOptions</c> 彻底解耦。
/// </remarks>
public sealed record BoundedKernelHostOptions
{
    /// <summary>
    /// 获取或初始化宿主外部接纳队列允许保留的最大物理排队请求数（必须严格大于 0；默认 1024）。
    /// </summary>
    public int MaxIngressQueueCapacity { get; init; } = 1024;

    /// <summary>
    /// 获取或初始化宿主每次安全点接纳阶段最多排空的外部排队请求数（必须严格大于 0；默认 32）。
    /// </summary>
    public int MaxIngressAdmissionsPerBatch { get; init; } = 32;

    /// <summary>
    /// 获取或初始化宿主单次驱动切片在无新外部输入到达时最多连续执行的步数（必须严格大于 0；默认 32）。
    /// 每步结束后若外部队列非空，切片将立即让渡并在下一安全点优先接纳（R31-F02）。
    /// </summary>
    public int MaxAdvanceStepsPerHostSlice { get; init; } = 32;

    /// <summary>
    /// 获取或初始化单次异步 <c>AdvanceToAsync</c> 请求默认允许执行的最大总步数（必须严格大于 0；默认 1024）。
    /// </summary>
    public int DefaultMaxStepsPerAdvanceRequest { get; init; } = 1024;

    /// <summary>
    /// 获取或初始化单次异步 <c>AdvanceToAsync</c> 请求默认允许收集的最大总提交记录数（必须严格大于 0；默认 2048）。
    /// 包含该推进窗口内的接纳、取消、消费结算、业务与时间边界提交，保证回执连续且全程有界（R31-F03）。
    /// </summary>
    public int DefaultMaxCommitsPerAdvanceRequest { get; init; } = 2048;

    /// <summary>同一逻辑时刻允许的累计追加量，正时间推进后重新计算。</summary>
    /// <value>默认 4096，零表示禁止追加。</value>
    public int MaxExtraWorkPerInstant { get; init; } = 4096;

    /// <summary>同一时刻最多成功授额次数，重复凭据不消耗次数。</summary>
    /// <value>默认 16，零表示仅可通过业务取消处理。</value>
    public int MaxRecoveriesPerInstant { get; init; } = 16;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(MaxExtraWorkPerInstant);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxRecoveriesPerInstant);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxIngressQueueCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxIngressAdmissionsPerBatch);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxAdvanceStepsPerHostSlice);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(DefaultMaxStepsPerAdvanceRequest);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(DefaultMaxCommitsPerAdvanceRequest);
    }
}
