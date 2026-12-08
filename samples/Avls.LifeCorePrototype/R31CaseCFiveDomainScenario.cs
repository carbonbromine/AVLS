// ============================================================================
// 模块分层：Sample - R31-L03/L04（Case C）五领域协作、脚本化 LLM 外部闭环与插件扩展（Avls.LifeCorePrototype）
// 文件职责：构建 Health、Work、World、Travel、AttentionBehavior、Perception、Cognition
//           七大权威所有者与仅持有 RuntimeClient 的外部脚本化 LlmAdapter，完整演绎 09:00–09:25
//           自主演化、多维硬容量矢量、过时决策拒绝、同刻到站优先于超时兜底、非瞬移就医与
//           R31-L04 零入侵 Fishing 插件扩展。
// ============================================================================

using System.Globalization;
using System.Text.Json;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.Kernel.Runtime.Scheduling;

namespace Avls.LifeCorePrototype;

/// <summary>
/// 表示三维注意力与执行资源容量矢量（执行控制、听觉通道、运动出行）。
/// </summary>
/// <param name="Executive">执行控制维度容量或分配量。</param>
/// <param name="Auditory">听觉维度容量或分配量。</param>
/// <param name="Locomotion">运动与出行维度容量或分配量。</param>
public readonly record struct CapacityVector(
    double Executive,
    double Auditory,
    double Locomotion);

/// <summary>
/// 表示 Case C 注意力行为聚合中单个活动的资源需求、实际多维分配与运行模式。
/// </summary>
/// <param name="Id">活动标识（如 <c>"work"</c>、<c>"commute"</c>、<c>"music"</c>）。</param>
/// <param name="Priority">优先级（数值越小优先级越高）。</param>
/// <param name="Demand">满载所需多维容量。</param>
/// <param name="MinExecutive">允许继续运行的最低执行控制容量。</param>
/// <param name="Allocated">当前实际分配的多维硬容量。</param>
/// <param name="Mode">当前活动运行模式。</param>
/// <param name="RequiresExplicitResume">
/// 指示该活动因容量冲击暂停后是否必须显式恢复（确保康复恢复容量时内核绝不自动恢复 Work）。
/// </param>
public sealed record VectorActivityEntry(
    string Id,
    int Priority,
    CapacityVector Demand,
    double MinExecutive,
    CapacityVector Allocated,
    ActivityMode Mode,
    bool RequiresExplicitResume);

/// <summary>
/// 表示 Case C 的 <c>AttentionBehavior</c> 权威状态，持有三维硬容量矢量与来源影响表。
/// </summary>
public sealed class CaseCAttentionBehaviorState
{
    /// <summary>获取或设置三维基础容量上限（100, 100, 100）。</summary>
    public CapacityVector BaseCapacity { get; set; } = new(100.0, 100.0, 100.0);

    /// <summary>获取或设置按来源键隔离的多维容量偏移量表。</summary>
    public Dictionary<string, CapacityVector> CapacityEffects { get; set; } = new(StringComparer.Ordinal);

    /// <summary>获取或设置当前注册的全部活动状态表。</summary>
    public Dictionary<string, VectorActivityEntry> Activities { get; set; } = new(StringComparer.Ordinal);

    /// <summary>计算当前三维有效容量上限（各维度均不低于 0）。</summary>
    public CapacityVector EffectiveCapacity
    {
        get
        {
            var exec = BaseCapacity.Executive;
            var aud = BaseCapacity.Auditory;
            var loc = BaseCapacity.Locomotion;
            foreach (var delta in CapacityEffects.Values)
            {
                exec += delta.Executive;
                aud += delta.Auditory;
                loc += delta.Locomotion;
            }

            return new CapacityVector(Math.Max(0.0, exec), Math.Max(0.0, aud), Math.Max(0.0, loc));
        }
    }
}

/// <summary>
/// 表示 Case C 健康子系统的权威不可变状态。
/// </summary>
/// <param name="HealthValue">当前健康值（初始 60.0）。</param>
/// <param name="DecayRatePerMinute">每分钟健康衰减率（初始 2.0/min）。</param>
/// <param name="SevereThreshold">触发重病的临界值（50.0）。</param>
/// <param name="RecoveryThreshold">触发康复预测的临界值（80.0）。</param>
/// <param name="RecoveryRatePerMinute">在诊所接受治疗时的每分钟恢复速率。</param>
/// <param name="Severity">当前真实严重度。</param>
/// <param name="KnownSevere">是否已认知为重病（09:05 重病发生时置为 <see langword="true"/> 并开放 ICU）。</param>
/// <param name="IcuRequestCount">已创建的临床/ICU 请求次数。</param>
/// <param name="IsRecoveringAtClinic">是否已在诊所启动恢复模型。</param>
/// <param name="RecoveredAt">最近一次康复的逻辑时刻（未康复时为 <see langword="null"/>）。</param>
public readonly record struct CaseCHealthState(
    double HealthValue,
    double DecayRatePerMinute,
    double SevereThreshold,
    double RecoveryThreshold,
    double RecoveryRatePerMinute,
    CaseAHealthSeverity Severity,
    bool KnownSevere,
    int IcuRequestCount,
    bool IsRecoveringAtClinic,
    LogicalInstant? RecoveredAt);

/// <summary>
/// 表示 Case C 工作子系统的权威不可变状态。
/// </summary>
/// <param name="Profession">当前职业（初始为 <see cref="WorkProfession.Writer"/>）。</param>
/// <param name="Progress">累计写作任务进度（初始 0.0，全速 +1.0/min）。</param>
/// <param name="TargetProgress">写作任务目标进度（20.0）。</param>
/// <param name="Deadline">写作截止时刻（09:07）。</param>
/// <param name="IsOverdue">指示是否在截止时刻仍未完成而逾期。</param>
/// <param name="NovelsWritten">通过公开作家命令完成的章节计数。</param>
public readonly record struct CaseCWorkState(
    WorkProfession Profession,
    double Progress,
    double TargetProgress,
    LogicalInstant Deadline,
    bool IsOverdue,
    int NovelsWritten);

/// <summary>
/// 表示 Case C 出行子系统所处的阶段状态机。
/// </summary>
public enum TravelPhase
{
    /// <summary>正在乘坐公交车前往办公地。</summary>
    OnBus = 0,

    /// <summary>公交已到达 Stop B，等待下车或转赴诊所。</summary>
    AtStopB = 1,

    /// <summary>正在前往诊所途中（3 km @ 0.5 km/min，严禁瞬移）。</summary>
    EnRouteToClinic = 2,

    /// <summary>已抵达诊所位置。</summary>
    ArrivedAtClinic = 3
}

/// <summary>
/// 表示 Case C 出行子系统的权威状态（经 <see cref="JsonValueCodec{T}"/> 隔离）。
/// </summary>
public sealed class CaseCTravelState
{
    /// <summary>获取或设置当前出行阶段。</summary>
    public TravelPhase Phase { get; set; } = TravelPhase.OnBus;

    /// <summary>获取或设置当前所在位置描述。</summary>
    public string Location { get; set; } = "OnBus";

    /// <summary>获取或设置当前目的地描述。</summary>
    public string Destination { get; set; } = "Office";

    /// <summary>获取或设置距离当前目的地的剩余里程（公里）。</summary>
    public double RemainingKm { get; set; } = 10.0;

    /// <summary>获取或设置累计已行驶里程（公里）。</summary>
    public double MovedKm { get; set; }

    /// <summary>获取或设置当前移动速度（公里/分钟）。</summary>
    public double SpeedKmPerMin { get; set; } = 1.0;

    /// <summary>获取或设置路线代次（站点关闭等拓扑变更时递增）。</summary>
    public int RouteGeneration { get; set; } = 1;

    /// <summary>获取或设置当前路线仍开放停靠的站点列表。</summary>
    public List<string> AvailableStops { get; set; } = ["StopA", "StopB"];

    /// <summary>获取或设置当前临近目标站点名称（存在站点到达预测时非空）。</summary>
    public string? NextStop { get; set; }

    /// <summary>获取或设置距离 <see cref="NextStop"/> 的剩余距离（公里）。</summary>
    public double? DistanceToNextStopKm { get; set; }

    /// <summary>获取或设置已规划下车的目标站点名称。</summary>
    public string? RequestedExitStop { get; set; }

    /// <summary>获取或设置到达 Stop B 的精确逻辑时刻。</summary>
    public LogicalInstant? StopBArrivedAt { get; set; }

    /// <summary>获取或设置到达诊所的精确逻辑时刻。</summary>
    public LogicalInstant? ClinicArrivedAt { get; set; }

    /// <summary>获取或设置同刻顺序审计日志（记录 09:10 Stop B 到达先于超时兜底）。</summary>
    public List<string> ExecutionAuditLog { get; set; } = [];
}

/// <summary>
/// 表示 Case C 世界环境子系统的权威不可变状态。
/// </summary>
/// <param name="RoadClosed">指示 09:02 道路封闭绕行事件是否已发生。</param>
/// <param name="StopAClosed">指示 09:08 Stop A 站点关闭事件是否已发生。</param>
/// <param name="AmbientWeatherTick">与路线/认知无关的环境天气计数（用于验证无关状态变化不使合法决策失效）。</param>
public readonly record struct CaseCWorldState(
    bool RoadClosed,
    bool StopAClosed,
    int AmbientWeatherTick);

