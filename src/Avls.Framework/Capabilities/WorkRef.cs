// ============================================================================
// 模块分层：Framework - Capabilities（Avls.Framework）
// 文件职责：关联原接纳和终态证据，对调用方隐藏内核句柄，并将取消路由到原宿主安全点。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Execution;

namespace Avls.Framework;

/// <summary>由当前实例签发的工作引用，禁止从公开序号重建。</summary>
/// <remarks>插件获得的是草稿引用，根回滚后失效。外部引用另绑定接纳主体，取消仍由 Kernel 核权。</remarks>
public sealed class WorkRef
{
    internal WorkRef(WorkId id) => Id = id;
    internal WorkRef(WorkId id, CallerPrincipal caller) : this(id) => Caller = caller;
    internal WorkId Id { get; }
    internal CallerPrincipal Caller { get; }

    /// <summary>用于关联日志的签发序号。</summary>
    /// <value>仅在所属运行实例内唯一，不代表 FIFO 次序。</value>
    public long Serial => Id.IssuanceSerial;
}

/// <summary>工作生命周期的有限证据。无论终态是否可查，都不重复交付原执行载荷。</summary>
public enum WorkState
{
    /// <summary>历史已覆盖或停用，不能由此推断成功。</summary>
    UnknownExpired,
    /// <summary>仍在当前工作表，运行状态与此独立。</summary>
    Pending,
    /// <summary>已有成功结算证据。</summary>
    Committed,
    /// <summary>已有业务拒绝结算证据。</summary>
    Rejected,
    /// <summary>已通过独立取消或父根内取消移除。</summary>
    Cancelled,
    /// <summary>引用未签发给该主体或不属于当前运行。</summary>
    Unauthorized
}

public sealed partial class CapabilityClient
{
    // 1. 比较含实例作用域的主体。拒绝时不读取工作表或历史，避免跨身份探知存在性。
    private bool Owns(WorkRef work) => work.Caller == _client.Principal;

    /// <summary>按原工作引用查询已发布的结算证据，适用于接纳后预算耗尽的请求。</summary>
    /// <param name="work">本主体收到的实例内引用。</param>
    /// <returns>查询时的待处理状态或保留期内的终态，不缓存结果载荷。</returns>
    public WorkState Inspect(WorkRef work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (!Owns(work)) return WorkState.Unauthorized;
        // 2. 先取不可变根。若当时已不在表中，相关提交必已写入历史或被覆盖。
        if (_host.GetPendingWorkSnapshot().Any(item => item.Id == work.Id)) return WorkState.Pending;
        foreach (var entry in _host.ReadCommitHistory(new Revision(1)).Commits)
        {
            if (entry.CancelledWork.Contains(work.Id)) return WorkState.Cancelled;
            if (entry.WorkId != work.Id || entry.Source == CommitSource.Admission) continue;
            return entry.Source switch
            {
                CommitSource.Cancel => WorkState.Cancelled,
                CommitSource.RejectionSettlement => WorkState.Rejected,
                CommitSource.Execute or CommitSource.ScheduledWork => WorkState.Committed,
                _ => WorkState.UnknownExpired
            };
        }
        return WorkState.UnknownExpired;
    }

    /// <summary>申请撤销本主体尚未执行的工作，模型主体不得直接取消。</summary>
    /// <param name="work">来自接纳回执的原始引用。</param>
    /// <param name="ct">排队期间的取消信号，接纳后不撤回已经发布的根。</param>
    /// <returns>成功处理时返回是否实际移除，重复取消返回 false。队列满与无权单独报告。</returns>
    public async Task<CallResult<bool>> CancelAsync(WorkRef work, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (_model || !Owns(work)) return Failure<bool>(CallStatus.Unauthorized);
        var receipt = await _host.SubmitCancelAsync(_client, work.Id, ct).ConfigureAwait(false);
        return CancellationResult(receipt);
    }

    internal static CallResult<bool> CancellationResult(CancelReceipt receipt)
    {
        var status = receipt.Status switch
        {
            CancelStatus.Cancelled or CancelStatus.NotFound => CallStatus.Succeeded,
            CancelStatus.Closed => CallStatus.Closed,
            CancelStatus.BudgetExhausted => CallStatus.BudgetExhausted,
            CancelStatus.Faulted => CallStatus.Faulted,
            _ => CallStatus.Unauthorized
        };
        return new(status, receipt.Revision.Value, TimeSpan.FromTicks(receipt.Now.Ticks),
            status == CallStatus.Succeeded, receipt.Status == CancelStatus.Cancelled) { Limit = receipt.Limit };
    }
}
