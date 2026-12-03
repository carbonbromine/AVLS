// ============================================================================
// 模块分层：A3 - 脚本化认知宿主桥接 (Avls.Life.Core.Cognition)
// 文件职责：将已提交的领域认知请求与 K3 RuntimeExecutionQueue 租约显式衔接；
//           无后台线程、无隐式轮询、无真实模型依赖，完全由调用方按边界推进。
// ============================================================================

using Avls.Kernel.Execution;
using Avls.Kernel.Hosting;
using Avls.Life.Core.Common;

namespace Avls.Life.Core.Cognition;

/// <summary>一次已通过领域复核并持有 K3 物理租约的活跃认知句柄；允许在等待期间自由推进世界时钟。</summary>
public sealed class ClaimedCognitionTurn : IDisposable
{
    private readonly RuntimeCoordinator _runtime;
    private readonly RuntimeClient _client;
    private readonly CognitionModule _cognition;
    private readonly RuntimeExecutionLease _lease;
    private bool _released;

    /// <summary>请求标识。</summary>
    public Guid RequestId => _lease.Request.Id;
    /// <summary>领取时组装的主观观察封帧（不含全知世界快照或原始事实日志）。</summary>
    public CognitionFrame Frame { get; }
    /// <summary>底层 K3 租约的尽力取消令牌。</summary>
    public CancellationToken CancellationToken => _lease.CancellationToken;

    internal ClaimedCognitionTurn(RuntimeCoordinator runtime, RuntimeClient client, CognitionModule cognition,
        RuntimeExecutionLease lease, CognitionFrame frame)
    {
        _runtime = runtime;
        _client = client;
        _cognition = cognition;
        _lease = lease;
        Frame = frame;
    }

    /// <summary>通过 K3 租约提交候选决策，由单写者在最新快照重验；若租约已失效则显式释放领域认知资源。</summary>
    /// <param name="decision">执行器返回的候选高层决策。</param>
    /// <param name="abortIfLeaseNotDelivered">若 K3 租约已过期/取消而未进入协调器，是否同步提交 <c>AbortTurn</c> 释放认知资源。</param>
    /// <returns>K3 最终技术回执。</returns>
    public async ValueTask<RuntimeExecutionReceipt> CompleteAsync(CognitionDecision decision,
        bool abortIfLeaseNotDelivered = true)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var json = CognitionCommands.SerializeDecision(decision);
        var receipt = await _lease.CompleteAsync(json).ConfigureAwait(false);
        _released = true;
        if (abortIfLeaseNotDelivered &&
            receipt.Status is ExecutionStatus.Expired or ExecutionStatus.Cancelled or ExecutionStatus.Failed or ExecutionStatus.ResultRejected)
        {
            await EnsureDomainReleasedAsync(receipt.Code ?? receipt.Status.ToString().ToLowerInvariant()).ConfigureAwait(false);
        }
        return receipt;
    }

    /// <summary>运行脚本化决策委托；若委托抛出异常则释放 K3 租约与领域认知资源，不伪造已读或恢复。</summary>
    /// <param name="executor">只接收主观 <see cref="CognitionFrame"/> 的脚本化执行器。</param>
    /// <returns>K3 最终技术回执。</returns>
    public async ValueTask<RuntimeExecutionReceipt> ExecuteAndCompleteAsync(
        Func<CognitionFrame, CancellationToken, ValueTask<CognitionDecision>> executor)
    {
        ArgumentNullException.ThrowIfNull(executor);
        try
        {
            var decision = await executor(Frame, CancellationToken).ConfigureAwait(false);
            return await CompleteAsync(decision).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
        {
            return await AbortAsync("executor_cancelled").ConfigureAwait(false);
        }
        catch (Exception)
        {
            return await AbortAsync("executor_fault").ConfigureAwait(false);
        }
    }

    /// <summary>显式中止本次认知：释放 K3 物理租约并在协调器中释放认知资源。</summary>
    /// <param name="reason">非空可审计原因码。</param>
    /// <returns>K3 最终技术回执。</returns>
    public async ValueTask<RuntimeExecutionReceipt> AbortAsync(string reason)
    {
        var receipt = _lease.Fail(reason);
        _released = true;
        await EnsureDomainReleasedAsync(reason).ConfigureAwait(false);
        return receipt;
    }

    /// <summary>释放底层 K3 租约（若尚未结清）。</summary>
    public void Dispose()
    {
        if (_released) return;
        _released = true;
        _lease.Dispose();
    }

    private async ValueTask EnsureDomainReleasedAsync(string reason)
    {
        var view = _cognition.Read(_runtime.GetSnapshot());
        if (view.ActiveTurn?.RequestId == RequestId)
        {
            var safeReason = reason.Length <= 64 ? reason : reason[..64];
            await _client.ExecuteAsync(CognitionCommands.AbortTurn(Guid.NewGuid(), RequestId, safeReason))
                .ConfigureAwait(false);
        }
    }
}