/// <summary>
/// 表示 Case C 感知子系统状态。
/// </summary>
public sealed class CaseCPerceptionState
{
    /// <summary>获取或设置已记录的感知刺激摘要列表。</summary>
    public List<string> Stimuli { get; set; } = [];
}

/// <summary>
/// 表示 Case C 认知请求记录。
/// </summary>
/// <param name="RequestId">递增请求编号。</param>
/// <param name="RouteGenerationSnapshot">创建该请求时捕获的路线代次。</param>
/// <param name="Reason">触发原因。</param>
/// <param name="CreatedAt">创建时刻。</param>
/// <param name="ExpiresAt">超时兜底时刻。</param>
/// <param name="Status">当前请求状态。</param>
/// <param name="ResolutionSummary">结算摘要。</param>
public sealed record CaseCCognitiveRequest(
    int RequestId,
    int RouteGenerationSnapshot,
    string Reason,
    LogicalInstant CreatedAt,
    LogicalInstant ExpiresAt,
    CognitiveRequestStatus Status,
    string? ResolutionSummary);

/// <summary>
/// 表示 Case C 认知子系统权威状态。
/// </summary>
public sealed class CaseCCognitionState
{
    /// <summary>获取或设置下一个请求编号。</summary>
    public int NextRequestId { get; set; } = 1;

    /// <summary>获取或设置已生成的认知请求列表。</summary>
    public List<CaseCCognitiveRequest> Requests { get; set; } = [];

    /// <summary>获取或设置已幂等接纳的响应键集合。</summary>
    public HashSet<string> AppliedResponseKeys { get; set; } = new(StringComparer.Ordinal);

    /// <summary>获取或设置累计执行的超时兜底次数。</summary>
    public int FallbackCount { get; set; }

    /// <summary>获取或设置同刻顺序审计日志（用于核对 09:10 到站后立即触发超时兜底）。</summary>
    public List<string> TimeoutAuditLog { get; set; } = [];
}

/// <summary>
/// 表示外部脚本化 LLM 通过 <c>cognition.submit_decision</c> 提交的结构化决策参数。
/// </summary>
/// <param name="RequestId">目标认知请求编号。</param>
/// <param name="ExpectedRouteGeneration">推理依据的路线代次快照。</param>
/// <param name="ResponseKey">幂等去重响应键。</param>
/// <param name="ActionName">模型选定的公共能力名称（如 <c>"travel.request_exit_at"</c> 或 <c>"ack"</c>）。</param>
/// <param name="TargetStop">可选的目标下车站点名（当 <paramref name="ActionName"/> 为下车请求时使用）。</param>
public readonly record struct LlmDecisionArgs(
    int RequestId,
    int ExpectedRouteGeneration,
    string ResponseKey,
    string ActionName,
    string? TargetStop);

/// <summary>
/// 表示只读查询 <c>travel.get_route_status</c> 返回的路线与站点摘要。
/// </summary>
/// <param name="Phase">当前出行阶段。</param>
/// <param name="Location">当前位置。</param>
/// <param name="Destination">当前目的地。</param>
/// <param name="RemainingKm">剩余里程（公里）。</param>
/// <param name="SpeedKmPerMin">当前速度（公里/分钟）。</param>
/// <param name="RouteGeneration">当前路线代次。</param>
/// <param name="AvailableStops">当前仍开放停靠的站点列表。</param>
public sealed record TravelRouteStatusView(
    TravelPhase Phase,
    string Location,
    string Destination,
    double RemainingKm,
    double SpeedKmPerMin,
    int RouteGeneration,
    List<string> AvailableStops);

/// <summary>
/// 表示只读查询 <c>work.get_status</c> 返回的工作进度与截止时刻摘要。
/// </summary>
/// <param name="Profession">当前职业。</param>
/// <param name="Progress">当前进度。</param>
/// <param name="DeadlineTicks">截止逻辑时刻的 Ticks 值。</param>
/// <param name="IsOverdue">是否已逾期。</param>
/// <param name="WorkMode">当前在注意力行为表中的运行模式。</param>
public readonly record struct CaseCWorkStatusView(
    WorkProfession Profession,
    double Progress,
    long DeadlineTicks,
    bool IsOverdue,
    ActivityMode WorkMode);

/// <summary>
/// 表示只读查询 <c>cognition.get_pending_requests</c> 返回的待处理认知请求视图。
/// </summary>
/// <param name="PendingRequests">当前处于 <see cref="CognitiveRequestStatus.Pending"/> 状态的请求列表。</param>
public sealed record PendingCognitiveRequestsView(List<CaseCCognitiveRequest> PendingRequests);

/// <summary>
/// 表示外部插件向 Case C 五领域世界安装独立扩展能力的装配委托，无需修改任何核心领域分支。
/// </summary>
/// <param name="Builder">正在装配中的运行时构建器。</param>
/// <param name="LlmPrincipal">外部脚本化 LLM 授权主体标识，供插件自主决定授予哪些公共命令/查询权限。</param>
public delegate void CaseCDomainPluginInstaller(KernelRuntimeBuilder Builder, ExternalPrincipalId LlmPrincipal);

/// <summary>
/// 位于内核外部的脚本化 LLM 决策适配器，仅持有受限 <see cref="RuntimeClient"/>，
/// 绝对不持有 <see cref="KernelRuntime"/>、全量 <see cref="StateSnapshot"/> 或 <see cref="KernelDriverLease"/>。
/// </summary>
public sealed class ScriptedLlmAdapter
{
    private readonly RuntimeClient _client;

    /// <summary>
    /// 使用运行实例签发的受限 <see cref="RuntimeClient"/> 构造脚本化外部 LLM 适配器。
    /// </summary>
    /// <param name="client">绑定到外部 <c>LlmAdapter</c> 主体的唯一受限客户端。</param>
    public ScriptedLlmAdapter(RuntimeClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    /// <summary>获取适配器持有的唯一受限客户端。</summary>
    public RuntimeClient Client => _client;

    /// <summary>
    /// 经由受限客户端只读发现当前已授权且可用的公共能力目录（零版本号递增）。
    /// </summary>
    /// <returns>公共能力目录快照。</returns>
    public CapabilityCatalogSnapshot DiscoverCapabilities() => _client.Discover();

    /// <summary>
    /// 经由授权只读查询读取当前待处理认知请求、出行路线与工作截止状态（全程零版本号递增）。
    /// </summary>
    /// <returns>由三个受控查询结果组成的外部观测上下文。</returns>
    public (PendingCognitiveRequestsView Requests, TravelRouteStatusView Route, CaseCWorkStatusView Work) ObserveWorldContext()
    {
        var reqReceipt = _client.QueryExport("cognition.get_pending_requests", StructuredPayload.EmptyObject);
        var routeReceipt = _client.QueryExport("travel.get_route_status", StructuredPayload.EmptyObject);
        var workReceipt = _client.QueryExport("work.get_status", StructuredPayload.EmptyObject);

        if (reqReceipt.Status != QueryStatus.Succeeded || reqReceipt.Result is null ||
            routeReceipt.Status != QueryStatus.Succeeded || routeReceipt.Result is null ||
            workReceipt.Status != QueryStatus.Succeeded || workReceipt.Result is null)
        {
            throw new InvalidOperationException(
                $"ScriptedLlmAdapter failed to observe world context: req={reqReceipt.Status}, route={routeReceipt.Status}, work={workReceipt.Status}.");
        }

        var requests = JsonSerializer.Deserialize<PendingCognitiveRequestsView>(reqReceipt.Result.RawJson, R31StructuredCodecs.JsonOptions)
                       ?? new PendingCognitiveRequestsView([]);
        var route = JsonSerializer.Deserialize<TravelRouteStatusView>(routeReceipt.Result.RawJson, R31StructuredCodecs.JsonOptions)
                    ?? new TravelRouteStatusView(TravelPhase.OnBus, string.Empty, string.Empty, 0, 0, 0, []);
        var work = JsonSerializer.Deserialize<CaseCWorkStatusView>(workReceipt.Result.RawJson, R31StructuredCodecs.JsonOptions);

        return (requests, route, work);
    }

    /// <summary>
    /// 构造一条提交给 <c>cognition.submit_decision</c> 的结构化决策载荷，交由外部宿主按本适配器客户端身份提交。
    /// </summary>
    /// <param name="requestId">目标请求编号。</param>
    /// <param name="expectedRouteGeneration">推理观测到的路线代次。</param>
    /// <param name="responseKey">幂等响应键。</param>
    /// <param name="actionName">选择执行的公共能力名称。</param>
    /// <param name="targetStop">可选的目标下车站点。</param>
    /// <returns>已校验的结构化载荷。</returns>
    public StructuredPayload BuildDecisionPayload(
        int requestId,
        int expectedRouteGeneration,
        string responseKey,
        string actionName,
        string? targetStop = null)
    {
        var stopJson = targetStop is null ? "null" : JsonSerializer.Serialize(targetStop);
        return StructuredPayload.FromJson(
            $"{{\"requestId\":{requestId},\"expectedRouteGeneration\":{expectedRouteGeneration}," +
            $"\"responseKey\":{JsonSerializer.Serialize(responseKey)}," +
            $"\"actionName\":{JsonSerializer.Serialize(actionName)},\"targetStop\":{stopJson}}}");
    }
}

/// <summary>
/// 封装 R31-L03/L04（Case C）五领域协作场景的全部运行对象、受限客户端与初始调度入口。
/// </summary>
public sealed class CaseCFiveDomainScenario : IDisposable
{
    internal CaseCFiveDomainScenario(
        KernelRuntime runtime,
        ScriptedLlmAdapter llmAdapter,
        RuntimeClient worldClient,
        RuntimeClient workClient,
        RuntimeClient perceptionClient,
        StateKey<CaseCHealthState> healthKey,
        StateKey<CaseCWorkState> workKey,
        StateKey<CaseCWorldState> worldKey,
        StateKey<CaseCTravelState> travelKey,
        StateKey<CaseCAttentionBehaviorState> attentionKey,
        StateKey<CaseCPerceptionState> perceptionKey,
        StateKey<CaseCCognitionState> cognitionKey,
        TransactionHandle<Unit, Unit> worldRoadClosureTx,
        TransactionHandle<Unit, Unit> worldCloseStopATx,
        TransactionHandle<Unit, Unit> workDeadlineTx,
        TransactionHandle<Unit, Unit> worldAmbientWeatherTx,
        TransactionHandle<string, Unit> submitAdvisoryStimulusTx)
    {
        Runtime = runtime;
        LlmAdapter = llmAdapter;
        WorldClient = worldClient;
        WorkClient = workClient;
        PerceptionClient = perceptionClient;
        HealthKey = healthKey;
        WorkKey = workKey;
        WorldKey = worldKey;
        TravelKey = travelKey;
        AttentionKey = attentionKey;
        PerceptionKey = perceptionKey;
        CognitionKey = cognitionKey;
        WorldRoadClosureTx = worldRoadClosureTx;
        WorldCloseStopATx = worldCloseStopATx;
        WorkDeadlineTx = workDeadlineTx;
        WorldAmbientWeatherTx = worldAmbientWeatherTx;
        SubmitAdvisoryStimulusTx = submitAdvisoryStimulusTx;
    }

