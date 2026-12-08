// ============================================================================
// 模块分层：Sample - 最小 Life Core 原型模型与脚本协调器（Avls.LifeCorePrototype）
// 文件职责：在内核外部实现最小人格领域模型（Health、Perception、Attention、Behavior、
//           Cognition 与开放活动扩展入口），验证 L01–L05 自主时间演进、资源规划与异步认知闭环。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.Kernel.Runtime.Scheduling;

namespace Avls.LifeCorePrototype;

/// <summary>
/// 表示由 <c>Behavior</c> 领域层管理的活动当前运行模式（内核本身无活动概念）。
/// </summary>
public enum ActivityMode
{
    /// <summary>正常运行，获得全额或目标所需资源分配。</summary>
    Active = 0,

    /// <summary>资源受限下降级运行，按实际分配比例累积进度。</summary>
    Degraded = 1,

    /// <summary>因硬容量不足或领域决策暂时暂停，分配量为 0。</summary>
    Paused = 2,

    /// <summary>已达到目标进度并完成。</summary>
    Completed = 3,

    /// <summary>高风险活动在失能状态下无法安全暂停，转入确定性应急兜底模式。</summary>
    IncapableFallback = 4
}

/// <summary>
/// 表示认知请求当前的生命周期状态。
/// </summary>
public enum CognitiveRequestStatus
{
    /// <summary>已提交至权威状态，等待内核外宿主异步执行推理。</summary>
    Pending = 0,

    /// <summary>已合法接纳模型工具响应并完成结算。</summary>
    Completed = 1,

    /// <summary>超过有效期未获有效响应，已触发确定性程序兜底。</summary>
    TimedOutFallback = 2,

    /// <summary>因认知容量降为 0 无法唤醒推理，已按确定性失能策略就地处置。</summary>
    DeterministicIncapableHandled = 3
}

/// <summary>
/// 表示生命体生理健康子系统的不可变状态。
/// </summary>
/// <param name="Health">当前健康值。</param>
/// <param name="DecayPerMinute">每分钟健康下降速率。</param>
/// <param name="SevereThreshold">触发重伤事件与认知刺激的健康临界值。</param>
/// <param name="IsSeverelyInjured">指示当前是否已处于重伤状态。</param>
public readonly record struct HealthState(
    double Health,
    double DecayPerMinute,
    double SevereThreshold,
    bool IsSeverelyInjured);

/// <summary>
/// 表示单个活动在 <c>Behavior</c> 聚合中的状态记录。
/// </summary>
/// <param name="Id">活动唯一标识符（例如 <c>"work"</c>、<c>"music"</c>、<c>"sports"</c>）。</param>
/// <param name="Priority">规划优先级（数值越小优先级越高）。</param>
/// <param name="Demand">活动完整运行所需的注意力/执行容量。</param>
/// <param name="MinViableAllocation">允许降级运行的最低容量；低于此值时只能暂停或进入应急模式。</param>
/// <param name="Allocated">当前分配到的实际硬容量。</param>
/// <param name="Mode">当前活动模式。</param>
/// <param name="Progress">已累积完成的活动进度。</param>
/// <param name="ProgressRatePerMinute">全额分配下每分钟推进的进度。</param>
/// <param name="TargetProgress">若非空，表示达到该目标进度后自动完成该活动。</param>
/// <param name="CanPauseSafely">指示容量不足时是否可以安全暂停；为 <see langword="false"/> 时进入应急兜底。</param>
/// <param name="IsExplicitlyPaused">指示该活动是否被显式暂停（显式暂停期间即使容量空闲也不自动恢复，直至显式恢复）。</param>
public sealed record ActivityEntry(
    string Id,
    int Priority,
    double Demand,
    double MinViableAllocation,
    double Allocated,
    ActivityMode Mode,
    double Progress,
    double ProgressRatePerMinute,
    double? TargetProgress,
    bool CanPauseSafely,
    bool IsExplicitlyPaused = false);

/// <summary>
/// 表示 <c>Attention</c> 拥有的容量影响与资源分配权威聚合状态（经 <see cref="JsonValueCodec{T}"/> 隔离）。
/// </summary>
public sealed class AttentionState
{
    /// <summary>获取或设置基础执行控制容量。</summary>
    public double BaseCapacity { get; set; } = 100.0;

    /// <summary>获取或设置基础认知容量。</summary>
    public double BaseCognitiveCapacity { get; set; } = 100.0;

    /// <summary>获取或设置按来源键登记的执行容量偏移量集合。</summary>
    public Dictionary<string, double> CapacityEffects { get; set; } = new(StringComparer.Ordinal);

    /// <summary>获取或设置按来源键登记的认知容量偏移量集合。</summary>
    public Dictionary<string, double> CognitiveEffects { get; set; } = new(StringComparer.Ordinal);

    /// <summary>获取或设置当前对各活动的实际硬分配表（任意提交根下总和不得超过有效容量）。</summary>
    public Dictionary<string, double> Allocations { get; set; } = new(StringComparer.Ordinal);

    /// <summary>计算当前有效执行控制容量（不低于 0）。</summary>
    public double EffectiveCapacity => Math.Max(0.0, BaseCapacity + CapacityEffects.Values.Sum());

    /// <summary>计算当前有效认知容量（不低于 0）。</summary>
    public double EffectiveCognitiveCapacity => Math.Max(0.0, BaseCognitiveCapacity + CognitiveEffects.Values.Sum());
}

