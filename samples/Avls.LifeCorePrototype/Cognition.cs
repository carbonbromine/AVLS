// ============================================================================
// 模块分层：Domain / Plugin - 认知（Avls.LifeCorePrototype）
// 文件职责：处理到期与异步回包，约束可转发动作，避免模型借用认知插件的其他授权。
// ============================================================================

using System.Text.Json;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Avls.Life.Work;
using Avls.Framework;

namespace Avls.LifeCorePrototype;

/// <summary>感知触发的认知建议。请求代次是发起时观察到的路线，不取代执行时核验。</summary>
/// <param name="RequestId">请求序号。</param>
/// <param name="RouteGenerationSnapshot">发起时的路线代次。</param>
/// <param name="Reason">触发原因。</param>
/// <param name="CreatedAt">创建刻度。</param>
/// <param name="ExpiresAt">截止刻度。</param>
/// <param name="Status">当前请求状态。</param>
/// <param name="Resolution">处置结果，待处理时为空。</param>
public sealed record AdviceRequest(int RequestId, int RouteGenerationSnapshot, string Reason, long CreatedAt,
    long ExpiresAt, CognitiveRequestStatus Status, string? Resolution);

/// <summary>认知验收投影，模型只查询仍在等待的请求。</summary>
/// <param name="Requests">按创建顺序排列的请求。</param>
/// <param name="AppliedKeys">已经成功应用的响应键。</param>
/// <param name="TimeoutAuditLog">超时处置看到的客观位置。</param>
public sealed record AdviceReport(List<AdviceRequest> Requests, List<string> AppliedKeys, List<string> TimeoutAuditLog);

/// <summary>校验异步建议，及时响应与超时处置都在短事务中完成。</summary>
/// <remarks>不接受任意动作转发。对外部名称直接执行嵌套调用会让模型借用认知的受信权限。</remarks>
[Plugin("cognition")]
public sealed partial class AdvicePlugin : IAvlsPlugin
{
    private static readonly StateRef<int> LastId = StateRef.Define("last_id", 0);
    private static readonly StateRef<AdviceReport> Ledger = StateRef.Define("ledger", new AdviceReport([], [], []));