    /// <summary>获取内核运行实例。</summary>
    public KernelRuntime Runtime { get; }

    /// <summary>获取仅持有受限 <see cref="RuntimeClient"/> 的外部脚本化 LLM 适配器。</summary>
    public ScriptedLlmAdapter LlmAdapter { get; }

    /// <summary>获取 World 所有者绑定客户端（用于安排 09:02 封路与 09:08 闭站及推进无关天气计数）。</summary>
    public RuntimeClient WorldClient { get; }

    /// <summary>获取 Work 所有者绑定客户端（用于安排 09:07 工作截止边界）。</summary>
    public RuntimeClient WorkClient { get; }

    /// <summary>获取 Perception 所有者绑定客户端（用于补充验证无关变化不使合法决策失效及重复响应幂等）。</summary>
    public RuntimeClient PerceptionClient { get; }

    /// <summary>获取健康权威状态键。</summary>
    public StateKey<CaseCHealthState> HealthKey { get; }

    /// <summary>获取工作权威状态键。</summary>
    public StateKey<CaseCWorkState> WorkKey { get; }

    /// <summary>获取世界环境权威状态键。</summary>
    public StateKey<CaseCWorldState> WorldKey { get; }

    /// <summary>获取出行权威状态键。</summary>
    public StateKey<CaseCTravelState> TravelKey { get; }

    /// <summary>获取多维注意力行为权威状态键。</summary>
    public StateKey<CaseCAttentionBehaviorState> AttentionKey { get; }

    /// <summary>获取感知权威状态键。</summary>
    public StateKey<CaseCPerceptionState> PerceptionKey { get; }

    /// <summary>获取认知权威状态键。</summary>
    public StateKey<CaseCCognitionState> CognitionKey { get; }

    /// <summary>获取 World 09:02 道路封闭调度事务句柄（私有，仅 World 所有者可调度）。</summary>
    public TransactionHandle<Unit, Unit> WorldRoadClosureTx { get; }

    /// <summary>获取 World 09:08 Stop A 关闭调度事务句柄（私有，仅 World 所有者可调度）。</summary>
    public TransactionHandle<Unit, Unit> WorldCloseStopATx { get; }

    /// <summary>获取 Work 09:07 截止检查调度事务句柄（私有，仅 Work 所有者可调度）。</summary>
    public TransactionHandle<Unit, Unit> WorkDeadlineTx { get; }

    /// <summary>获取 World 无关天气状态递增事务句柄（用于验证无关变化不使合法决策失效）。</summary>
    public TransactionHandle<Unit, Unit> WorldAmbientWeatherTx { get; }

    /// <summary>获取创建补充认知评估请求的感知刺激事务句柄。</summary>
    public TransactionHandle<string, Unit> SubmitAdvisoryStimulusTx { get; }

    /// <summary>释放底层内核运行实例。</summary>
    public void Dispose() => Runtime.Dispose();
}

/// <summary>
/// 构造 R31-L03/L04（Case C）五领域协作世界的静态装配工厂。
/// </summary>
public static class CaseCFiveDomainFactory
{
    private readonly record struct CapacityEffectVectorArgs(string EffectKey, double ExecutiveDelta, double AuditoryDelta, double LocomotionDelta);
    private readonly record struct DetourArgs(double RemainingKm, double SpeedKmPerMin);

    private static readonly IStructuredCodec<CapacityEffectVectorArgs> CapacityEffectCodec =
        R31StructuredCodecs.CreateStructJsonCodec<CapacityEffectVectorArgs>();

    private static readonly IStructuredCodec<DetourArgs> DetourCodec =
        R31StructuredCodecs.CreateStructJsonCodec<DetourArgs>();

    private static readonly IStructuredCodec<LlmDecisionArgs> LlmDecisionCodec =
        new DelegateStructuredCodec<LlmDecisionArgs>(
            element =>
            {
                if (element.ValueKind != JsonValueKind.Object ||
                    !element.TryGetProperty("requestId", out var reqProp) ||
                    !reqProp.TryGetInt32(out var reqId) ||
                    reqId <= 0 ||
                    !element.TryGetProperty("expectedRouteGeneration", out var genProp) ||
                    !genProp.TryGetInt32(out var gen) ||
                    gen <= 0 ||
                    !element.TryGetProperty("responseKey", out var keyProp) ||
                    keyProp.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(keyProp.GetString()) ||
                    !element.TryGetProperty("actionName", out var actProp) ||
                    actProp.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(actProp.GetString()))
                {
                    return (false, default, "Invalid LlmDecisionArgs JSON payload.");
                }

                string? targetStop = null;
                if (element.TryGetProperty("targetStop", out var stopProp) && stopProp.ValueKind != JsonValueKind.Null)
                {
                    if (stopProp.ValueKind != JsonValueKind.String)
                    {
                        return (false, default, "Property 'targetStop' must be a string or null.");
                    }

                    targetStop = stopProp.GetString();
                }

                return (true, new LlmDecisionArgs(reqId, gen, keyProp.GetString() ?? string.Empty, actProp.GetString() ?? string.Empty, targetStop), string.Empty);
            },
            value =>
            {
                var stopJson = value.TargetStop is null ? "null" : JsonSerializer.Serialize(value.TargetStop);
                return StructuredPayload.FromJson(
                    $"{{\"requestId\":{value.RequestId},\"expectedRouteGeneration\":{value.ExpectedRouteGeneration}," +
                    $"\"responseKey\":{JsonSerializer.Serialize(value.ResponseKey)}," +
                    $"\"actionName\":{JsonSerializer.Serialize(value.ActionName)},\"targetStop\":{stopJson}}}");
            });

    private static readonly IStructuredCodec<TravelRouteStatusView> TravelStatusCodec =
        R31StructuredCodecs.CreateClassJsonCodec(() => new TravelRouteStatusView(TravelPhase.OnBus, string.Empty, string.Empty, 0, 0, 0, []));

    private static readonly IStructuredCodec<CaseCWorkStatusView> WorkStatusCodec =
        R31StructuredCodecs.CreateStructJsonCodec<CaseCWorkStatusView>();

    private static readonly IStructuredCodec<PendingCognitiveRequestsView> PendingRequestsCodec =
        R31StructuredCodecs.CreateClassJsonCodec(() => new PendingCognitiveRequestsView([]));

    /// <summary>
    /// 装配并构建 R31-L03/L04 五领域协作运行实例，支持通过 <paramref name="pluginInstallers"/> 零入侵挂载开放插件。
    /// </summary>
    /// <param name="initialInstant">模拟初始逻辑时刻（默认为 09:00）。</param>
    /// <param name="pluginInstallers">可选的独立插件装配回调集合（如 <see cref="FishingPlugin.Install"/>）。</param>
    /// <returns>构建完成的 <see cref="CaseCFiveDomainScenario"/>。</returns>
    public static CaseCFiveDomainScenario Create(
        LogicalInstant? initialInstant = null,
        IEnumerable<CaseCDomainPluginInstaller>? pluginInstallers = null)
    {
        var t0900 = initialInstant ?? new LogicalInstant(TimeSpan.FromHours(9).Ticks);
        var t0907 = t0900 + TimeSpan.FromMinutes(7);

        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("r31.case_c.five_domain"),
            InitialInstant = t0900
        });