/// <summary>
/// 表示 <c>Behavior</c> 拥有的开放活动注册表状态（不依赖具体活动枚举或分支）。
/// </summary>
public sealed class BehaviorState
{
    /// <summary>获取或设置已注册的活动字典。</summary>
    public Dictionary<string, ActivityEntry> Activities { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 记录一次感知刺激条目。
/// </summary>
/// <param name="Source">刺激来源标识。</param>
/// <param name="Severity">刺激严重度（0.0–1.0）。</param>
/// <param name="Summary">刺激描述摘要。</param>
/// <param name="ObservedAt">观测时的逻辑时刻。</param>
public sealed record StimulusEntry(
    string Source,
    double Severity,
    string Summary,
    LogicalInstant ObservedAt);

/// <summary>
/// 表示 <c>Perception</c> 拥有的感知刺激记录聚合。
/// </summary>
public sealed class PerceptionState
{
    /// <summary>获取或设置已提交的感知刺激历史列表。</summary>
    public List<StimulusEntry> Stimuli { get; set; } = [];
}

/// <summary>
/// 表示一条已提交且可由内核外宿主演示适配器观测的认知评估请求。
/// </summary>
/// <param name="RequestId">请求递增编号。</param>
/// <param name="Generation">所属认知代次。</param>
/// <param name="Reason">触发该认知机会的原因代码。</param>
/// <param name="CreatedAt">请求创建的逻辑时刻。</param>
/// <param name="ExpiresAt">请求失效并触发程序兜底的逻辑时刻。</param>
/// <param name="Status">请求当前状态。</param>
/// <param name="AppliedIntent">若已应用模型工具意图，对应的工具动作说明。</param>
public sealed record CognitiveRequestEntry(
    int RequestId,
    int Generation,
    string Reason,
    LogicalInstant CreatedAt,
    LogicalInstant ExpiresAt,
    CognitiveRequestStatus Status,
    string? AppliedIntent);

/// <summary>
/// 表示 <c>Cognition</c> 拥有的认知请求队列与代次状态。
/// </summary>
public sealed class CognitionState
{
    /// <summary>获取或设置下一个待分配的请求编号。</summary>
    public int NextRequestId { get; set; } = 1;

    /// <summary>获取或设置当前有效认知代次；状态发生重大迁移时可递增。</summary>
    public int CurrentGeneration { get; set; } = 1;

    /// <summary>获取或设置当前保留的认知请求记录列表。</summary>
    public List<CognitiveRequestEntry> Requests { get; set; } = [];

    /// <summary>获取或设置已幂等处理过的响应键集合，防止重复回包产生二次副作用。</summary>
    public HashSet<string> AppliedResponseKeys { get; set; } = new(StringComparer.Ordinal);

    /// <summary>获取或设置累计执行的兜底次数。</summary>
    public int FallbackCount { get; set; }

    /// <summary>获取或设置累计处理的无认知能力确定性处置次数。</summary>
    public int IncapableFallbackCount { get; set; }
}

/// <summary>
/// 提交给 LC 公共能力接口的容量影响参数。
/// </summary>
/// <param name="EffectKey">来源影响唯一键（例如 <c>"health.injury"</c> 或 <c>"sports.fatigue"</c>）。</param>
/// <param name="CapacityDelta">执行控制容量增量（负值表示损耗）。</param>
/// <param name="CognitiveDelta">认知容量增量。</param>
/// <param name="Reason">变更原因标签。</param>
public readonly record struct CapacityEffectArgs(
    string EffectKey,
    double CapacityDelta,
    double CognitiveDelta,
    string Reason);

/// <summary>
/// 提交给 <c>Perception</c> 的刺激输入参数。
/// </summary>
/// <param name="Source">刺激来源。</param>
/// <param name="Severity">严重度（0.0–1.0）。</param>
/// <param name="Summary">摘要文本。</param>
/// <param name="RequestTimeout">若唤醒认知请求，对应的超时窗口长度。</param>
public readonly record struct StimulusArgs(
    string Source,
    double Severity,
    string Summary,
    TimeSpan RequestTimeout);

/// <summary>
/// 提交给 <c>Cognition</c> 的内部认知评估触发参数。
/// </summary>
/// <param name="Reason">触发原因标签。</param>
/// <param name="RequestTimeout">请求超时窗口。</param>
public readonly record struct CognitiveReviewArgs(string Reason, TimeSpan RequestTimeout);

/// <summary>
/// 外部通过模型工具回包提交认知响应的输入参数。
/// </summary>
/// <param name="RequestId">目标请求编号。</param>
/// <param name="Generation">响应生成时观测到的认知代次。</param>
/// <param name="ResponseKey">幂等去重响应键。</param>
/// <param name="ToolAction">模型选择执行的领域工具动作（例如 <c>"pause-activity:work"</c> 或 <c>"ack"</c>）。</param>
public readonly record struct CognitiveResponseArgs(
    int RequestId,
    int Generation,
    string ResponseKey,
    string ToolAction);

/// <summary>
/// 外部插件在装配阶段向 <c>Behavior</c> 注册新活动时使用的开放定义，无需修改任何既有人格分支。
/// </summary>
/// <param name="Id">活动标识。</param>
/// <param name="Priority">规划优先级。</param>
/// <param name="Demand">需求容量。</param>
/// <param name="MinViableAllocation">最小可降级分配量。</param>
/// <param name="ProgressRatePerMinute">每分钟推进进度。</param>
/// <param name="TargetProgress">可选完成目标进度。</param>
/// <param name="CanPauseSafely">是否可安全暂停。</param>
public sealed record ActivityDefinition(
    string Id,
    int Priority,
    double Demand,
    double MinViableAllocation,
    double ProgressRatePerMinute,
    double? TargetProgress = null,
    bool CanPauseSafely = true);

/// <summary>
/// 描述外部插件向原型世界挂载额外行为的回调契约。
/// </summary>
/// <param name="Builder">正在装配中的运行时构建器。</param>
/// <param name="Contracts">Life Core 公共领域能力契约（不暴露具体其他插件实现）。</param>
public delegate void LifeCorePluginInstaller(KernelRuntimeBuilder Builder, LifeCorePublicContracts Contracts);

/// <summary>
/// 向外围插件公开的 Life Core 稳定领域契约句柄（插件仅依赖此契约，不相互直接引用）。
/// </summary>
public sealed class LifeCorePublicContracts
{
    internal LifeCorePublicContracts(
        ExternalPrincipalId hostPrincipal,
        TransactionHandle<CapacityEffectArgs, Unit> applyCapacityEffectTx,
        TransactionHandle<StimulusArgs, Unit> submitStimulusTx,
        TransactionHandle<ActivityDefinition, Unit> registerDynamicActivityTx,
        TransactionHandle<string, Unit> pauseActivityTx,
        TransactionHandle<string, Unit> resumeActivityTx)
    {
        HostPrincipal = hostPrincipal;
        ApplyCapacityEffectTx = applyCapacityEffectTx;
        SubmitStimulusTx = submitStimulusTx;
        RegisterDynamicActivityTx = registerDynamicActivityTx;
        PauseActivityTx = pauseActivityTx;
        ResumeActivityTx = resumeActivityTx;
    }

    /// <summary>获取外部宿主驱动主体标识，供插件按需授予自身公共命令的外部调用权限。</summary>
    public ExternalPrincipalId HostPrincipal { get; }

    /// <summary>提交来源容量影响并同步触发注意力重规划与行为合法化。</summary>
    public TransactionHandle<CapacityEffectArgs, Unit> ApplyCapacityEffectTx { get; }

    /// <summary>向感知系统提交领域刺激并由感知与认知独立决定是否触发认知请求。</summary>
    public TransactionHandle<StimulusArgs, Unit> SubmitStimulusTx { get; }

    /// <summary>在运行期向行为表动态加入新活动并立即重新规划资源分配。</summary>
    public TransactionHandle<ActivityDefinition, Unit> RegisterDynamicActivityTx { get; }

    /// <summary>请求显式暂停指定活动并重规划剩余活动资源。</summary>
    public TransactionHandle<string, Unit> PauseActivityTx { get; }

    /// <summary>请求解除指定活动的显式暂停标记并重新规划资源分配。</summary>
    public TransactionHandle<string, Unit> ResumeActivityTx { get; }
}

/// <summary>
/// 封装已构建完毕的 Life Core 原型运行实例、绑定宿主客户端、状态键与全部公共/外部测试句柄。
/// </summary>
public sealed class LifeCorePrototypeWorld : IDisposable
{
    internal LifeCorePrototypeWorld(
        KernelRuntime runtime,
        RuntimeClient hostClient,
        StateKey<HealthState> healthKey,
        StateKey<AttentionState> attentionKey,
        StateKey<BehaviorState> behaviorKey,
        StateKey<PerceptionState> perceptionKey,
        StateKey<CognitionState> cognitionKey,
        LifeCorePublicContracts contracts,
        TransactionHandle<double, Unit> externalInjuryTx,
        TransactionHandle<CognitiveResponseArgs, string> handleCognitiveResponseTx,
        TransactionHandle<Unit, Unit> advanceGenerationTx)
    {
        Runtime = runtime;
        HostClient = hostClient;
        HealthKey = healthKey;
        AttentionKey = attentionKey;
        BehaviorKey = behaviorKey;
        PerceptionKey = perceptionKey;
        CognitionKey = cognitionKey;
        Contracts = contracts;
        ExternalInjuryTx = externalInjuryTx;
        HandleCognitiveResponseTx = handleCognitiveResponseTx;
        AdvanceGenerationTx = advanceGenerationTx;
    }

    /// <summary>获取内核运行实例。</summary>
    public KernelRuntime Runtime { get; }

    /// <summary>获取获授原型外部命令入口权限的宿主客户端。</summary>
    public RuntimeClient HostClient { get; }

    /// <summary>获取健康状态键。</summary>
    public StateKey<HealthState> HealthKey { get; }

    /// <summary>获取注意力与资源分配状态键。</summary>
    public StateKey<AttentionState> AttentionKey { get; }

    /// <summary>获取行为活动聚合状态键。</summary>
    public StateKey<BehaviorState> BehaviorKey { get; }

    /// <summary>获取感知刺激记录状态键。</summary>
    public StateKey<PerceptionState> PerceptionKey { get; }

    /// <summary>获取认知请求与代次状态键。</summary>
    public StateKey<CognitionState> CognitionKey { get; }

    /// <summary>获取 Life Core 公共能力契约。</summary>
    public LifeCorePublicContracts Contracts { get; }

    /// <summary>获取外部立即注入伤害事件的事务句柄（用于 L01 对比验证）。</summary>
    public TransactionHandle<double, Unit> ExternalInjuryTx { get; }

    /// <summary>获取处理异步认知模型回包工具意图的外部事务句柄。</summary>
    public TransactionHandle<CognitiveResponseArgs, string> HandleCognitiveResponseTx { get; }

    /// <summary>获取推进认知代次的外部事务句柄（用于 L05 过时代次测试）。</summary>
    public TransactionHandle<Unit, Unit> AdvanceGenerationTx { get; }

    /// <summary>释放底层内核运行实例。</summary>
    public void Dispose() => Runtime.Dispose();
}

/// <summary>
/// 构造最小 Life Core 原型世界的装配工厂，支持外围插件（如 <c>Sports</c>）在不修改核心代码下独立扩展。
/// </summary>
public static class LifeCorePrototypeFactory
{
    /// <summary>
    /// 装配并构建一套完整的最小 Life Core 原型运行实例。
    /// </summary>
    /// <param name="initialInstant">初始逻辑时刻（默认为 09:00）。</param>
    /// <param name="initialHealth">初始健康值（默认 80）。</param>
    /// <param name="baseCapacity">初始基础执行控制容量（默认 100）。</param>
    /// <param name="baseCognitiveCapacity">初始基础认知容量（默认 100）。</param>
    /// <param name="initialActivities">装配期注册的初始活动定义列表。</param>
    /// <param name="pluginInstallers">可选的额外独立插件装配回调（例如安装 <c>Sports</c> 影响）。</param>
    /// <returns>构建完成的 <see cref="LifeCorePrototypeWorld"/>。</returns>
    public static LifeCorePrototypeWorld Create(
        LogicalInstant? initialInstant = null,
        double initialHealth = 80.0,
        double baseCapacity = 100.0,
        double baseCognitiveCapacity = 100.0,
        IEnumerable<ActivityDefinition>? initialActivities = null,
        IEnumerable<LifeCorePluginInstaller>? pluginInstallers = null)
    {
        var startInstant = initialInstant ?? new LogicalInstant(TimeSpan.FromHours(9).Ticks);
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("life.core.proto"),
            InitialInstant = startInstant
        });

        var healthOwner = builder.RegisterOwner(new NamespaceId("life.edge"), new SymbolName("health"));
        var attentionOwner = builder.RegisterOwner(new NamespaceId("life.core"), new SymbolName("attention"));
        var behaviorOwner = builder.RegisterOwner(new NamespaceId("life.core"), new SymbolName("behavior"));
        var perceptionOwner = builder.RegisterOwner(new NamespaceId("life.core"), new SymbolName("perception"));
        var cognitionOwner = builder.RegisterOwner(new NamespaceId("life.core"), new SymbolName("cognition"));
        var hostPrincipal = builder.RegisterExternalPrincipal(new NamespaceId("life.host"), new SymbolName("driver"));

        var healthKey = builder.RegisterState(
            healthOwner,
            new SymbolName("state"),
            new HealthState(
                Health: initialHealth,
                DecayPerMinute: 1.0,
                SevereThreshold: 30.0,
                IsSeverelyInjured: initialHealth <= 30.0));

        // 1. 先按初始活动列表计算装配期合法分配，保证第 0 号根即满足全部资源硬约束。
        var activitiesList = (initialActivities ??
        [
            new ActivityDefinition("work", Priority: 1, Demand: 80.0, MinViableAllocation: 50.0, ProgressRatePerMinute: 1.0)
        ]).ToList();

        var initialAttention = new AttentionState
        {
            BaseCapacity = baseCapacity,
            BaseCognitiveCapacity = baseCognitiveCapacity
        };

        var initialBehavior = new BehaviorState();
        ComputeFeasiblePlan(activitiesList, initialAttention, initialBehavior);

        var attentionKey = builder.RegisterState(
            attentionOwner,
            new SymbolName("state"),
            initialAttention,
            new JsonValueCodec<AttentionState>());

        var behaviorKey = builder.RegisterState(
            behaviorOwner,
            new SymbolName("state"),
            initialBehavior,
            new JsonValueCodec<BehaviorState>());

        var perceptionKey = builder.RegisterState(
            perceptionOwner,
            new SymbolName("state"),
            new PerceptionState(),
            new JsonValueCodec<PerceptionState>());

        var cognitionKey = builder.RegisterState(
            cognitionOwner,
            new SymbolName("state"),
            new CognitionState(),
            new JsonValueCodec<CognitionState>());

        // 2. 注册 Cognition 请求生成与超时兜底机制；严禁在事务内 await 外部推理。
        TransactionHandle<int, Unit> timeoutFallbackTx = default;

        var applyTimeoutFallbackTx = builder.RegisterTransaction<int>(
            cognitionOwner,
            new NamespaceId("life.core.cognition"),
            new SymbolName("timeout-fallback"),
            (ctx, requestId) =>
            {
                var cog = ctx.Read(cognitionKey);
                var idx = cog.Requests.FindIndex(r => r.RequestId == requestId);
                if (idx < 0 || cog.Requests[idx].Status != CognitiveRequestStatus.Pending)
                {
                    return;
                }

                cog.Requests[idx] = cog.Requests[idx] with
                {
                    Status = CognitiveRequestStatus.TimedOutFallback,
                    AppliedIntent = "fallback:auto-stabilize"
                };
                cog.FallbackCount++;
                ctx.Write(cognitionKey, cog);
            },
            TransactionPermissions.Schedulable);
        timeoutFallbackTx = applyTimeoutFallbackTx;

        var requestReviewTx = builder.RegisterTransaction<CognitiveReviewArgs>(
            cognitionOwner,
            new NamespaceId("life.core.cognition"),
            new SymbolName("request-review"),
            (ctx, req) =>
            {
                var attention = ctx.Read(attentionKey);
                var cog = ctx.Read(cognitionKey);
                var reqId = cog.NextRequestId++;

                // L03：若当前认知容量归零，不发起外部异步请求，改为就地确定性失能处置。
                if (attention.EffectiveCognitiveCapacity <= 0.0)
                {
                    cog.Requests.Add(new CognitiveRequestEntry(
                        reqId,
                        cog.CurrentGeneration,
                        req.Reason,
                        ctx.Now,
                        ctx.Now,
                        CognitiveRequestStatus.DeterministicIncapableHandled,
                        "deterministic:incapable-safe-mode"));
                    cog.IncapableFallbackCount++;
                    ctx.Write(cognitionKey, cog);
                    return;
                }

                var expiresAt = ctx.Now + req.RequestTimeout;
                cog.Requests.Add(new CognitiveRequestEntry(
                    reqId,
                    cog.CurrentGeneration,
                    req.Reason,
                    ctx.Now,
                    expiresAt,
                    CognitiveRequestStatus.Pending,
                    AppliedIntent: null));
                ctx.Write(cognitionKey, cog);

                // 安排独立的到期超时检查，使世界推进到 ExpiresAt 时即使模型未回包也能合法兜底。
                ctx.Schedule(timeoutFallbackTx, reqId, expiresAt);
            },
            TransactionPermissions.InternalInvokable);

        // 3. 注册 Perception 刺激入口：即使资源尚充足，严重刺激仍能独立形成认知机会（L03）。
        var submitStimulusTx = builder.RegisterTransaction<StimulusArgs>(
            perceptionOwner,
            new NamespaceId("life.core.perception"),
            new SymbolName("submit-stimulus"),
            (ctx, args) =>
            {
                var perception = ctx.Read(perceptionKey);
                perception.Stimuli.Add(new StimulusEntry(args.Source, args.Severity, args.Summary, ctx.Now));
                ctx.Write(perceptionKey, perception);

                if (args.Severity >= 0.7)
                {
                    ctx.Invoke(requestReviewTx, new CognitiveReviewArgs($"stimulus:{args.Source}", args.RequestTimeout));
                }
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable);

        // 4. 注册 Behavior 重规划同步入口与 Attention 容量合并入口（共同提交合法分配与活动状态）。
        var applyBehaviorPlanTx = builder.RegisterTransaction<Dictionary<string, double>>(
            behaviorOwner,
            new NamespaceId("life.core.behavior"),
            new SymbolName("apply-plan"),
            (ctx, newAllocations) =>
            {
                var behavior = ctx.Read(behaviorKey);
                foreach (var id in behavior.Activities.Keys.ToList())
                {
                    var act = behavior.Activities[id];
                    if (act.Mode == ActivityMode.Completed || act.IsExplicitlyPaused)
                    {
                        continue;
                    }

                    var alloc = newAllocations.TryGetValue(id, out var a) ? a : 0.0;
                    var nextMode = DetermineMode(act, alloc);
                    behavior.Activities[id] = act with
                    {
                        Allocated = alloc,
                        Mode = nextMode
                    };
                }

                ctx.Write(behaviorKey, behavior);
            },
            TransactionPermissions.InternalInvokable,
            argsCodec: new JsonValueCodec<Dictionary<string, double>>());

        var replanAttentionAndBehaviorTx = builder.RegisterTransaction<Unit>(
            attentionOwner,
            new NamespaceId("life.core.attention"),
            new SymbolName("replan"),
            (ctx, _) =>
            {
                var attention = ctx.Read(attentionKey);
                var behavior = ctx.Read(behaviorKey);
                var planned = AllocateCapacities(behavior.Activities.Values, attention.EffectiveCapacity);
                attention.Allocations = planned;
                ctx.Write(attentionKey, attention);
                ctx.Invoke(applyBehaviorPlanTx, planned);
            },
            TransactionPermissions.InternalInvokable);

        var applyCapacityEffectTx = builder.RegisterTransaction<CapacityEffectArgs>(
            attentionOwner,
            new NamespaceId("life.core.attention"),
            new SymbolName("apply-capacity-effect"),
            (ctx, effect) =>
            {
                var attention = ctx.Read(attentionKey);
                if (Math.Abs(effect.CapacityDelta) < 1e-12)
                {
                    attention.CapacityEffects.Remove(effect.EffectKey);
                }
                else
                {
                    attention.CapacityEffects[effect.EffectKey] = effect.CapacityDelta;
                }

                if (Math.Abs(effect.CognitiveDelta) < 1e-12)
                {
                    attention.CognitiveEffects.Remove(effect.EffectKey);
                }
                else
                {
                    attention.CognitiveEffects[effect.EffectKey] = effect.CognitiveDelta;
                }

                ctx.Write(attentionKey, attention);
                ctx.Invoke(replanAttentionAndBehaviorTx, Unit.Value);
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable);

        var registerDynamicActivityTx = builder.RegisterTransaction<ActivityDefinition>(
            behaviorOwner,
            new NamespaceId("life.core.behavior"),
            new SymbolName("register-activity"),
            (ctx, def) =>
            {
                var behavior = ctx.Read(behaviorKey);
                behavior.Activities[def.Id] = new ActivityEntry(
                    def.Id,
                    def.Priority,
                    def.Demand,
                    def.MinViableAllocation,
                    Allocated: 0.0,
                    ActivityMode.Paused,
                    Progress: 0.0,
                    def.ProgressRatePerMinute,
                    def.TargetProgress,
                    def.CanPauseSafely);
                ctx.Write(behaviorKey, behavior);
                ctx.Invoke(replanAttentionAndBehaviorTx, Unit.Value);
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable);

        var pauseActivityTx = builder.RegisterTransaction<string>(
            behaviorOwner,
            new NamespaceId("life.core.behavior"),
            new SymbolName("pause-activity"),
            (ctx, activityId) =>
            {
                var behavior = ctx.Read(behaviorKey);
                if (behavior.Activities.TryGetValue(activityId, out var act) && act.Mode != ActivityMode.Completed)
                {
                    behavior.Activities[activityId] = act with
                    {
                        Allocated = 0.0,
                        Mode = act.CanPauseSafely ? ActivityMode.Paused : ActivityMode.IncapableFallback,
                        IsExplicitlyPaused = true
                    };
                    ctx.Write(behaviorKey, behavior);
                    ctx.Invoke(replanAttentionAndBehaviorTx, Unit.Value);
                }
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable);

        var resumeActivityTx = builder.RegisterTransaction<string>(
            behaviorOwner,
            new NamespaceId("life.core.behavior"),
            new SymbolName("resume-activity"),
            (ctx, activityId) =>
            {
                var behavior = ctx.Read(behaviorKey);
                if (behavior.Activities.TryGetValue(activityId, out var act) &&
                    act.Mode != ActivityMode.Completed &&
                    act.IsExplicitlyPaused)
                {
                    behavior.Activities[activityId] = act with
                    {
                        IsExplicitlyPaused = false
                    };
                    ctx.Write(behaviorKey, behavior);
                    ctx.Invoke(replanAttentionAndBehaviorTx, Unit.Value);
                }
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable);

        var completeActivitiesTx = builder.RegisterTransaction<Unit>(
            behaviorOwner,
            new NamespaceId("life.core.behavior"),
            new SymbolName("complete-due-activities"),
            (ctx, _) =>
            {
                var behavior = ctx.Read(behaviorKey);
                var anyCompleted = false;
                foreach (var id in behavior.Activities.Keys.ToList())
                {
                    var act = behavior.Activities[id];
                    if (act.Mode != ActivityMode.Completed &&
                        act.TargetProgress.HasValue &&
                        act.Progress >= act.TargetProgress.Value - 1e-6)
                    {
                        behavior.Activities[id] = act with
                        {
                            Progress = act.TargetProgress.Value,
                            Allocated = 0.0,
                            Mode = ActivityMode.Completed
                        };
                        anyCompleted = true;
                    }
                }

                if (anyCompleted)
                {
                    ctx.Write(behaviorKey, behavior);
                    ctx.Invoke(replanAttentionAndBehaviorTx, Unit.Value);
                }
            },
            TransactionPermissions.Predictable);

        // 5. 注册 Health 演化、重伤预测及外部直接重伤事件（预测与 Execute 共用同一 LC 公共能力接口）。
        void ApplyInjuryViaLc(TransactionContext ctx, double healthLoss, string sourceTag)
        {
            var h = ctx.Read(healthKey);
            var nextHealth = Math.Max(0.0, h.Health - healthLoss);
            var becameSevere = nextHealth <= h.SevereThreshold + 1e-6;
            ctx.Write(healthKey, h with
            {
                Health = nextHealth,
                IsSeverelyInjured = becameSevere || h.IsSeverelyInjured
            });

            if (becameSevere)
            {
                // Health 不了解 Work 或 Music 是否存在，仅通过 LC 公共能力接口发布疾病容量影响与不适刺激。
                ctx.Invoke(applyCapacityEffectTx, new CapacityEffectArgs(
                    "health.severe_injury",
                    CapacityDelta: -60.0,
                    CognitiveDelta: 0.0,
                    Reason: sourceTag));
                ctx.Invoke(submitStimulusTx, new StimulusArgs(
                    "health.severe_injury",
                    Severity: 0.95,
                    Summary: $"Severe injury ({sourceTag}), health={nextHealth:F1}",
                    RequestTimeout: TimeSpan.FromMinutes(10)));
            }
        }

        var predictedSevereInjuryTx = builder.RegisterTransaction<Unit>(
            healthOwner,
            new NamespaceId("life.edge.health"),
            new SymbolName("severe-injury-trip"),
            (ctx, _) =>
            {
                var h = ctx.Read(healthKey);
                if (h.IsSeverelyInjured || h.Health > h.SevereThreshold + 1e-6)
                {
                    return;
                }

                ApplyInjuryViaLc(ctx, healthLoss: 0.0, sourceTag: "predicted-decay");
            },
            TransactionPermissions.Predictable);

        var externalInjuryTx = builder.RegisterTransaction<double>(
            healthOwner,
            new NamespaceId("life.edge.health"),
            new SymbolName("external-injury"),
            (ctx, damage) =>
            {
                ApplyInjuryViaLc(ctx, damage, sourceTag: "external-execute");
            },
            TransactionPermissions.ExternalExecutable);

        // 6. 注册 Cognition 外部回包处理（支持重复幂等、超时拒收与过时代次拒绝）及代次递增测试入口。
        var handleCognitiveResponseTx = builder.RegisterTransaction<CognitiveResponseArgs, string>(
            cognitionOwner,
            new NamespaceId("life.core.cognition"),
            new SymbolName("handle-response"),
            (ctx, resp) =>
            {
                var cog = ctx.Read(cognitionKey);

                // 重复回包幂等拦截：若已处理同一 ResponseKey，直接安全返回而不再重复修改领域状态。
                if (cog.AppliedResponseKeys.Contains(resp.ResponseKey))
                {
                    return "duplicate-idempotent";
                }

                if (resp.Generation != cog.CurrentGeneration)
                {
                    ctx.Reject(
                        "stale-generation",
                        $"Response generation {resp.Generation} != current generation {cog.CurrentGeneration}.");
                }

                var idx = cog.Requests.FindIndex(r => r.RequestId == resp.RequestId);
                if (idx < 0)
                {
                    ctx.Reject("request-not-found", $"Cognitive request {resp.RequestId} not found.");
                }

                var req = cog.Requests[idx];
                if (req.Status == CognitiveRequestStatus.TimedOutFallback || ctx.Now > req.ExpiresAt)
                {
                    ctx.Reject("request-expired", $"Cognitive request {resp.RequestId} already expired or fell back.");
                }

                if (req.Status != CognitiveRequestStatus.Pending)
                {
                    return "already-settled-idempotent";
                }

                cog.AppliedResponseKeys.Add(resp.ResponseKey);
                cog.Requests[idx] = req with
                {
                    Status = CognitiveRequestStatus.Completed,
                    AppliedIntent = resp.ToolAction
                };
                ctx.Write(cognitionKey, cog);

                if (resp.ToolAction.StartsWith("pause:", StringComparison.Ordinal))
                {
                    var targetId = resp.ToolAction["pause:".Length..];
                    ctx.Invoke(pauseActivityTx, targetId);
                }

                return $"applied:{resp.ToolAction}";
            },
            TransactionPermissions.ExternalExecutable,
            RejectionPolicy.Consumable);

        var advanceGenerationTx = builder.RegisterTransaction<Unit>(
            cognitionOwner,
            new NamespaceId("life.core.cognition"),
            new SymbolName("advance-generation"),
            (ctx, _) =>
            {
                var cog = ctx.Read(cognitionKey);
                cog.CurrentGeneration++;
                ctx.Write(cognitionKey, cog);
            },
            TransactionPermissions.ExternalExecutable);

        // 6.1 按 R3.1 显式导出与最小授权规则注册跨所有者与外部入口契约（私有预测与超时回调绝不导出）。
        var requestReviewExport = builder.ExportTransaction(
            requestReviewTx,
            new ExportRegistrationOptions
            {
                PublicName = "lc.cognition.request_review",
                Description = "在感知到显著刺激时请求认知评估。",
                InputSchema = R31StructuredCodecs.FlexibleObjectSchema,
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            R31StructuredCodecs.CreateStructJsonCodec<CognitiveReviewArgs>(),
            UnitStructuredCodec.Instance);
        builder.GrantAccess(requestReviewExport, perceptionOwner, CapabilityAccessModes.Invoke);

        var submitStimulusExport = builder.ExportTransaction(
            submitStimulusTx,
            new ExportRegistrationOptions
            {
                PublicName = "lc.perception.submit_stimulus",
                Description = "向感知子系统提交领域刺激并按严重度决定是否唤醒认知评估。",
                InputSchema = R31StructuredCodecs.FlexibleObjectSchema,
                Visibility = ExportVisibility.RuntimeOwners
            },
            R31StructuredCodecs.CreateStructJsonCodec<StimulusArgs>(),
            UnitStructuredCodec.Instance);
        builder.GrantAccess(submitStimulusExport, hostPrincipal, CapabilityAccessModes.Execute);

        var applyBehaviorPlanExport = builder.ExportTransaction(
            applyBehaviorPlanTx,
            new ExportRegistrationOptions
            {
                PublicName = "lc.behavior.apply_plan",
                Description = "将注意力重规划后的资源分配同步应用至各活动模式。",
                InputSchema = R31StructuredCodecs.FlexibleObjectSchema,
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            R31StructuredCodecs.CreateClassJsonCodec(() => new Dictionary<string, double>(StringComparer.Ordinal)),
            UnitStructuredCodec.Instance);
        builder.GrantAccess(applyBehaviorPlanExport, attentionOwner, CapabilityAccessModes.Invoke);

        var replanExport = builder.ExportTransaction(
            replanAttentionAndBehaviorTx,
            new ExportRegistrationOptions
            {
                PublicName = "lc.attention.replan",
                Description = "依据当前有效容量与行为活动表重新计算合法硬分配方案。",
                InputSchema = StructuredSchema.EmptyObject(),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(replanExport, behaviorOwner, CapabilityAccessModes.Invoke);

        var applyCapacityEffectExport = builder.ExportTransaction(
            applyCapacityEffectTx,
            new ExportRegistrationOptions
            {
                PublicName = "lc.attention.apply_capacity_effect",
                Description = "登记或清除按来源键隔离的容量影响并同步触发合法化重规划。",
                InputSchema = R31StructuredCodecs.FlexibleObjectSchema,
                Visibility = ExportVisibility.RuntimeOwners
            },
            R31StructuredCodecs.CreateStructJsonCodec<CapacityEffectArgs>(),
            UnitStructuredCodec.Instance);
        builder.GrantAccess(applyCapacityEffectExport, hostPrincipal, CapabilityAccessModes.Execute);

        var registerDynamicActivityExport = builder.ExportTransaction(
            registerDynamicActivityTx,
            new ExportRegistrationOptions
            {
                PublicName = "lc.behavior.register_activity",
                Description = "在运行期向开放活动表动态加入新活动并立即重规划分配。",
                InputSchema = R31StructuredCodecs.FlexibleObjectSchema,
                Visibility = ExportVisibility.RuntimeOwners
            },
            R31StructuredCodecs.CreateClassJsonCodec(() => new ActivityDefinition("placeholder", 1, 1.0, 0.0, 0.0)),
            UnitStructuredCodec.Instance);
        builder.GrantAccess(registerDynamicActivityExport, hostPrincipal, CapabilityAccessModes.Execute);

        var pauseActivityExport = builder.ExportTransaction(
            pauseActivityTx,
            new ExportRegistrationOptions
            {
                PublicName = "lc.behavior.pause_activity",
                Description = "显式暂停指定活动并重规划剩余活动资源。",
                InputSchema = R31StructuredCodecs.SingleStringSchema,
                Visibility = ExportVisibility.RuntimeOwners
            },
            R31StructuredCodecs.SingleStringCodec,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(pauseActivityExport, hostPrincipal, CapabilityAccessModes.Execute);

        var resumeActivityExport = builder.ExportTransaction(
            resumeActivityTx,
            new ExportRegistrationOptions
            {
                PublicName = "lc.behavior.resume_activity",
                Description = "解除指定活动的显式暂停标记并重新分配资源。",
                InputSchema = R31StructuredCodecs.SingleStringSchema,
                Visibility = ExportVisibility.RuntimeOwners
            },
            R31StructuredCodecs.SingleStringCodec,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(resumeActivityExport, hostPrincipal, CapabilityAccessModes.Execute);

        var externalInjuryExport = builder.ExportTransaction(
            externalInjuryTx,
            new ExportRegistrationOptions
            {
                PublicName = "lc.health.external_injury",
                Description = "外部注入即时健康伤害并复用同一 LC 公共契约同步降级。",
                InputSchema = R31StructuredCodecs.SingleNumberSchema,
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            R31StructuredCodecs.SingleNumberCodec,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(externalInjuryExport, hostPrincipal, CapabilityAccessModes.Execute);

        var handleCognitiveResponseExport = builder.ExportTransaction(
            handleCognitiveResponseTx,
            new ExportRegistrationOptions
            {
                PublicName = "lc.cognition.handle_response",
                Description = "接纳并校验异步外部认知模型工具回包，保障幂等去重、超时拒绝与代次校验。",
                InputSchema = R31StructuredCodecs.FlexibleObjectSchema,
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            R31StructuredCodecs.CreateStructJsonCodec<CognitiveResponseArgs>(),
            R31StructuredCodecs.SingleStringCodec);
        builder.GrantAccess(handleCognitiveResponseExport, hostPrincipal, CapabilityAccessModes.Execute);

        var advanceGenerationExport = builder.ExportTransaction(
            advanceGenerationTx,
            new ExportRegistrationOptions
            {
                PublicName = "lc.cognition.advance_generation",
                Description = "推进当前认知代次以模拟重大上下文迁移并使旧代次响应失效。",
                InputSchema = StructuredSchema.EmptyObject(),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(advanceGenerationExport, hostPrincipal, CapabilityAccessModes.Execute);

        // 7. 注册正区间演化：全部基于 Before 状态积分，绝不因边界末端重伤倒算过去进度（L01）。
        builder.RegisterEvolution(healthOwner, (ctx, interval) =>
        {
            var before = ctx.ReadBefore(healthKey);
            if (before.DecayPerMinute <= 0.0)
            {
                return;
            }

            var nextHealth = Math.Max(0.0, before.Health - before.DecayPerMinute * interval.Duration.TotalMinutes);
            ctx.Write(healthKey, before with { Health = nextHealth });
        });

        builder.RegisterEvolution(behaviorOwner, (ctx, interval) =>
        {
            var before = ctx.ReadBefore(behaviorKey);
            var minutes = interval.Duration.TotalMinutes;
            var updated = new BehaviorState();
            foreach (var pair in before.Activities)
            {
                var act = pair.Value;
                if (act.Mode is ActivityMode.Active or ActivityMode.Degraded && act.Allocated > 0.0 && act.Demand > 0.0)
                {
                    var ratio = Math.Min(1.0, act.Allocated / act.Demand);
                    var nextProgress = act.Progress + act.ProgressRatePerMinute * ratio * minutes;
                    if (act.TargetProgress.HasValue)
                    {
                        nextProgress = Math.Min(act.TargetProgress.Value, nextProgress);
                    }

                    updated.Activities[pair.Key] = act with { Progress = nextProgress };
                }
                else
                {
                    updated.Activities[pair.Key] = act;
                }
            }

            ctx.Write(behaviorKey, updated);
        });

        // 8. 注册纯预测器：健康跌破阈值预测 & 活动完成时刻预测。
        builder.RegisterPrediction(healthOwner, (state, now, horizon) =>
        {
            var h = state.Read(healthKey);
            if (h.IsSeverelyInjured || h.DecayPerMinute <= 0.0)
            {
                return [];
            }

            var remaining = h.Health - h.SevereThreshold;
            if (remaining <= 0.0)
            {
                var next = now + TimeSpan.FromTicks(1);
                return next <= horizon ? [PredictionCandidate.Create(next, predictedSevereInjuryTx, Unit.Value)] : [];
            }

            var minutes = remaining / h.DecayPerMinute;
            var ticks = Math.Max(1L, (long)Math.Ceiling(minutes * TimeSpan.TicksPerMinute));
            var eta = now + TimeSpan.FromTicks(ticks);
            return eta > now && eta <= horizon
                ? [PredictionCandidate.Create(eta, predictedSevereInjuryTx, Unit.Value)]
                : [];
        });

        builder.RegisterPrediction(behaviorOwner, (state, now, horizon) =>
        {
            var behavior = state.Read(behaviorKey);
            var candidates = new List<PredictionCandidate>();

            foreach (var act in behavior.Activities.Values)
            {
                if (!act.TargetProgress.HasValue ||
                    act.Mode is not (ActivityMode.Active or ActivityMode.Degraded) ||
                    act.Allocated <= 0.0 ||
                    act.Demand <= 0.0 ||
                    act.ProgressRatePerMinute <= 0.0)
                {
                    continue;
                }

                var remaining = act.TargetProgress.Value - act.Progress;
                if (remaining <= 1e-9)
                {
                    var next = now + TimeSpan.FromTicks(1);
                    if (next <= horizon)
                    {
                        candidates.Add(PredictionCandidate.Create(next, completeActivitiesTx, Unit.Value));
                    }

                    continue;
                }

                var ratio = Math.Min(1.0, act.Allocated / act.Demand);
                var rate = act.ProgressRatePerMinute * ratio;
                var minutes = remaining / rate;
                var ticks = Math.Max(1L, (long)Math.Ceiling(minutes * TimeSpan.TicksPerMinute));
                var eta = now + TimeSpan.FromTicks(ticks);
                if (eta > now && eta <= horizon)
                {
                    candidates.Add(PredictionCandidate.Create(eta, completeActivitiesTx, Unit.Value));
                }
            }

            return candidates;
        });

        // 9. 注册纯最终约束：任何提交时刻总分配硬资源绝不超过当前有效执行容量，且行为表与注意力表完全一致。
        builder.RegisterConstraint("attention-hard-allocation-invariant", view =>
        {
            var attention = view.Current.Read(attentionKey);
            var behavior = view.Current.Read(behaviorKey);
            var totalAllocated = attention.Allocations.Values.Sum();

            if (totalAllocated > attention.EffectiveCapacity + 1e-9)
            {
                throw new InvalidOperationException(
                    $"Hard capacity violated: allocated {totalAllocated:F2} > effective capacity {attention.EffectiveCapacity:F2}.");
            }

            foreach (var act in behavior.Activities.Values)
            {
                if (act.Mode == ActivityMode.Completed)
                {
                    continue;
                }

                var allocInAttention = attention.Allocations.TryGetValue(act.Id, out var v) ? v : 0.0;
                if (Math.Abs(allocInAttention - act.Allocated) > 1e-9)
                {
                    throw new InvalidOperationException(
                        $"Inconsistent allocation for '{act.Id}': Attention={allocInAttention:F2}, Behavior={act.Allocated:F2}.");
                }
            }
        });

        var contracts = new LifeCorePublicContracts(
            hostPrincipal,
            applyCapacityEffectTx,
            submitStimulusTx,
            registerDynamicActivityTx,
            pauseActivityTx,
            resumeActivityTx);

        if (pluginInstallers is not null)
        {
            foreach (var install in pluginInstallers)
            {
                install(builder, contracts);
            }
        }

        var runtime = builder.Build();
        var hostClient = runtime.CreateClient(hostPrincipal);
        return new LifeCorePrototypeWorld(
            runtime,
            hostClient,
            healthKey,
            attentionKey,
            behaviorKey,
            perceptionKey,
            cognitionKey,
            contracts,
            externalInjuryTx,
            handleCognitiveResponseTx,
            advanceGenerationTx);
    }

    private static void ComputeFeasiblePlan(
        List<ActivityDefinition> definitions,
        AttentionState attention,
        BehaviorState behavior)
    {
        var entries = definitions.Select(d => new ActivityEntry(
            d.Id,
            d.Priority,
            d.Demand,
            d.MinViableAllocation,
            Allocated: 0.0,
            ActivityMode.Paused,
            Progress: 0.0,
            d.ProgressRatePerMinute,
            d.TargetProgress,
            d.CanPauseSafely)).ToList();

        var planned = AllocateCapacities(entries, attention.EffectiveCapacity);
        attention.Allocations = planned;
        foreach (var entry in entries)
        {
            var alloc = planned.TryGetValue(entry.Id, out var a) ? a : 0.0;
            behavior.Activities[entry.Id] = entry with
            {
                Allocated = alloc,
                Mode = DetermineMode(entry, alloc)
            };
        }
    }

    private static Dictionary<string, double> AllocateCapacities(
        IEnumerable<ActivityEntry> activities,
        double effectiveCapacity)
    {
        var remaining = Math.Max(0.0, effectiveCapacity);
        var allocations = new Dictionary<string, double>(StringComparer.Ordinal);

        // 按确定性优先级顺序分配可行硬容量，避免字典遍历顺序导致结果漂移。
        foreach (var act in activities.OrderBy(a => a.Priority).ThenBy(a => a.Id, StringComparer.Ordinal))
        {
            if (act.Mode == ActivityMode.Completed || act.IsExplicitlyPaused)
            {
                allocations[act.Id] = 0.0;
                continue;
            }

            if (remaining >= act.Demand)
            {
                allocations[act.Id] = act.Demand;
                remaining -= act.Demand;
            }
            else if (remaining >= act.MinViableAllocation && act.MinViableAllocation > 0.0)
            {
                allocations[act.Id] = remaining;
                remaining = 0.0;
            }
            else
            {
                allocations[act.Id] = 0.0;
            }
        }

        return allocations;
    }

    private static ActivityMode DetermineMode(ActivityEntry activity, double allocated)
    {
        if (activity.Mode == ActivityMode.Completed)
        {
            return ActivityMode.Completed;
        }

        if (allocated >= activity.Demand - 1e-9)
        {
            return ActivityMode.Active;
        }

        if (allocated > 0.0)
        {
            return ActivityMode.Degraded;
        }

        return activity.CanPauseSafely ? ActivityMode.Paused : ActivityMode.IncapableFallback;
    }
}