    /// <summary>模型可读待处理项和提交建议，不能写入超时日志。</summary>
    /// <param name="builder">装配期声明。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("health");
        builder.Require("travel");
        builder.Require("perception");
        builder.Grant("create_request", "perception", Access.Invoke);
        builder.Grant("get_pending_requests", "llm", Access.Query);
        builder.Grant("submit_decision", "llm", Access.Execute);
        builder.Grant("inspect", "audit", Access.Query);
    }

    [Transaction("create_request", Description = "根内登记五分钟后到期的建议。")]
    [Export]
    private void Create(PluginTransactionContext ctx, [Description("刺激摘要")] string reason)
    {
        var ledger = ctx.States.Get(Ledger);
        // 次序来自独立单调序号，淘汰历史不重用身份。活跃请求满时拒绝可选复核。
        if (ledger.Requests.Count(r => r.Status == CognitiveRequestStatus.Pending) >= Retention.ActiveLimit) return;
        int id = checked(ctx.States.Get(LastId) + 1);
        ctx.States.Set(LastId, id);
        var expiry = ctx.Now + TimeSpan.FromMinutes(5);
        var route = ctx.Query(new("travel.get_route_status")).Result.ReadAs<RouteView>();
        ledger.Requests.Add(new(id, route.RouteGeneration, Retention.Summary(reason), ctx.Now.Ticks, expiry.Ticks, CognitiveRequestStatus.Pending, null));
        ctx.States.Set(Ledger, ledger);
        ctx.Schedule("timeout", expiry, new { id });
    }

    [Transaction("timeout", Modes = Access.Schedule)]
    private void Timeout(PluginTransactionContext ctx, int id)
    {
        // 1. 同刻到站边界先于到期任务。响应已完成时只消费排期，不能覆盖既有结果。
        var ledger = ctx.States.Get(Ledger);
        int index = ledger.Requests.FindIndex(r => r.RequestId == id);
        if (index < 0) return;
        var request = ledger.Requests[index];
        if (request.Status != CognitiveRequestStatus.Pending) return;
        var route = ctx.Query(new("travel.get_route_status")).Result.ReadAs<RouteView>();
        bool atStop = route.Phase == TravelPhase.AtStopB;
        ledger.Requests[index] = request with
        {
            Status = CognitiveRequestStatus.TimedOutFallback,
            Resolution = atStop ? "fallback:clinic-route-from-StopB" : "fallback:ack"
        };
        Retention.Append(ledger.TimeoutAuditLog, $"timeout_fallback@{ctx.Now}:location={route.Location}:stopB_already_arrived={atStop}", 32);
        Retention.Trim(ledger.Requests);
        ctx.States.Set(Ledger, ledger);
        // 2. 只在已抵达乙站的严重事件中安排后续行程，普通复查超时不得重复请求重症照护。
        if (atStop && request.Reason == "acute-severe-illness-on-bus")
        {
            ctx.Invoke(new("health.request_icu"));
            ctx.Invoke(new("travel.start_clinic"));
        }
    }

    [Transaction("submit_decision", Modes = Access.Execute, Description = "校验路线代次、有效期及响应幂等性。", Consumable = true)]
    [Export]
    private string Submit(PluginTransactionContext ctx,
        [Description("请求序号")][Range(1, int.MaxValue)] int requestId,
        [Description("推理时看到的路线代次")][Range(1, int.MaxValue)] int expectedRouteGeneration,
        [Description("响应幂等键")][StringLength(128, MinimumLength = 1)] string responseKey,
        [Description("下车或确认")][StringLength(128, MinimumLength = 1)] string actionName,
        [Description("仅下车时指定目标站")][StringLength(64, MinimumLength = 1)] string? targetStop)
    {
        // 1. 响应序号、时效和路线各自校验，不能用时间新鲜度代替路线代次。
        var ledger = ctx.States.Get(Ledger);
        if (ledger.AppliedKeys.Contains(responseKey)) return "duplicate-idempotent";
        int index = ledger.Requests.FindIndex(r => r.RequestId == requestId);
        if (index < 0) ctx.Reject("REQUEST_NOT_FOUND", "请求不存在。");
        var request = ledger.Requests[index];
        if (request.Status == CognitiveRequestStatus.TimedOutFallback || ctx.Now.Ticks > request.ExpiresAt)
            ctx.Reject("REQUEST_EXPIRED", "已到期。");
        if (request.Status != CognitiveRequestStatus.Pending) return "already-settled-idempotent";
        if (ctx.Query(new("travel.get_route_status")).Result.ReadAs<RouteView>().RouteGeneration != expectedRouteGeneration)
            ctx.Reject("STALE_ROUTE_GENERATION", "路线已切换。");

        // 2. 显式限定能从模型转发的动作，再由目标插件在当前草稿上检查站点。
        if (actionName == "travel.request_exit_at")
        {
            if (string.IsNullOrWhiteSpace(targetStop)) ctx.Reject("MISSING_TARGET_STOP", "缺少下车站点。");
            ctx.Invoke(new("travel.request_exit_at"), new { stop = targetStop });
        }
        else if (actionName != "ack")
        {
            ctx.Reject("UNAUTHORIZED_ACTION", "该动作不允许通过认知建议转发。");
        }

        // 3. 只有成功动作能消耗请求和幂等键，任何上层拒绝都回滚二者。
        Retention.Append(ledger.AppliedKeys, responseKey, 16);
        ledger.Requests[index] = request with { Status = CognitiveRequestStatus.Completed, Resolution = actionName };
        Retention.Trim(ledger.Requests);
        ctx.States.Set(Ledger, ledger);
        return $"accepted:{actionName}";
    }

    [Query("get_pending_requests", Description = "读取仍需建议的请求。")]
    [Export]
    private List<AdviceRequest> Pending(PluginQueryContext ctx) =>
        ctx.States.Get(Ledger).Requests.FindAll(r => r.Status == CognitiveRequestStatus.Pending);

    [Query("inspect", Description = "验收响应与超时结算。")]
    [Export]
    private AdviceReport Inspect(PluginQueryContext ctx) => ctx.States.Get(Ledger);
}

/// <summary>用受限工具客户端模拟模型，不保存任何应用管理入口。</summary>
/// <param name="client">由应用绑定到模型主体的客户端。</param>
public sealed class ScriptedLlmAdapter(CapabilityClient client)
{
    /// <summary>返回刚发现的能力。结果可能在真正调用前失效。</summary>
    /// <returns>静态授权和动态可用性过滤后的工具。</returns>
    public IReadOnlyList<CapabilityContract> DiscoverCapabilities() => client.Discover();

    /// <summary>顺序读取公开上下文，调用之间允许出现新的提交。</summary>
    /// <returns>当前待处理请求、路线和工作状态。</returns>
    /// <exception cref="InvalidOperationException">任一必要查询未成功。</exception>
    public (List<AdviceRequest> Requests, RouteView Route, WorkReport Work) ObserveWorldContext() =>
        (Read<List<AdviceRequest>>("cognition.get_pending_requests"), Read<RouteView>("travel.get_route_status"),
            Read<WorkReport>("work.get_status"));

    private T Read<T>(string name) where T : class =>
        client.Query(new(name)).Result.ReadAs<T>() ?? throw new InvalidOperationException("模型查询被拒绝。");

    /// <summary>提交真实的异步决策请求，返回实际结算回执。</summary>
    /// <param name="requestId">目标请求编号。</param>
    /// <param name="expectedRouteGeneration">观察时的路线代次。</param>
    /// <param name="responseKey">响应唯一键。</param>
    /// <param name="actionName">提交的动作名。</param>
    /// <param name="targetStop">下车站点，确认时为空。</param>
    /// <returns>成功、拒绝或故障的结构化结果。</returns>
    public Task<CallResult<JsonElement>> DecideAsync(int requestId, int expectedRouteGeneration, string responseKey,
        string actionName, string? targetStop = null) =>
        client.ExecuteAsync(new("cognition.submit_decision"), new { requestId, expectedRouteGeneration, responseKey, actionName, targetStop });
}