        // 1. 注册 7 大领域权威所有者及外部脚本化 LLM 主体（后者仅获取 RuntimeClient，无管理或全量快照权限）。
        var healthOwner = builder.RegisterOwner(new NamespaceId("case_c"), new SymbolName("health"));
        var workOwner = builder.RegisterOwner(new NamespaceId("case_c"), new SymbolName("work"));
        var worldOwner = builder.RegisterOwner(new NamespaceId("case_c"), new SymbolName("world"));
        var travelOwner = builder.RegisterOwner(new NamespaceId("case_c"), new SymbolName("travel"));
        var attentionOwner = builder.RegisterOwner(new NamespaceId("case_c"), new SymbolName("attention_behavior"));
        var perceptionOwner = builder.RegisterOwner(new NamespaceId("case_c"), new SymbolName("perception"));
        var cognitionOwner = builder.RegisterOwner(new NamespaceId("case_c"), new SymbolName("cognition"));
        var llmPrincipal = builder.RegisterExternalPrincipal(new NamespaceId("case_c.ext"), new SymbolName("llm_adapter"));

        // 2. 初始化 09:00 五领域基线状态：作家乘公交写作听音乐，多维硬分配全部满足初始容量。
        var initialAttention = new CaseCAttentionBehaviorState();
        initialAttention.Activities["commute"] = new VectorActivityEntry(
            Id: "commute",
            Priority: 1,
            Demand: new CapacityVector(Executive: 10.0, Auditory: 0.0, Locomotion: 20.0),
            MinExecutive: 10.0,
            Allocated: new CapacityVector(Executive: 10.0, Auditory: 0.0, Locomotion: 20.0),
            Mode: ActivityMode.Active,
            RequiresExplicitResume: false);
        initialAttention.Activities["work"] = new VectorActivityEntry(
            Id: "work",
            Priority: 2,
            Demand: new CapacityVector(Executive: 70.0, Auditory: 0.0, Locomotion: 0.0),
            MinExecutive: 50.0,
            Allocated: new CapacityVector(Executive: 70.0, Auditory: 0.0, Locomotion: 0.0),
            Mode: ActivityMode.Active,
            RequiresExplicitResume: false);
        initialAttention.Activities["music"] = new VectorActivityEntry(
            Id: "music",
            Priority: 3,
            Demand: new CapacityVector(Executive: 0.0, Auditory: 30.0, Locomotion: 0.0),
            MinExecutive: 0.0,
            Allocated: new CapacityVector(Executive: 0.0, Auditory: 30.0, Locomotion: 0.0),
            Mode: ActivityMode.Active,
            RequiresExplicitResume: false);

        var healthKey = builder.RegisterState(
            healthOwner,
            new SymbolName("state"),
            new CaseCHealthState(
                HealthValue: 60.0,
                DecayRatePerMinute: 2.0,
                SevereThreshold: 50.0,
                RecoveryThreshold: 80.0,
                RecoveryRatePerMinute: 0.0,
                Severity: CaseAHealthSeverity.Normal,
                KnownSevere: false,
                IcuRequestCount: 0,
                IsRecoveringAtClinic: false,
                RecoveredAt: null));

        var workKey = builder.RegisterState(
            workOwner,
            new SymbolName("state"),
            new CaseCWorkState(
                Profession: WorkProfession.Writer,
                Progress: 0.0,
                TargetProgress: 20.0,
                Deadline: t0907,
                IsOverdue: false,
                NovelsWritten: 0));

        var worldKey = builder.RegisterState(
            worldOwner,
            new SymbolName("state"),
            new CaseCWorldState(RoadClosed: false, StopAClosed: false, AmbientWeatherTick: 0));

        var travelKey = builder.RegisterState(
            travelOwner,
            new SymbolName("state"),
            new CaseCTravelState(),
            new JsonValueCodec<CaseCTravelState>());

        var attentionKey = builder.RegisterState(
            attentionOwner,
            new SymbolName("state"),
            initialAttention,
            new JsonValueCodec<CaseCAttentionBehaviorState>());

        var perceptionKey = builder.RegisterState(
            perceptionOwner,
            new SymbolName("state"),
            new CaseCPerceptionState(),
            new JsonValueCodec<CaseCPerceptionState>());

        var cognitionKey = builder.RegisterState(
            cognitionOwner,
            new SymbolName("state"),
            new CaseCCognitionState(),
            new JsonValueCodec<CaseCCognitionState>());

        // 3. AttentionBehavior 定向内部契约（绝不授予外部 LlmAdapter！）。
        var applyCapacityEffectTx = builder.RegisterTransaction<CapacityEffectVectorArgs>(
            attentionOwner,
            new NamespaceId("case_c.attention"),
            new SymbolName("apply-capacity-effect"),
            (ctx, args) =>
            {
                var att = ctx.Read(attentionKey);
                if (Math.Abs(args.ExecutiveDelta) < 1e-12 &&
                    Math.Abs(args.AuditoryDelta) < 1e-12 &&
                    Math.Abs(args.LocomotionDelta) < 1e-12)
                {
                    att.CapacityEffects.Remove(args.EffectKey);
                }
                else
                {
                    att.CapacityEffects[args.EffectKey] = new CapacityVector(
                        args.ExecutiveDelta,
                        args.AuditoryDelta,
                        args.LocomotionDelta);
                }

                ReplanVectorAllocations(att);
                ctx.Write(attentionKey, att);
            },
            TransactionPermissions.InternalInvokable);

