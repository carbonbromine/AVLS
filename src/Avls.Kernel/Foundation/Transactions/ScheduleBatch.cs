// ============================================================================
// 模块分层：K0 - Foundation.Transactions（Avls.Kernel.Foundation.Transactions）
// 文件职责：定义同步批量排期的输入和草稿回执，只描述整批结果，不持有独立队列。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Foundation.Transactions;

/// <summary>一次事务内批量排期的单项请求，参数使用与单条排期相同的隔离字节。</summary>
/// <param name="Handle">本运行实例中当前所有者有权排期的能力句柄。</param>
/// <param name="Args">通过能力输入验证的不可变字节，不允许空引用。</param>
/// <param name="DueAt">不早于草稿当前逻辑时刻的绝对到期时间。</param>
/// <param name="RejectionPolicyOverride">仅能力所有者可覆盖拒绝策略，缺省使用目标声明。</param>
public readonly record struct ScheduleRequest(
    TransactionHandle Handle,
    EncodedValue Args,
    LogicalInstant DueAt,
    RejectionPolicy? RejectionPolicyOverride = null);

/// <summary>仅区分批量排期正常返回的三种结果，权限与协议错误仍抛出并投毒。</summary>
public enum ScheduleBatchStatus
{
    /// <summary>整批已写入当前草稿，最终是否生效仍取决于根事务。</summary>
    Accepted,
    /// <summary>至少一个目标当前不可用，整批未排入，未消费工作号。</summary>
    NotAvailable,
    /// <summary>合法且可用，但草稿剩余槽位不足，整批未排入。</summary>
    CapacityExceeded
}

/// <summary>批量排期完成时的只读结果，不可用来证明根事务已经提交。</summary>
/// <remarks>工作号只用于定位，不能授予调用者额外取消权。签发后即使外层回滚也不会复用。</remarks>
public sealed class ScheduleBatchReceipt
{
    internal ScheduleBatchReceipt(ScheduleBatchStatus status, WorkId[]? ids = null)
    {
        Status = status;
        WorkIds = ids is null ? Array.Empty<WorkId>() : Array.AsReadOnly(ids);
    }

    /// <summary>当前帧能否依赖本批草稿已完整就位。</summary>
    public ScheduleBatchStatus Status { get; }

    /// <summary>接受时按请求顺序提供暂定工作号，正常失败时始终为空。</summary>
    public IReadOnlyList<WorkId> WorkIds { get; }
}
