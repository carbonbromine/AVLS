// ============================================================================
// 模块分层：Layer 1 - 通用异步执行契约 (Avls.Kernel.Execution)
// 文件职责：定义与领域、设备及实际执行器无关的请求、预算和回执。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Hosting;

namespace Avls.Kernel.Execution;

/// <summary>一个绑定执行组的不可变预算；使用注入时间源的单调时长而非模拟时间。</summary>
public sealed class RuntimeExecutionOptions
{
    /// <summary>已领取的最大任务数，包含已撤销但未确认释放的物理工作。</summary>
    public int Parallelism { get; }
    /// <summary>等待领取的最大请求数，不含已领取项。</summary>
    public int PendingCapacity { get; }
    /// <summary>已结清记录的最大 FIFO 历史窗口；超出后不能保证永久去重。</summary>
    public int HistoryCapacity { get; }
    /// <summary>请求至少等待此时长后方可领取；不会隐式合并不同请求。</summary>
    public TimeSpan Debounce { get; }
    /// <summary>从接纳到领取允许的最大单调等待时长。</summary>
    public TimeSpan MaxQueueWait { get; }
    /// <summary>从领取到提交结果开始允许的单调时长。</summary>
    public TimeSpan LeaseTimeout { get; }

    /// <summary>冻结组的调度预算。</summary>
    /// <param name="parallelism">正整数物理并发上限，缺省单飞但非全局限制。</param>
    /// <param name="pendingCapacity">正整数排队容量。</param>
    /// <param name="historyCapacity">正整数保留回执数量。</param>
    /// <param name="debounce">非负单调等待门槛，缺省为零。</param>
    /// <param name="maxQueueWait">必须大于等待门槛，缺省一分钟。</param>
    /// <param name="leaseTimeout">正时长，缺省一分钟。</param>
    /// <exception cref="ArgumentOutOfRangeException">容量或预算非法。</exception>
    public RuntimeExecutionOptions(int parallelism = 1, int pendingCapacity = 32, int historyCapacity = 128,
        TimeSpan? debounce = null, TimeSpan? maxQueueWait = null, TimeSpan? leaseTimeout = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(parallelism);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pendingCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(historyCapacity);
        Parallelism = parallelism;
        PendingCapacity = pendingCapacity;
        HistoryCapacity = historyCapacity;
        Debounce = debounce ?? TimeSpan.Zero;
        MaxQueueWait = maxQueueWait ?? TimeSpan.FromMinutes(1);
        LeaseTimeout = leaseTimeout ?? TimeSpan.FromMinutes(1);
        if (Debounce < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(debounce));
        if (MaxQueueWait <= Debounce) throw new ArgumentOutOfRangeException(nameof(maxQueueWait));
        if (LeaseTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(leaseTimeout));
    }
}

/// <summary>与执行器无关的请求信封，所有者由执行组绑定而不是载荷声明。</summary>
public sealed class RuntimeExecutionRequest
{
    /// <summary>组内稳定、非空请求标识；明确重试应使用新 ID。</summary>
    public Guid Id { get; }
    /// <summary>同一绑定组的可选幂等键；不代替请求标识。</summary>
    public string? IdempotencyKey { get; }
    /// <summary>规划时相关的已提交版本；结果处理器自行判断业务有效性。</summary>
    public long? RelatedRevision { get; }
    /// <summary>自接纳起的可选单调有效期；适用于排队与租约，不能延长组预算。</summary>
    public TimeSpan? ValidFor { get; }
    /// <summary>已脱离原文档的不透明 JSON。</summary>
    public JsonElement? Payload { get; }

    /// <summary>验证稳定标识、相关版本并独立持有 JSON。</summary>
    /// <param name="id">非空请求标识。</param>
    /// <param name="idempotencyKey">符合本地键规则的可选重放标识。</param>
    /// <param name="relatedRevision">可选的非负规划版本。</param>
    /// <param name="payload">需要克隆的不可变 JSON。</param>
    /// <param name="validFor">可选的正单调有效时长；到期不再接纳结果。</param>
    /// <exception cref="ArgumentException">请求标识、幂等键或 JSON 非法。</exception>
    /// <exception cref="ArgumentOutOfRangeException">规划版本为负数或有效期不为正。</exception>
    public RuntimeExecutionRequest(Guid id, string? idempotencyKey = null, long? relatedRevision = null,
        JsonElement? payload = null, TimeSpan? validFor = null)
    {
        if (id == Guid.Empty) throw new ArgumentException("请求标识不能为空。", nameof(id));
        if (relatedRevision < 0) throw new ArgumentOutOfRangeException(nameof(relatedRevision));
        if (validFor <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(validFor));
        Id = id;
        IdempotencyKey = idempotencyKey is null ? null : RuntimeCommand.RequireKey(idempotencyKey, nameof(idempotencyKey));
        RelatedRevision = relatedRevision;
        ValidFor = validFor;
        Payload = payload is { } json ? RuntimeCommand.CloneJson(json, nameof(payload)) : null;
    }

    internal bool SameRequest(RuntimeExecutionRequest other) =>
        Id == other.Id && IdempotencyKey == other.IdempotencyKey && RelatedRevision == other.RelatedRevision &&
        ValidFor == other.ValidFor &&
        string.Equals(Payload?.GetRawText(), other.Payload?.GetRawText(), StringComparison.Ordinal);
}

/// <summary>执行组接纳状态；接纳不代表领域动作已执行。</summary>
public enum ExecutionAdmission
{
    /// <summary>新请求已排队。</summary>
    Enqueued,
    /// <summary>相同信封已经存在，返回当前已知结果。</summary>
    Duplicate,
    /// <summary>同一稳定身份对应不同信封。</summary>
    Conflict,
    /// <summary>待领队列已满，未接纳本次请求。</summary>
    QueueFull
}

/// <summary>执行组记录的技术生命周期，不等于任务、感知或行为状态。</summary>
public enum ExecutionStatus
{
    /// <summary>等待领取。</summary>
    Queued,
    /// <summary>已领取，工作者持有物理槽。</summary>
    Leased,
    /// <summary>结果已接受并正在写队列等待校验；不能再由本执行组撤销。</summary>
    Completing,
    /// <summary>最新一次结果命令成功提交。</summary>
    Succeeded,
    /// <summary>已取消；迟到结果不再提交。</summary>
    Cancelled,
    /// <summary>排队等待或租约已耗尽；不接受结果。</summary>
    Expired,
    /// <summary>工作者标记失败或运行时交付异常。</summary>
    Failed,
    /// <summary>命令已进入协调器但未提交，附带真实裁决。</summary>
    ResultRejected
}

/// <summary>当前请求状态及可用结果；不能据此绕过协调器的状态校验。</summary>
/// <param name="Id">请求标识。</param>
/// <param name="Status">记录读取时的技术状态。</param>
/// <param name="RetainsSlot">物理槽是否仍被保留。</param>
/// <param name="CommandResult">结果命令的裁决（若已经返回）。</param>
/// <param name="Code">可选的失败或技术原因。</param>
public sealed record RuntimeExecutionReceipt(Guid Id, ExecutionStatus Status, bool RetainsSlot,
    RuntimeCommandResult? CommandResult = null, string? Code = null);

/// <summary>入队裁决和可用的现有记录。</summary>
/// <param name="Admission">是否接纳本次请求。</param>
/// <param name="Receipt">已接纳或重放时的状态视图。</param>
public readonly record struct RuntimeExecutionAdmission(ExecutionAdmission Admission, RuntimeExecutionReceipt? Receipt);