        var applyCapacityEffectExport = builder.ExportTransaction(
            applyCapacityEffectTx,
            new ExportRegistrationOptions
            {
                PublicName = "attention.apply_capacity_effect",
                Description = "由健康等权威领域提交多维容量影响并同步重算合法硬分配（严禁授予 LLM 动作集）。",
                InputSchema = R31StructuredCodecs.FlexibleObjectSchema,
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            CapacityEffectCodec,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(applyCapacityEffectExport, healthOwner, CapabilityAccessModes.Invoke);

        var setClinicActivityTx = builder.RegisterTransaction<Unit>(
            attentionOwner,
            new NamespaceId("case_c.attention"),
            new SymbolName("enter-clinic-activity"),
            (ctx, _) =>
            {
                var att = ctx.Read(attentionKey);
                if (att.Activities.TryGetValue("commute", out var commute))
                {
                    att.Activities["commute"] = commute with
                    {
                        Allocated = new CapacityVector(0.0, 0.0, 0.0),
                        Mode = ActivityMode.Completed
                    };
                }

                att.Activities["clinic_treatment"] = new VectorActivityEntry(
                    Id: "clinic_treatment",
                    Priority: 1,
                    Demand: new CapacityVector(Executive: 10.0, Auditory: 0.0, Locomotion: 0.0),
                    MinExecutive: 5.0,
                    Allocated: new CapacityVector(0.0, 0.0, 0.0),
                    Mode: ActivityMode.Paused,
                    RequiresExplicitResume: false);

                ReplanVectorAllocations(att);
                ctx.Write(attentionKey, att);
            },
            TransactionPermissions.InternalInvokable);

        var setClinicActivityExport = builder.ExportTransaction(
            setClinicActivityTx,
            new ExportRegistrationOptions
            {
                PublicName = "attention.internal.enter_clinic_activity",
                Description = "在抵达诊所后结束通勤活动并登记诊所治疗活动。",
                InputSchema = StructuredSchema.EmptyObject(),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(setClinicActivityExport, travelOwner, CapabilityAccessModes.Invoke);

        // 4. Health 公共契约（health.request_icu、health.begin_clinic_recovery）与私有预测回调。
        var (requestIcuTx, requestIcuExportId) = builder.RegisterTool<Unit, Unit>(
            healthOwner,
            new NamespaceId("case_c.health.public"),
            new SymbolName("request-icu"),
            (ctx, _) =>
            {
                var h = ctx.Read(healthKey);
                if (h.Severity != CaseAHealthSeverity.Severe || !h.KnownSevere)
                {
                    ctx.Reject("ICU_UNAVAILABLE", "ICU request is only available during confirmed severe illness.");
                }

                // 创建临床/ICU 请求，不瞬间改变健康值。
                ctx.Write(healthKey, h with { IcuRequestCount = h.IcuRequestCount + 1 });
                return Unit.Value;
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "health.request_icu",
                Description = "在重病已认知时向医疗系统创建 ICU/急诊请求。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                Availability = (state, _) =>
                {
                    var h = state.Read(healthKey);
                    return h.Severity == CaseAHealthSeverity.Severe && h.KnownSevere;
                }
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance,
            RejectionPolicy.Consumable);
        builder.GrantAccess(requestIcuExportId, cognitionOwner, CapabilityAccessModes.Invoke);
        builder.GrantAccess(requestIcuExportId, llmPrincipal, CapabilityAccessModes.Execute);

        var beginClinicRecoveryTx = builder.RegisterTransaction<Unit>(
            healthOwner,
            new NamespaceId("case_c.health.internal"),
            new SymbolName("begin-clinic-recovery"),
            (ctx, _) =>
            {
                var h = ctx.Read(healthKey);
                // 启动诊所恢复模型（+5/min），绝不瞬间将 HealthValue 设为 100！
                ctx.Write(healthKey, h with
                {
                    IsRecoveringAtClinic = true,
                    RecoveryRatePerMinute = 5.0
                });
            },
            TransactionPermissions.InternalInvokable);

        var beginClinicRecoveryExport = builder.ExportTransaction(
            beginClinicRecoveryTx,
            new ExportRegistrationOptions
            {
                PublicName = "health.internal.begin_clinic_recovery",
                Description = "在出行抵达诊所后启动持续恢复模型（非瞬间痊愈）。",
                InputSchema = StructuredSchema.EmptyObject(),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(beginClinicRecoveryExport, travelOwner, CapabilityAccessModes.Invoke);

        // 5. Travel 公共与内部契约：绕行、关闭 Stop A、请求下车、启动诊所路线（3 km @ 0.5 km/min）及只读查询。
        var applyDetourTx = builder.RegisterTransaction<DetourArgs>(
            travelOwner,
            new NamespaceId("case_c.travel.internal"),
            new SymbolName("apply-detour"),
            (ctx, detour) =>
            {
                var t = ctx.Read(travelKey);
                t.RemainingKm = detour.RemainingKm;
                t.SpeedKmPerMin = detour.SpeedKmPerMin;
                ctx.Write(travelKey, t);
            },
            TransactionPermissions.InternalInvokable);

        var applyDetourExport = builder.ExportTransaction(
            applyDetourTx,
            new ExportRegistrationOptions
            {
                PublicName = "travel.internal.apply_detour",
                Description = "因世界道路封闭事件切换至绕行路线与降速。",
                InputSchema = R31StructuredCodecs.FlexibleObjectSchema,
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            DetourCodec,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(applyDetourExport, worldOwner, CapabilityAccessModes.Invoke);

        var closeStopATx = builder.RegisterTransaction<Unit>(
            travelOwner,
            new NamespaceId("case_c.travel.internal"),
            new SymbolName("close-stop-a"),
            (ctx, _) =>
            {
                var t = ctx.Read(travelKey);
                t.RouteGeneration++;
                t.AvailableStops.Remove("StopA");
                t.NextStop = "StopB";
                t.DistanceToNextStopKm = 1.0;
                ctx.Write(travelKey, t);
            },
            TransactionPermissions.InternalInvokable);

        var closeStopAExport = builder.ExportTransaction(
            closeStopATx,
            new ExportRegistrationOptions
            {
                PublicName = "travel.internal.close_stop_a",
                Description = "因世界站点关闭事件递增路线代次并预测 1 km 外 Stop B 到站。",
                InputSchema = StructuredSchema.EmptyObject(),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(closeStopAExport, worldOwner, CapabilityAccessModes.Invoke);

        var (requestExitAtTx, requestExitAtExportId) = builder.RegisterTool<string, Unit>(
            travelOwner,
            new NamespaceId("case_c.travel.public"),
            new SymbolName("request-exit-at"),
            (ctx, stopId) =>
            {
                var t = ctx.Read(travelKey);
                if (!t.AvailableStops.Contains(stopId))
                {
                    ctx.Reject("STOP_UNAVAILABLE", $"Stop '{stopId}' is no longer available on route generation {t.RouteGeneration}.");
                }

                t.RequestedExitStop = stopId;
                ctx.Write(travelKey, t);
                return Unit.Value;
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "travel.request_exit_at",
                Description = "请求公交在指定开放站点停靠下车。",
                InputSchema = R31StructuredCodecs.SingleStringSchema,
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                Availability = (state, _) => state.Read(travelKey).Phase == TravelPhase.OnBus
            },
            R31StructuredCodecs.SingleStringCodec,
            UnitStructuredCodec.Instance,
            RejectionPolicy.Consumable);
        builder.GrantAccess(requestExitAtExportId, cognitionOwner, CapabilityAccessModes.Invoke);
        builder.GrantAccess(requestExitAtExportId, llmPrincipal, CapabilityAccessModes.Execute);

        var startClinicRouteTx = builder.RegisterTransaction<Unit>(
            travelOwner,
            new NamespaceId("case_c.travel.internal"),
            new SymbolName("start-clinic-route"),
            (ctx, _) =>
            {
                var t = ctx.Read(travelKey);
                // 确定性兜底创建 3 km @ 0.5 km/min 前往诊所路线（09:10 -> 09:16 抵达，严禁瞬移！）。
                t.Phase = TravelPhase.EnRouteToClinic;
                t.Location = "EnRouteToClinic";
                t.Destination = "Clinic";
                t.RemainingKm = 3.0;
                t.SpeedKmPerMin = 0.5;
                t.NextStop = null;
                t.DistanceToNextStopKm = null;
                ctx.Write(travelKey, t);
            },
            TransactionPermissions.InternalInvokable);

        var startClinicRouteExport = builder.ExportTransaction(
            startClinicRouteTx,
            new ExportRegistrationOptions
            {
                PublicName = "travel.internal.start_clinic_route",
                Description = "启动前往诊所的 3 km（0.5 km/min）真实路程而非瞬移。",
                InputSchema = StructuredSchema.EmptyObject(),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(startClinicRouteExport, cognitionOwner, CapabilityAccessModes.Invoke);

        var (_, getRouteStatusExportId) = builder.RegisterQueryTool<Unit, TravelRouteStatusView>(
            travelOwner,
            new NamespaceId("case_c.travel.public"),
            new SymbolName("get-route-status"),
            (ctx, _) =>
            {
                var t = ctx.Read(travelKey);
                return new TravelRouteStatusView(
                    t.Phase,
                    t.Location,
                    t.Destination,
                    t.RemainingKm,
                    t.SpeedKmPerMin,
                    t.RouteGeneration,
                    [.. t.AvailableStops]);
            },
            new ExportRegistrationOptions
            {
                PublicName = "travel.get_route_status",
                Description = "只读查询当前出行路线代次、剩余里程、速度与可用站点。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            TravelStatusCodec,
            resultCodec: new JsonValueCodec<TravelRouteStatusView>());
        builder.GrantAccess(getRouteStatusExportId, cognitionOwner, CapabilityAccessModes.Query);
        builder.GrantAccess(getRouteStatusExportId, llmPrincipal, CapabilityAccessModes.Query);

        // Travel 私有预测到达回调（永不导出）：Stop B 到达与诊所到达。
        var onStopBArrivalPrivateTx = builder.RegisterTransaction<Unit>(
            travelOwner,
            new NamespaceId("case_c.travel.private"),
            new SymbolName("on-stop-b-arrival"),
            (ctx, _) =>
            {
                var t = ctx.Read(travelKey);
                if (t.Phase != TravelPhase.OnBus || !string.Equals(t.NextStop, "StopB", StringComparison.Ordinal))
                {
                    return;
                }

                t.Phase = TravelPhase.AtStopB;
                t.Location = "StopB";
                t.DistanceToNextStopKm = 0.0;
                t.StopBArrivedAt = ctx.Now;
                t.ExecutionAuditLog.Add($"stop_b_arrival@{TimeSpan.FromTicks(ctx.Now.Ticks)}");
                ctx.Write(travelKey, t);
            },
            TransactionPermissions.Predictable);

        var onClinicArrivalPrivateTx = builder.RegisterTransaction<Unit>(
            travelOwner,
            new NamespaceId("case_c.travel.private"),
            new SymbolName("on-clinic-arrival"),
            (ctx, _) =>
            {
                var t = ctx.Read(travelKey);
                if (t.Phase != TravelPhase.EnRouteToClinic || t.RemainingKm > 1e-6)
                {
                    return;
                }

                t.Phase = TravelPhase.ArrivedAtClinic;
                t.Location = "Clinic";
                t.RemainingKm = 0.0;
                t.SpeedKmPerMin = 0.0;
                t.ClinicArrivedAt = ctx.Now;
                t.ExecutionAuditLog.Add($"clinic_arrival@{TimeSpan.FromTicks(ctx.Now.Ticks)}");
                ctx.Write(travelKey, t);

                // 抵达诊所后切换活动并启动恢复模型（不直接把健康置 100）。
                ctx.Invoke(setClinicActivityTx, Unit.Value);
                ctx.Invoke(beginClinicRecoveryTx, Unit.Value);
            },
            TransactionPermissions.Predictable);

        // 6. Cognition 私有超时兜底回调、内部请求生成与外部决策提交入口。
        var onCognitionTimeoutPrivateTx = builder.RegisterTransaction<int>(
            cognitionOwner,
            new NamespaceId("case_c.cognition.private"),
            new SymbolName("on-cognition-timeout"),
            (ctx, requestId) =>
            {
                var cog = ctx.Read(cognitionKey);
                var idx = cog.Requests.FindIndex(r => r.RequestId == requestId);
                if (idx < 0 || cog.Requests[idx].Status != CognitiveRequestStatus.Pending)
                {
                    return;
                }

                var travel = ctx.Read(travelKey);
                cog.Requests[idx] = cog.Requests[idx] with
                {
                    Status = CognitiveRequestStatus.TimedOutFallback,
                    ResolutionSummary = $"fallback:clinic-route-from-{travel.Location}"
                };
                cog.FallbackCount++;
                cog.TimeoutAuditLog.Add($"timeout_fallback@{TimeSpan.FromTicks(ctx.Now.Ticks)}:location={travel.Location}:stopB_already_arrived={travel.StopBArrivedAt.HasValue}");
                ctx.Write(cognitionKey, cog);

                // 确定性兜底经授权公共契约创建临床请求并启动 3 km @ 0.5 km/min 诊所路线。
                ctx.Invoke(requestIcuTx, Unit.Value);
                ctx.Invoke(startClinicRouteTx, Unit.Value);
            },
            TransactionPermissions.Schedulable);

        var createCognitiveRequestTx = builder.RegisterTransaction<string>(
            cognitionOwner,
            new NamespaceId("case_c.cognition.internal"),
            new SymbolName("create-request"),
            (ctx, reason) =>
            {
                var cog = ctx.Read(cognitionKey);
                var travel = ctx.Read(travelKey);
                var reqId = cog.NextRequestId++;
                var expiresAt = ctx.Now + TimeSpan.FromMinutes(5);

                cog.Requests.Add(new CaseCCognitiveRequest(
                    RequestId: reqId,
                    RouteGenerationSnapshot: travel.RouteGeneration,
                    Reason: reason,
                    CreatedAt: ctx.Now,
                    ExpiresAt: expiresAt,
                    Status: CognitiveRequestStatus.Pending,
                    ResolutionSummary: null));
                ctx.Write(cognitionKey, cog);

                // 安排 5 分钟逻辑超时（例如 09:05 -> 09:10）。
                ctx.Schedule(onCognitionTimeoutPrivateTx, reqId, expiresAt);
            },
            TransactionPermissions.InternalInvokable);

        var createCognitiveRequestExport = builder.ExportTransaction(
            createCognitiveRequestTx,
            new ExportRegistrationOptions
            {
                PublicName = "cognition.internal.create_request",
                Description = "由感知系统在显著事件发生时创建带 5 分钟逻辑超时的认知请求。",
                InputSchema = R31StructuredCodecs.SingleStringSchema,
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            R31StructuredCodecs.SingleStringCodec,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(createCognitiveRequestExport, perceptionOwner, CapabilityAccessModes.Invoke);

        var (_, submitDecisionExportId) = builder.RegisterTool<LlmDecisionArgs, string>(
            cognitionOwner,
            new NamespaceId("case_c.cognition.public"),
            new SymbolName("submit-decision"),
            (ctx, decision) =>
            {
                var cog = ctx.Read(cognitionKey);

                // 1. 重复响应幂等保护：同一 ResponseKey 绝不产生二次副作用。
                if (cog.AppliedResponseKeys.Contains(decision.ResponseKey))
                {
                    return "duplicate-idempotent";
                }

                var idx = cog.Requests.FindIndex(r => r.RequestId == decision.RequestId);
                if (idx < 0)
                {
                    ctx.Reject("REQUEST_NOT_FOUND", $"Cognitive request {decision.RequestId} was not found.");
                }

                var req = cog.Requests[idx];
                if (req.Status == CognitiveRequestStatus.TimedOutFallback || ctx.Now > req.ExpiresAt)
                {
                    ctx.Reject("REQUEST_EXPIRED", $"Cognitive request {decision.RequestId} has already expired or timed out.");
                }

                if (req.Status != CognitiveRequestStatus.Pending)
                {
                    return "already-settled-idempotent";
                }

                // 2. 校验路线代次与目标动作授权/可用性：无关世界变化不递增 RouteGeneration，因此不会误拒合法决策。
                var route = ctx.Read(travelKey);
                if (decision.ExpectedRouteGeneration != route.RouteGeneration)
                {
                    ctx.Reject(
                        "STALE_ROUTE_GENERATION",
                        $"Decision expected route generation {decision.ExpectedRouteGeneration}, but current generation is {route.RouteGeneration}.");
                }

                if (string.Equals(decision.ActionName, "travel.request_exit_at", StringComparison.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(decision.TargetStop))
                    {
                        ctx.Reject("MISSING_TARGET_STOP", "Action 'travel.request_exit_at' requires a non-empty targetStop.");
                    }

                    var invokeReceipt = ctx.TryInvokeExport(
                        "travel.request_exit_at",
                        StructuredPayload.FromJson($"{{\"value\":{JsonSerializer.Serialize(decision.TargetStop)}}}"));

                    if (invokeReceipt.Status != ExportInvokeStatus.Succeeded)
                    {
                        ctx.Reject(
                            $"DECISION_ACTION_{invokeReceipt.Status.ToString().ToUpperInvariant()}",
                            invokeReceipt.Diagnostic ?? "Target travel action failed.");
                    }
                }
                else if (string.Equals(decision.ActionName, "ack", StringComparison.Ordinal))
                {
                    // 纯确认决策，直接结算当前认知请求。
                }
                else
                {
                    // 任何未在授权公共动作集内或未授予 Cognition 的工具（如 attention.apply_capacity_effect 或私有回调）均拒绝。
                    var invokeReceipt = ctx.TryInvokeExport(decision.ActionName, StructuredPayload.EmptyObject);
                    if (invokeReceipt.Status != ExportInvokeStatus.Succeeded)
                    {
                        ctx.Reject(
                            $"UNAUTHORIZED_OR_UNAVAILABLE_ACTION:{invokeReceipt.Status}",
                            invokeReceipt.Diagnostic ?? $"Action '{decision.ActionName}' is unauthorized or unavailable.");
                    }
                }

                cog.AppliedResponseKeys.Add(decision.ResponseKey);
                cog.Requests[idx] = req with
                {
                    Status = CognitiveRequestStatus.Completed,
                    ResolutionSummary = $"applied:{decision.ActionName}:{decision.TargetStop ?? "none"}"
                };
                ctx.Write(cognitionKey, cog);
                return $"accepted:{decision.ActionName}";
            },
            TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "cognition.submit_decision",
                Description = "由外部脚本化 LLM 提交结构化认知决策并校验请求有效性、路线代次、授权与幂等去重。",
                InputSchema = StructuredSchema.Object(
                    [
                        new StructuredPropertySchema("requestId", StructuredSchema.Integer(minimum: 1, description: "目标认知请求编号"), Required: true),
                        new StructuredPropertySchema("expectedRouteGeneration", StructuredSchema.Integer(minimum: 1, description: "推理时观测到的路线代次"), Required: true),
                        new StructuredPropertySchema("responseKey", StructuredSchema.String(minLength: 1, maxLength: 128, description: "幂等去重响应键"), Required: true),
                        new StructuredPropertySchema("actionName", StructuredSchema.String(minLength: 1, maxLength: 128, description: "目标动作名称"), Required: true),
                        new StructuredPropertySchema("targetStop", StructuredSchema.String(minLength: 1, maxLength: 64, allowNull: true, description: "可选目标下车站点"), Required: false)
                    ],
                    allowAdditionalProperties: false,
                    description: "外部模型结构化决策回包"),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            LlmDecisionCodec,
            R31StructuredCodecs.SingleStringCodec,
            RejectionPolicy.Consumable);
        builder.GrantAccess(submitDecisionExportId, llmPrincipal, CapabilityAccessModes.Execute);

        var (_, getPendingRequestsExportId) = builder.RegisterQueryTool<Unit, PendingCognitiveRequestsView>(
            cognitionOwner,
            new NamespaceId("case_c.cognition.public"),
            new SymbolName("get-pending-requests"),
            (ctx, _) =>
            {
                var cog = ctx.Read(cognitionKey);
                return new PendingCognitiveRequestsView(
                    cog.Requests.Where(r => r.Status == CognitiveRequestStatus.Pending).ToList());
            },
            new ExportRegistrationOptions
            {
                PublicName = "cognition.get_pending_requests",
                Description = "只读查询当前待处理的认知请求列表（零版本号递增）。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            PendingRequestsCodec,
            resultCodec: new JsonValueCodec<PendingCognitiveRequestsView>());
        builder.GrantAccess(getPendingRequestsExportId, llmPrincipal, CapabilityAccessModes.Query);

        // 7. Perception 内部刺激入口（授予 Health 及自身外部补充请求创建）。
        var submitStimulusTx = builder.RegisterTransaction<string>(
            perceptionOwner,
            new NamespaceId("case_c.perception.internal"),
            new SymbolName("submit-stimulus"),
            (ctx, summary) =>
            {
                var per = ctx.Read(perceptionKey);
                per.Stimuli.Add(summary);
                ctx.Write(perceptionKey, per);
                ctx.Invoke(createCognitiveRequestTx, summary);
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable);

        var submitStimulusExport = builder.ExportTransaction(
            submitStimulusTx,
            new ExportRegistrationOptions
            {
                PublicName = "perception.internal.submit_stimulus",
                Description = "记录显著领域刺激并唤醒认知请求。",
                InputSchema = R31StructuredCodecs.SingleStringSchema,
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            R31StructuredCodecs.SingleStringCodec,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(submitStimulusExport, healthOwner, CapabilityAccessModes.Invoke);

        // 8. Health 两条私有预测回调（OnSeriousIllness 与 OnRecovered，永不导出）。
        var onSeriousIllnessPrivateTx = builder.RegisterTransaction<Unit>(
            healthOwner,
            new NamespaceId("case_c.health.private"),
            new SymbolName("on-serious-illness"),
            (ctx, _) =>
            {
                var h = ctx.Read(healthKey);
                if (h.Severity == CaseAHealthSeverity.Severe)
                {
                    return;
                }

                // 单一原子边界提交：Health 置为 Severe + KnownSevere=true -> ExecCap=40 暂停 Work -> 创建 5 分钟超时认知请求 R1。
                ctx.Write(healthKey, h with
                {
                    DecayRatePerMinute = 0.0,
                    Severity = CaseAHealthSeverity.Severe,
                    KnownSevere = true
                });

                ctx.Invoke(applyCapacityEffectTx, new CapacityEffectVectorArgs("health.severe", -60.0, 0.0, 0.0));
                ctx.Invoke(submitStimulusTx, "acute-severe-illness-on-bus");
            },
            TransactionPermissions.Predictable);

        var onRecoveredPrivateTx = builder.RegisterTransaction<Unit>(
            healthOwner,
            new NamespaceId("case_c.health.private"),
            new SymbolName("on-recovered"),
            (ctx, _) =>
            {
                var h = ctx.Read(healthKey);
                if (h.Severity != CaseAHealthSeverity.Severe || !h.IsRecoveringAtClinic)
                {
                    return;
                }

                ctx.Write(healthKey, h with
                {
                    Severity = CaseAHealthSeverity.Normal,
                    KnownSevere = false,
                    IsRecoveringAtClinic = false,
                    RecoveryRatePerMinute = 0.0,
                    RecoveredAt = ctx.Now
                });

                // 移除健康容量影响；因 Work.RequiresExplicitResume=true，内核与 Attention 绝不自动恢复 Work！
                ctx.Invoke(applyCapacityEffectTx, new CapacityEffectVectorArgs("health.severe", 0.0, 0.0, 0.0));
            },
            TransactionPermissions.Predictable);

        // 9. Work 公共能力（Writer 写作命令 + 工作状态只读查询）与 09:07 私有截止回调。
        var (_, writeNovelExportId) = builder.RegisterTool<Unit, Unit>(
            workOwner,
            new NamespaceId("case_c.work.public"),
            new SymbolName("write-novel"),
            (ctx, _) =>
            {
                var w = ctx.Read(workKey);
                ctx.Write(workKey, w with { NovelsWritten = w.NovelsWritten + 1 });
                return Unit.Value;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable,
            new ExportRegistrationOptions
            {
                PublicName = "work.write_novel",
                Description = "在当前职业为 Writer 时执行小说写作命令。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                Availability = (state, _) => state.Read(workKey).Profession == WorkProfession.Writer
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance,
            RejectionPolicy.Consumable);
        builder.GrantAccess(writeNovelExportId, llmPrincipal, CapabilityAccessModes.Execute);

        var (_, getWorkStatusExportId) = builder.RegisterQueryTool<Unit, CaseCWorkStatusView>(
            workOwner,
            new NamespaceId("case_c.work.public"),
            new SymbolName("get-status"),
            (ctx, _) =>
            {
                var w = ctx.Read(workKey);
                var att = ctx.Read(attentionKey);
                var mode = att.Activities.TryGetValue("work", out var act) ? act.Mode : ActivityMode.Paused;
                return new CaseCWorkStatusView(w.Profession, w.Progress, w.Deadline.Ticks, w.IsOverdue, mode);
            },
            new ExportRegistrationOptions
            {
                PublicName = "work.get_status",
                Description = "只读查询当前工作进度、截止时刻与运行模式。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            WorkStatusCodec);
        builder.GrantAccess(getWorkStatusExportId, llmPrincipal, CapabilityAccessModes.Query);

        var workDeadlineTx = builder.RegisterTransaction<Unit>(
            workOwner,
            new NamespaceId("case_c.work.private"),
            new SymbolName("on-work-deadline"),
            (ctx, _) =>
            {
                var w = ctx.Read(workKey);
                if (w.Progress < w.TargetProgress)
                {
                    ctx.Write(workKey, w with { IsOverdue = true });
                }
            },
            TransactionPermissions.Schedulable);

        // 10. World 私有定时事件（09:02 封路、09:08 关闭 Stop A）及无关环境天气递增事务。
        var worldRoadClosureTx = builder.RegisterTransaction<Unit>(
            worldOwner,
            new NamespaceId("case_c.world.private"),
            new SymbolName("on-road-closure"),
            (ctx, _) =>
            {
                var w = ctx.Read(worldKey);
                ctx.Write(worldKey, w with { RoadClosed = true });
                ctx.Invoke(applyDetourTx, new DetourArgs(RemainingKm: 12.0, SpeedKmPerMin: 0.5));
            },
            TransactionPermissions.Schedulable);

        var worldCloseStopATx = builder.RegisterTransaction<Unit>(
            worldOwner,
            new NamespaceId("case_c.world.private"),
            new SymbolName("on-close-stop-a"),
            (ctx, _) =>
            {
                var w = ctx.Read(worldKey);
                ctx.Write(worldKey, w with { StopAClosed = true });
                ctx.Invoke(closeStopATx, Unit.Value);
            },
            TransactionPermissions.Schedulable);

        var worldAmbientWeatherTx = builder.RegisterTransaction<Unit>(
            worldOwner,
            new NamespaceId("case_c.world.internal"),
            new SymbolName("advance-ambient-weather"),
            (ctx, _) =>
            {
                var w = ctx.Read(worldKey);
                ctx.Write(worldKey, w with { AmbientWeatherTick = w.AmbientWeatherTick + 1 });
            },
            TransactionPermissions.ExternalExecutable);

        // 11. 注册正时间区间演化（严格基于 Before 积分，互不倒算，Travel 与 Work 彼此独立演进）。
        builder.RegisterEvolution(healthOwner, (ctx, interval) =>
        {
            var before = ctx.ReadBefore(healthKey);
            var minutes = interval.Duration.TotalMinutes;
            if (before.IsRecoveringAtClinic && before.RecoveryRatePerMinute > 0.0)
            {
                var next = Math.Min(100.0, before.HealthValue + before.RecoveryRatePerMinute * minutes);
                ctx.Write(healthKey, before with { HealthValue = next });
            }
            else if (before.DecayRatePerMinute > 0.0)
            {
                var next = Math.Max(0.0, before.HealthValue - before.DecayRatePerMinute * minutes);
                ctx.Write(healthKey, before with { HealthValue = next });
            }
        });

        builder.RegisterEvolution(workOwner, (ctx, interval) =>
        {
            var beforeWork = ctx.ReadBefore(workKey);
            var beforeAtt = ctx.ReadBefore(attentionKey);
            if (beforeAtt.Activities.TryGetValue("work", out var act) &&
                act.Mode == ActivityMode.Active &&
                act.Allocated.Executive >= act.MinExecutive)
            {
                var nextProgress = Math.Min(beforeWork.TargetProgress, beforeWork.Progress + 1.0 * interval.Duration.TotalMinutes);
                ctx.Write(workKey, beforeWork with { Progress = nextProgress });
            }
        });

        builder.RegisterEvolution(travelOwner, (ctx, interval) =>
        {
            var before = ctx.ReadBefore(travelKey);
            if (before.Phase is not (TravelPhase.OnBus or TravelPhase.EnRouteToClinic) || before.SpeedKmPerMin <= 0.0)
            {
                return;
            }

            var distance = before.SpeedKmPerMin * interval.Duration.TotalMinutes;
            before.MovedKm += distance;
            before.RemainingKm = Math.Max(0.0, before.RemainingKm - distance);
            if (before.DistanceToNextStopKm.HasValue)
            {
                before.DistanceToNextStopKm = Math.Max(0.0, before.DistanceToNextStopKm.Value - distance);
            }

            ctx.Write(travelKey, before);
        });

        // 12. 注册纯边界预测器：Health 阈值（09:05 重病、09:22 康复）与 Travel 到站（09:10 Stop B、09:16 诊所）。
        builder.RegisterPrediction(healthOwner, (state, now, horizon) =>
        {
            var h = state.Read(healthKey);
            if (h.Severity == CaseAHealthSeverity.Normal && h.DecayRatePerMinute > 0.0)
            {
                var remaining = h.HealthValue - h.SevereThreshold;
                if (remaining <= 0.0)
                {
                    var immediate = now + TimeSpan.FromTicks(1);
                    return immediate <= horizon ? [PredictionCandidate.Create(immediate, onSeriousIllnessPrivateTx, Unit.Value)] : [];
                }

                var minutes = remaining / h.DecayRatePerMinute;
                var ticks = Math.Max(1L, (long)Math.Ceiling(minutes * TimeSpan.TicksPerMinute));
                var eta = now + TimeSpan.FromTicks(ticks);
                return eta > now && eta <= horizon
                    ? [PredictionCandidate.Create(eta, onSeriousIllnessPrivateTx, Unit.Value)]
                    : [];
            }

            if (h.Severity == CaseAHealthSeverity.Severe && h.IsRecoveringAtClinic && h.RecoveryRatePerMinute > 0.0)
            {
                var remaining = h.RecoveryThreshold - h.HealthValue;
                if (remaining <= 0.0)
                {
                    var immediate = now + TimeSpan.FromTicks(1);
                    return immediate <= horizon ? [PredictionCandidate.Create(immediate, onRecoveredPrivateTx, Unit.Value)] : [];
                }

                var minutes = remaining / h.RecoveryRatePerMinute;
                var ticks = Math.Max(1L, (long)Math.Ceiling(minutes * TimeSpan.TicksPerMinute));
                var eta = now + TimeSpan.FromTicks(ticks);
                return eta > now && eta <= horizon
                    ? [PredictionCandidate.Create(eta, onRecoveredPrivateTx, Unit.Value)]
                    : [];
            }

            return [];
        });

        builder.RegisterPrediction(travelOwner, (state, now, horizon) =>
        {
            var t = state.Read(travelKey);
            if (t.SpeedKmPerMin <= 0.0)
            {
                return [];
            }

            if (t.Phase == TravelPhase.OnBus &&
                string.Equals(t.NextStop, "StopB", StringComparison.Ordinal) &&
                t.DistanceToNextStopKm.HasValue)
            {
                var rem = t.DistanceToNextStopKm.Value;
                if (rem <= 1e-9)
                {
                    var immediate = now + TimeSpan.FromTicks(1);
                    return immediate <= horizon ? [PredictionCandidate.Create(immediate, onStopBArrivalPrivateTx, Unit.Value)] : [];
                }

                var minutes = rem / t.SpeedKmPerMin;
                var ticks = Math.Max(1L, (long)Math.Ceiling(minutes * TimeSpan.TicksPerMinute));
                var eta = now + TimeSpan.FromTicks(ticks);
                return eta > now && eta <= horizon
                    ? [PredictionCandidate.Create(eta, onStopBArrivalPrivateTx, Unit.Value)]
                    : [];
            }

            if (t.Phase == TravelPhase.EnRouteToClinic)
            {
                if (t.RemainingKm <= 1e-9)
                {
                    var immediate = now + TimeSpan.FromTicks(1);
                    return immediate <= horizon ? [PredictionCandidate.Create(immediate, onClinicArrivalPrivateTx, Unit.Value)] : [];
                }

                var minutes = t.RemainingKm / t.SpeedKmPerMin;
                var ticks = Math.Max(1L, (long)Math.Ceiling(minutes * TimeSpan.TicksPerMinute));
                var eta = now + TimeSpan.FromTicks(ticks);
                return eta > now && eta <= horizon
                    ? [PredictionCandidate.Create(eta, onClinicArrivalPrivateTx, Unit.Value)]
                    : [];
            }

            return [];
        });

        // 13. 注册纯最终约束：三维硬分配矢量各分量总和恒 <= 对应有效容量。
        builder.RegisterConstraint("case-c-multidimensional-capacity-invariant", view =>
        {
            var att = view.Current.Read(attentionKey);
            var cap = att.EffectiveCapacity;
            double execSum = 0.0, audSum = 0.0, locSum = 0.0;

            foreach (var act in att.Activities.Values)
            {
                execSum += act.Allocated.Executive;
                audSum += act.Allocated.Auditory;
                locSum += act.Allocated.Locomotion;
            }

            if (execSum > cap.Executive + 1e-9 || audSum > cap.Auditory + 1e-9 || locSum > cap.Locomotion + 1e-9)
            {
                throw new InvalidOperationException(
                    $"Multi-dimensional capacity invariant violated: Alloc=({execSum:F1},{audSum:F1},{locSum:F1}) > Cap=({cap.Executive:F1},{cap.Auditory:F1},{cap.Locomotion:F1}).");
            }
        });

        // 14. 挂载开放插件扩展（例如 R31-L04 Fishing 插件），无需改写上述任何领域分支。
        if (pluginInstallers is not null)
        {
            foreach (var installer in pluginInstallers)
            {
                installer(builder, llmPrincipal);
            }
        }

        var runtime = builder.Build();
        var llmClient = runtime.CreateClient(llmPrincipal);
        var llmAdapter = new ScriptedLlmAdapter(llmClient);

        return new CaseCFiveDomainScenario(
            runtime,
            llmAdapter,
            runtime.CreateClient(worldOwner),
            runtime.CreateClient(workOwner),
            runtime.CreateClient(perceptionOwner),
            healthKey,
            workKey,
            worldKey,
            travelKey,
            attentionKey,
            perceptionKey,
            cognitionKey,
            worldRoadClosureTx,
            worldCloseStopATx,
            workDeadlineTx,
            worldAmbientWeatherTx,
            submitStimulusTx);
    }

    private static void ReplanVectorAllocations(CaseCAttentionBehaviorState att)
    {
        var cap = att.EffectiveCapacity;
        var remExec = cap.Executive;
        var remAud = cap.Auditory;
        var remLoc = cap.Locomotion;

        foreach (var act in att.Activities.Values.OrderBy(a => a.Priority).ThenBy(a => a.Id, StringComparer.Ordinal).ToList())
        {
            if (act.Mode == ActivityMode.Completed)
            {
                att.Activities[act.Id] = act with { Allocated = new CapacityVector(0.0, 0.0, 0.0) };
                continue;
            }

            // 已被容量冲击暂停且标记需显式恢复的活动，即便后续容量恢复也不自动重启。
            if (act.RequiresExplicitResume)
            {
                att.Activities[act.Id] = act with
                {
                    Allocated = new CapacityVector(0.0, 0.0, 0.0),
                    Mode = ActivityMode.Paused
                };
                continue;
            }

            if (remExec >= act.Demand.Executive &&
                remAud >= act.Demand.Auditory &&
                remLoc >= act.Demand.Locomotion)
            {
                att.Activities[act.Id] = act with
                {
                    Allocated = act.Demand,
                    Mode = ActivityMode.Active
                };
                remExec -= act.Demand.Executive;
                remAud -= act.Demand.Auditory;
                remLoc -= act.Demand.Locomotion;
            }
            else if (act.MinExecutive > 0.0 && remExec >= act.MinExecutive &&
                     remAud >= act.Demand.Auditory && remLoc >= act.Demand.Locomotion)
            {
                var alloc = new CapacityVector(remExec, act.Demand.Auditory, act.Demand.Locomotion);
                att.Activities[act.Id] = act with
                {
                    Allocated = alloc,
                    Mode = ActivityMode.Degraded
                };
                remExec = 0.0;
                remAud -= act.Demand.Auditory;
                remLoc -= act.Demand.Locomotion;
            }
            else
            {
                att.Activities[act.Id] = act with
                {
                    Allocated = new CapacityVector(0.0, 0.0, 0.0),
                    Mode = ActivityMode.Paused,
                    RequiresExplicitResume = string.Equals(act.Id, "work", StringComparison.Ordinal)
                };
            }
        }
    }
}

/// <summary>
/// 表示 R31-L04 零入侵外部插件 <c>Fishing</c> 拥有的独立不可变状态。
/// </summary>
/// <param name="HasRod">是否携带钓竿。</param>
/// <param name="IsAtRiver">当前是否位于河边（动态决定 <c>fishing.cast_line</c> 是否开放）。</param>
/// <param name="FishCaught">累计钓获鱼数。</param>
public readonly record struct FishingPluginState(
    bool HasRod,
    bool IsAtRiver,
    int FishCaught);

/// <summary>
/// 提供 R31-L04 可扩展性验证所需的独立 <c>Fishing</c> 插件安装器：不修改 Kernel 或任何既有领域分支，
/// 即可通过统一公共目录被外部脚本化 LLM 发现、动态显隐并结构化调用。
/// </summary>
public static class FishingPlugin
{
    private static readonly IStructuredCodec<FishingPluginState> FishingStateCodec =
        R31StructuredCodecs.CreateStructJsonCodec<FishingPluginState>();

    /// <summary>
    /// 向目标运行实例构建器注册独立的 <c>Fishing</c> 所有者、状态、动态可用命令及只读查询，并向外部 LLM 授权。
    /// </summary>
    /// <param name="builder">目标运行时构建器。</param>
    /// <param name="llmPrincipal">外部脚本化 LLM 授权主体标识。</param>
    public static void Install(KernelRuntimeBuilder builder, ExternalPrincipalId llmPrincipal)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var fishingOwner = builder.RegisterOwner(new NamespaceId("plugin.fishing"), new SymbolName("angler"));
        var fishingKey = builder.RegisterState(
            fishingOwner,
            new SymbolName("state"),
            new FishingPluginState(HasRod: true, IsAtRiver: false, FishCaught: 0));

        var (_, arriveRiverExportId) = builder.RegisterTool<Unit, Unit>(
            fishingOwner,
            new NamespaceId("plugin.fishing.public"),
            new SymbolName("arrive-at-river"),
            (ctx, _) =>
            {
                var s = ctx.Read(fishingKey);
                ctx.Write(fishingKey, s with { IsAtRiver = true });
                return Unit.Value;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable,
            new ExportRegistrationOptions
            {
                PublicName = "fishing.arrive_at_river",
                Description = "前往河边以开放抛竿钓鱼能力。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                Availability = (state, _) => !state.Read(fishingKey).IsAtRiver
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance,
            RejectionPolicy.Consumable);

        var (_, castLineExportId) = builder.RegisterTool<Unit, int>(
            fishingOwner,
            new NamespaceId("plugin.fishing.public"),
            new SymbolName("cast-line"),
            (ctx, _) =>
            {
                var s = ctx.Read(fishingKey);
                if (!s.HasRod || !s.IsAtRiver)
                {
                    ctx.Reject("FISHING_UNAVAILABLE", "Cannot cast line without rod at river.");
                }

                var nextCount = s.FishCaught + 1;
                ctx.Write(fishingKey, s with { FishCaught = nextCount });
                return nextCount;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable,
            new ExportRegistrationOptions
            {
                PublicName = "fishing.cast_line",
                Description = "在持有钓竿且位于河边时抛竿钓鱼（动态可用性示例）。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                Availability = (state, _) =>
                {
                    var s = state.Read(fishingKey);
                    return s.HasRod && s.IsAtRiver;
                }
            },
            UnitStructuredCodec.Instance,
            new DelegateStructuredCodec<int>(
                el => el.ValueKind == JsonValueKind.Object && el.TryGetProperty("fishCaught", out var p) && p.TryGetInt32(out var c)
                    ? (true, c, string.Empty)
                    : (false, 0, "Expected integer 'fishCaught'."),
                count => StructuredPayload.FromJson($"{{\"fishCaught\":{count}}}")),
            RejectionPolicy.Consumable);

        var (_, getStatusExportId) = builder.RegisterQueryTool<Unit, FishingPluginState>(
            fishingOwner,
            new NamespaceId("plugin.fishing.public"),
            new SymbolName("get-status"),
            (ctx, _) => ctx.Read(fishingKey),
            new ExportRegistrationOptions
            {
                PublicName = "fishing.get_status",
                Description = "只读查询当前钓鱼插件状态。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            FishingStateCodec);

        builder.GrantAccess(arriveRiverExportId, llmPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(castLineExportId, llmPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(getStatusExportId, llmPrincipal, CapabilityAccessModes.Query);
    }
}