/// <summary>无后台线程的确定性脚本化认知协调桥，封装领域提交与 K3 <see cref="RuntimeExecutionQueue"/>。</summary>
public sealed class ScriptedCognitionHost : IDisposable
{
    private readonly RuntimeCoordinator _runtime;
    private readonly RuntimeClient _client;
    private readonly CognitionModule _cognition;

    /// <summary>底层绑定 K3 执行组。</summary>
    public RuntimeExecutionQueue Queue { get; }

    /// <summary>绑定现有运行时、可信生命协调客户端与认知模块。</summary>
    /// <param name="runtime">已装配 <see cref="CognitionModule.Commands"/> 的协调器。</param>
    /// <param name="client">与 <see cref="CognitionModule.Owner"/> 一致的绑定客户端。</param>
    /// <param name="cognition">认知协调模块。</param>
    /// <param name="queueOptions">可选 K3 执行组预算（默认单飞）。</param>
    /// <param name="timeProvider">可选注入单调时间源（与模拟世界钟隔离）。</param>
    public ScriptedCognitionHost(
        RuntimeCoordinator runtime,
        RuntimeClient client,
        CognitionModule cognition,
        RuntimeExecutionOptions? queueOptions = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(cognition);
        if (client.Owner != cognition.Owner)
            throw new ArgumentException("客户端身份必须与认知模块所有者一致。", nameof(client));

        _runtime = runtime;
        _client = client;
        _cognition = cognition;
        Queue = new RuntimeExecutionQueue(client, CognitionCommands.ResultCommandName, queueOptions, timeProvider);
    }

    /// <summary>先在单写协调器提交领域入队，再投递至 K3 执行组（若 K3 拒绝则同步中止领域排队）。</summary>
    public async ValueTask<(RuntimeCommandResult Command, RuntimeExecutionAdmission? Admission)> EnqueueAsync(
        Guid commandId,
        Guid requestId,
        string sessionId,
        IEnumerable<CognitionTrigger> triggers,
        bool requiresResponse = true,
        string? idempotencyKey = null,
        DateTimeOffset? deadline = null,
        ContextId? expectedContext = null,
        Guid? replanOf = null,
        TimeSpan? validFor = null)
    {
        var cmdResult = await _client.ExecuteAsync(CognitionCommands.Enqueue(
            commandId, requestId, sessionId, triggers, requiresResponse, idempotencyKey, deadline, expectedContext, replanOf))
            .ConfigureAwait(false);
        if (cmdResult.Status != RuntimeCommandStatus.Success)
            return (cmdResult, null);

        var admission = Queue.Enqueue(new RuntimeExecutionRequest(
            requestId, idempotencyKey, cmdResult.Revision, validFor: validFor));
        if (admission.Admission is not (ExecutionAdmission.Enqueued or ExecutionAdmission.Duplicate))
        {
            await _client.ExecuteAsync(CognitionCommands.AbortTurn(
                Guid.NewGuid(), requestId, "queue_" + admission.Admission.ToString().ToLowerInvariant()))
                .ConfigureAwait(false);
        }
        return (cmdResult, admission);
    }

    /// <summary>尝试从 K3 领取下一条请求并在协调器内复核有效性；若已过时则释放租约并返回 null（不造观察，T11）。</summary>
    public async ValueTask<ClaimedCognitionTurn?> TryClaimNextAsync(Guid? claimCommandId = null)
    {
        var lease = Queue.TryClaim();
        if (lease is null) return null;

        var res = await _client.ExecuteAsync(CognitionCommands.Claim(
            claimCommandId ?? Guid.NewGuid(), lease.Request.Id)).ConfigureAwait(false);
        if (res.Status != RuntimeCommandStatus.Success)
        {
            lease.Fail(res.Code ?? "claim_rejected");
            return null;
        }

        var view = _cognition.Read(_runtime.GetSnapshot());
        if (view.ActiveTurn is { } active && active.RequestId == lease.Request.Id && active.Frame is { } frame)
            return new ClaimedCognitionTurn(_runtime, _client, _cognition, lease, frame);

        var terminal = view.History.LastOrDefault(x => x.RequestId == lease.Request.Id);
        lease.Fail(terminal?.OutcomeCode ?? "cancelled_before_claim");
        return null;
    }

    /// <summary>释放底层 K3 执行组。</summary>
    public void Dispose() => Queue.Dispose();
}
