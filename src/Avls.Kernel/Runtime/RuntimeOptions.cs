// ============================================================================
// 模块分层：Layer 1 - Runtime Coordination（Avls.Kernel.Runtime）
// 文件职责：定义运行实例的冻结配置项 RuntimeOptions（含逻辑初始时刻、预算上限、
//           队列容量与有界提交历史容量），并在构造/校验时强制验证全部正整数边界。
//           本文件不读取系统墙钟，不包含任何领域默认策略或宿主环境配置。
// ============================================================================

using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Runtime;

/// <summary>
/// 表示单个 <see cref="KernelRuntime"/> 实例的不可变运行配置与有界执行预算。
/// </summary>
/// <remarks>
/// <para>
/// 所有预算上限均须为严格正整数；<see cref="CommitHistoryCapacity"/> 允许为 <c>0</c>（表示关闭有界历史环缓冲，
/// 仍可通过每次接纳/推进/恢复回执获取对应 <see cref="CommitRecord"/>）。
/// </para>
/// <para>
/// <see cref="InitialInstant"/> 显式指定逻辑时间起点（默认为 <see cref="LogicalInstant.Zero"/>），
/// 绝不隐式读取系统墙钟、日历或默认时区。若需确定性重放且保持 <see cref="RuntimeId"/> 一致，
/// 应显式传入固定的 <see cref="RuntimeId"/>。
/// </para>
/// </remarks>
public sealed record RuntimeOptions
{
    /// <summary>默认最大同步参与者调用深度。</summary>
    public const int DefaultMaxParticipantCallDepth = 16;

    /// <summary>默认最大嵌套试探候选深度（R02）。</summary>
    public const int DefaultMaxCandidateDepth = 8;

    /// <summary>默认单次顶层事务允许的最大候选尝试总数（R02）。</summary>
    public const int DefaultMaxCandidateAttemptsPerTransaction = 64;

    /// <summary>默认活跃与阻塞待处理工作总容量上限。</summary>
    public const int DefaultMaxPendingWork = 4096;

    /// <summary>默认单次顶层事务允许新增的最大派生工作数（含 <c>Defer</c> 与 R06 规则派生）。</summary>
    public const int DefaultMaxDerivedWorkPerTransaction = 256;

    /// <summary>默认单次顶层事务允许暂存的最大事实记录数。</summary>
    public const int DefaultMaxFactsPerTransaction = 256;

    /// <summary>默认外部未接纳等待缓冲区最大容量（R09）。</summary>
    public const int DefaultMaxIngressQueueCapacity = 1024;

    /// <summary>默认单次安全边界接纳排空批量上限（R09）。</summary>
    public const int DefaultMaxIngressAdmissionsPerDrain = 64;

    /// <summary>默认单次 <c>AdvanceTo</c> 调用最多推进的正时长边界数。</summary>
    public const int DefaultMaxBoundariesPerAdvance = 1024;

    /// <summary>默认单次 <c>AdvanceTo</c> 调用最多执行的工作项总数。</summary>
    public const int DefaultMaxWorkItemsPerAdvance = 4096;

    /// <summary>默认同一逻辑时刻内允许累计执行的工作项硬上限（跨批次持久，仅时间推进或显式增配重置）。</summary>
    public const int DefaultMaxWorkItemsPerInstant = 256;

    /// <summary>默认同一逻辑时刻内允许达到的最大微步骤编号（防止无限同刻派生环路）。</summary>
    public const long DefaultMaxMicrostepPerInstant = 64;

    /// <summary>默认有界提交历史环缓冲容量（R10）。</summary>
    public const int DefaultCommitHistoryCapacity = 256;

    /// <summary>
    /// 获取可选的固定运行实例标识；为 <see langword="null"/> 时在 <c>Build()</c> 时生成新的非空 <see cref="Guid"/>。
    /// </summary>
    public RuntimeId? RuntimeId { get; init; }

    /// <summary>
    /// 获取显式配置的初始逻辑时刻；默认为 <see cref="LogicalInstant.Zero"/>。
    /// </summary>
    public LogicalInstant InitialInstant { get; init; } = LogicalInstant.Zero;

    /// <summary>
    /// 获取最大同步参与者调用深度（必须 &gt; 0，默认 16）。
    /// </summary>
    public int MaxParticipantCallDepth { get; init; } = DefaultMaxParticipantCallDepth;

    /// <summary>
    /// 获取最大嵌套试探候选深度（必须 &gt; 0，默认 8）。
    /// </summary>
    public int MaxCandidateDepth { get; init; } = DefaultMaxCandidateDepth;

    /// <summary>
    /// 获取单次顶层事务累计候选尝试总数上限（必须 &gt; 0，默认 64；失败尝试不回滚计数）。
    /// </summary>
    public int MaxCandidateAttemptsPerTransaction { get; init; } = DefaultMaxCandidateAttemptsPerTransaction;

    /// <summary>
    /// 获取活跃待处理工作与阻塞工作合计容量上限（必须 &gt; 0，默认 4096）。
    /// </summary>
    public int MaxPendingWork { get; init; } = DefaultMaxPendingWork;

    /// <summary>
    /// 获取单次顶层事务允许新增的最大派生工作数（必须 &gt; 0，默认 256）。
    /// </summary>
    public int MaxDerivedWorkPerTransaction { get; init; } = DefaultMaxDerivedWorkPerTransaction;

    /// <summary>
    /// 获取单次顶层事务允许记录的最大事实数量（必须 &gt; 0，默认 256）。
    /// </summary>
    public int MaxFactsPerTransaction { get; init; } = DefaultMaxFactsPerTransaction;

    /// <summary>
    /// 获取外部并发提交在正式接纳前的等待队列最大容量（必须 &gt; 0，默认 1024）。
    /// </summary>
    public int MaxIngressQueueCapacity { get; init; } = DefaultMaxIngressQueueCapacity;

    /// <summary>
    /// 获取单次安全提交边界最多连续接纳的外部请求数（必须 &gt; 0，默认 64）。
    /// </summary>
    public int MaxIngressAdmissionsPerDrain { get; init; } = DefaultMaxIngressAdmissionsPerDrain;

    /// <summary>
    /// 获取单次 <c>AdvanceTo</c> 调用允许推进的最大正时长边界数（必须 &gt; 0，默认 1024）。
    /// </summary>
    public int MaxBoundariesPerAdvance { get; init; } = DefaultMaxBoundariesPerAdvance;

    /// <summary>
    /// 获取单次 <c>AdvanceTo</c> 调用允许执行的最大待处理工作项数（必须 &gt; 0，默认 4096）。
    /// </summary>
    public int MaxWorkItemsPerAdvance { get; init; } = DefaultMaxWorkItemsPerAdvance;

    /// <summary>
    /// 获取同一逻辑时刻累计执行工作项上限（必须 &gt; 0，默认 256）。
    /// </summary>
    /// <remarks>
    /// 该计数在 <see cref="CommitRoot"/> 中跨连续 <c>AdvanceTo(now)</c> 批次保持，
    /// 仅当逻辑时间严格前进或调用方通过 <see cref="AdvanceOptions.AdditionalSameInstantWorkBudget"/> 显式追加额度时放行。
    /// </remarks>
    public int MaxWorkItemsPerInstant { get; init; } = DefaultMaxWorkItemsPerInstant;

    /// <summary>
    /// 获取同一逻辑时刻允许执行的最大微步骤编号（必须 &gt; 0，默认 64）。
    /// </summary>
    public long MaxMicrostepPerInstant { get; init; } = DefaultMaxMicrostepPerInstant;

    /// <summary>
    /// 获取有界提交历史环缓冲可保留的最近 <see cref="CommitRecord"/> 条数（必须 &gt;= 0，默认 256）。
    /// </summary>
    public int CommitHistoryCapacity { get; init; } = DefaultCommitHistoryCapacity;

    /// <summary>
    /// 仅供内部验收测试构造版本号极值溢出（§10.1）的初始版本种子；默认 0，不对外公开。
    /// </summary>
    internal long InitialRevisionSeed { get; init; }

    /// <summary>
    /// 仅供内部验收测试构造工作发行序号溢出（§10.1）的初始发行种子；默认 0，不对外公开。
    /// </summary>
    internal long InitialWorkIssuanceSerialSeed { get; init; }

    /// <summary>
    /// 仅供内部验收测试构造逻辑安排序号溢出（§10.1）的初始排序种子；默认 0，不对外公开。
    /// </summary>
    internal long InitialOrderSequenceSeed { get; init; }

    /// <summary>
    /// 校验所有配置项均处于合法范围内，否则抛出 <see cref="ArgumentOutOfRangeException"/> 或 <see cref="ArgumentException"/>。
    /// </summary>
    /// <exception cref="ArgumentException">当显式传入的 <see cref="RuntimeId"/> 无效时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当任一正整数预算 &lt;= 0 或历史容量 &lt; 0 时抛出。</exception>
    public void Validate()
    {
        if (RuntimeId.HasValue && !RuntimeId.Value.IsValid)
        {
            throw new ArgumentException("Explicit RuntimeId in RuntimeOptions must be valid (non-empty Guid).", nameof(RuntimeId));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxParticipantCallDepth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxCandidateDepth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxCandidateAttemptsPerTransaction);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxPendingWork);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxDerivedWorkPerTransaction);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxFactsPerTransaction);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxIngressQueueCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxIngressAdmissionsPerDrain);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxBoundariesPerAdvance);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxWorkItemsPerAdvance);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxWorkItemsPerInstant);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxMicrostepPerInstant);
        ArgumentOutOfRangeException.ThrowIfNegative(CommitHistoryCapacity);
        ArgumentOutOfRangeException.ThrowIfNegative(InitialRevisionSeed);
        ArgumentOutOfRangeException.ThrowIfNegative(InitialWorkIssuanceSerialSeed);
        ArgumentOutOfRangeException.ThrowIfNegative(InitialOrderSequenceSeed);
    }

    /// <summary>
    /// 生成传递给 <see cref="TransactionSession"/> 的单事务预算快照。
    /// </summary>
    internal TransactionLimits ToTransactionLimits() =>
        new(
            MaxParticipantCallDepth,
            MaxCandidateDepth,
            MaxCandidateAttemptsPerTransaction,
            MaxPendingWork,
            MaxDerivedWorkPerTransaction,
            MaxFactsPerTransaction);
}
