// ============================================================================
// 模块分层：Sample - R31-L01（Case A）健康私有回调与动态 ICU 场景（Avls.LifeCorePrototype）
// 文件职责：构造包含 Health、Attention、Perception、Cognition、Work（未授权第三方）与
//           Emergency（已授权急救外部主体）的 R3.1 领域模型，验证私有回调隔离、主观知识门控、
//           无倒算边界提交、泄漏句柄防御与同根 Recover+RequestICU 回滚。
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
/// 表示 Case A 健康子系统的真实生理严重度等级（未确诊前不可通过只读查询或工具目录向主观认知泄露）。
/// </summary>
public enum CaseAHealthSeverity
{
    /// <summary>正常健康状态。</summary>
    Normal = 0,

    /// <summary>重病状态（触及重伤临界阈值）。</summary>
    Severe = 1
}

/// <summary>
/// 表示 Case A 健康子系统的权威不可变状态值对象。
/// </summary>
/// <param name="HealthValue">当前健康值（初始 60.0）。</param>
/// <param name="DecayRatePerMinute">每分钟健康衰减速率（初始 2.0/min）。</param>
/// <param name="SevereThreshold">触发私有重病回调的阈值（50.0）。</param>
/// <param name="RecoveryThreshold">在 ICU 治疗期间触发私有康复回调的阈值（80.0）。</param>
/// <param name="RecoveryRatePerMinute">治疗恢复期间每分钟健康回升速率。</param>
/// <param name="Severity">当前真实生理严重度。</param>
/// <param name="KnownSevere">主体主观是否已获知/确诊重病状态。</param>
/// <param name="MedicineActive">当前是否处于服药有效期内。</param>
/// <param name="MedicineExpiredCount">私有药效到期回调触发次数。</param>
/// <param name="HospitalVisits">已提交的就医记录次数。</param>
/// <param name="IcuRequestCount">已创建的 ICU 临床请求次数。</param>
/// <param name="IsInIcuTreatment">是否已进入 ICU 持续恢复治疗阶段。</param>
public readonly record struct CaseAHealthState(
    double HealthValue,
    double DecayRatePerMinute,
    double SevereThreshold,
    double RecoveryThreshold,
    double RecoveryRatePerMinute,
    CaseAHealthSeverity Severity,
    bool KnownSevere,
    bool MedicineActive,
    int MedicineExpiredCount,
    int HospitalVisits,
    int IcuRequestCount,
    bool IsInIcuTreatment);

/// <summary>
/// 表示 Case A 注意力子系统的容量与硬分配状态（仅允许 Health 通过定向授权接口修改容量影响）。
/// </summary>
/// <param name="BaseCapacity">基础执行控制容量（100.0）。</param>
/// <param name="HealthCapacityDelta">来自健康子系统的容量偏移量（重病时为 -60.0）。</param>
/// <param name="WorkMinRequired">工作活动维持运行所需的最低容量（50.0）。</param>
/// <param name="WorkAllocated">当前实际分配给工作活动的硬容量（恒小于或等于有效容量）。</param>
public readonly record struct CaseAAttentionState(
    double BaseCapacity,
    double HealthCapacityDelta,
    double WorkMinRequired,
    double WorkAllocated)
{
    /// <summary>计算当前有效执行控制容量（不低于 0）。</summary>
    public double EffectiveCapacity => Math.Max(0.0, BaseCapacity + HealthCapacityDelta);
}

/// <summary>
/// 表示 Case A 感知子系统记录的主观症状线索状态。
/// </summary>
/// <param name="DiscomfortSignalCount">已记录的不适症状信号次数。</param>
/// <param name="LastSummary">最近一次感知到的主观不适摘要（不含未确诊的内部病因）。</param>
public readonly record struct CaseAPerceptionState(
    int DiscomfortSignalCount,
    string LastSummary);

/// <summary>
/// 表示 Case A 工作子系统（同时充当未授权第三方）的状态值对象。
/// </summary>
/// <param name="Progress">累计工作进度（用于验证 09:05 重病边界绝不倒算过去进度）。</param>
/// <param name="RatePerMinute">全额分配下每分钟工作进度增量（1.0/min）。</param>
/// <param name="IsPaused">工作是否因容量不足已暂停。</param>
public readonly record struct CaseAWorkState(
    double Progress,
    double RatePerMinute,
    bool IsPaused);

/// <summary>
/// 表示只读查询 <c>health.get_known_conditions</c> 对外返回的主观已知健康摘要（绝不泄露未确诊隐藏病因）。
/// </summary>
/// <param name="KnownSevere">是否已确诊重病。</param>
/// <param name="PerceivedSummary">当前感知到的主观症状摘要。</param>
/// <param name="MedicineActive">当前是否处于服药有效期内。</param>
/// <param name="IcuRequestCount">已创建的 ICU 临床请求次数。</param>
/// <param name="HospitalVisits">已记录的就医次数。</param>
public readonly record struct CaseAKnownConditionsView(
    bool KnownSevere,
    string PerceivedSummary,
    bool MedicineActive,
    int IcuRequestCount,
    int HospitalVisits);

/// <summary>
/// 封装 R31-L01（Case A）健康私有回调与动态 ICU 场景的全部运行对象、受限客户端与反例句柄。
/// </summary>
public sealed class CaseAHealthScenario : IDisposable
{
    internal CaseAHealthScenario(
        KernelRuntime runtime,
        RuntimeClient healthClient,
        RuntimeClient cognitionClient,
        RuntimeClient emergencyClient,
        RuntimeClient workClient,
        StateKey<CaseAHealthState> healthKey,
        StateKey<CaseAAttentionState> attentionKey,
        StateKey<CaseAPerceptionState> perceptionKey,
        StateKey<CaseAWorkState> workKey,
        TransactionHandle<Unit, Unit> onSeriousIllnessPrivateTx,
        TransactionHandle<Unit, Unit> onRecoveredPrivateTx,
        TransactionHandle<Unit, Unit> onMedicineExpiredPrivateTx,
        TransactionHandle<double, Unit> applyCapacityEffectTx,
        TransactionHandle<Unit, Unit> workLeakedInvokeTx,
        TransactionHandle<Unit, Unit> workLeakedScheduleTx,
        TransactionHandle<Unit, Unit> workLeakedAttentionEffectTx,
        TransactionHandle<Unit, Unit> healthRecoverThenRequestIcuTx,
        ExportId goToHospitalExportId,
        ExportId takeMedicineExportId,
        ExportId requestIcuExportId,
        ExportId confirmDiagnosisExportId,
        ExportId applyCapacityEffectExportId,
        ExportId getKnownConditionsExportId)
    {
        Runtime = runtime;
        HealthClient = healthClient;
        CognitionClient = cognitionClient;
        EmergencyClient = emergencyClient;
        WorkClient = workClient;
        HealthKey = healthKey;
        AttentionKey = attentionKey;
        PerceptionKey = perceptionKey;
        WorkKey = workKey;
        OnSeriousIllnessPrivateTx = onSeriousIllnessPrivateTx;
        OnRecoveredPrivateTx = onRecoveredPrivateTx;
        OnMedicineExpiredPrivateTx = onMedicineExpiredPrivateTx;
        ApplyCapacityEffectTx = applyCapacityEffectTx;
        WorkLeakedInvokeTx = workLeakedInvokeTx;
        WorkLeakedScheduleTx = workLeakedScheduleTx;
        WorkLeakedAttentionEffectTx = workLeakedAttentionEffectTx;
        HealthRecoverThenRequestIcuTx = healthRecoverThenRequestIcuTx;
        GoToHospitalExportId = goToHospitalExportId;
        TakeMedicineExportId = takeMedicineExportId;
        RequestIcuExportId = requestIcuExportId;
        ConfirmDiagnosisExportId = confirmDiagnosisExportId;
        ApplyCapacityEffectExportId = applyCapacityEffectExportId;
        GetKnownConditionsExportId = getKnownConditionsExportId;
    }

    /// <summary>获取内核运行实例。</summary>
    public KernelRuntime Runtime { get; }

    /// <summary>获取 Health 所有者绑定客户端。</summary>
    public RuntimeClient HealthClient { get; }

    /// <summary>获取 Cognition 所有者绑定客户端。</summary>
    public RuntimeClient CognitionClient { get; }

    /// <summary>获取已授权 Emergency 外部主体客户端。</summary>
    public RuntimeClient EmergencyClient { get; }

    /// <summary>获取未授权第三方 Work 所有者绑定客户端。</summary>
    public RuntimeClient WorkClient { get; }

    /// <summary>获取健康权威状态键。</summary>
    public StateKey<CaseAHealthState> HealthKey { get; }

    /// <summary>获取注意力权威状态键。</summary>
    public StateKey<CaseAAttentionState> AttentionKey { get; }

    /// <summary>获取感知权威状态键。</summary>
    public StateKey<CaseAPerceptionState> PerceptionKey { get; }

    /// <summary>获取工作权威状态键。</summary>
    public StateKey<CaseAWorkState> WorkKey { get; }

    /// <summary>获取私有重病触发回调句柄（永不导出）。</summary>
    public TransactionHandle<Unit, Unit> OnSeriousIllnessPrivateTx { get; }

    /// <summary>获取私有康复回调句柄（永不导出）。</summary>
    public TransactionHandle<Unit, Unit> OnRecoveredPrivateTx { get; }

    /// <summary>获取私有药效到期调度回调句柄（永不导出）。</summary>
    public TransactionHandle<Unit, Unit> OnMedicineExpiredPrivateTx { get; }

    /// <summary>获取仅授予 Health 的容量影响事务句柄。</summary>
    public TransactionHandle<double, Unit> ApplyCapacityEffectTx { get; }

    /// <summary>获取反例测试句柄：Work 试图通过泄漏句柄同步 Invoke 私有 OnSeriousIllness。</summary>
    public TransactionHandle<Unit, Unit> WorkLeakedInvokeTx { get; }

    /// <summary>获取反例测试句柄：Work 试图通过泄漏句柄 Schedule 私有 OnMedicineExpired。</summary>
    public TransactionHandle<Unit, Unit> WorkLeakedScheduleTx { get; }

    /// <summary>获取反例测试句柄：Work 试图通过泄漏句柄越权 Invoke 仅授予 Health 的容量影响接口。</summary>
    public TransactionHandle<Unit, Unit> WorkLeakedAttentionEffectTx { get; }

    /// <summary>获取反例测试句柄：同根事务先执行 OnRecovered 再调用 health.request_icu，验证 Current 拒绝与整根回滚。</summary>
    public TransactionHandle<Unit, Unit> HealthRecoverThenRequestIcuTx { get; }

    /// <summary>获取 <c>health.go_to_hospital</c> 稳定公共导出标识。</summary>
    public ExportId GoToHospitalExportId { get; }

    /// <summary>获取 <c>health.take_medicine</c> 稳定公共导出标识。</summary>
    public ExportId TakeMedicineExportId { get; }

    /// <summary>获取 <c>health.request_icu</c> 稳定公共导出标识。</summary>
    public ExportId RequestIcuExportId { get; }

    /// <summary>获取 <c>health.confirm_diagnosis</c> 稳定公共导出标识。</summary>
    public ExportId ConfirmDiagnosisExportId { get; }

    /// <summary>获取 <c>attention.apply_capacity_effect</c> 稳定公共导出标识。</summary>
    public ExportId ApplyCapacityEffectExportId { get; }

    /// <summary>获取 <c>health.get_known_conditions</c> 稳定公共查询导出标识。</summary>
    public ExportId GetKnownConditionsExportId { get; }

    /// <summary>释放底层内核运行实例。</summary>
    public void Dispose() => Runtime.Dispose();
}

/// <summary>
/// 构造 R31-L01（Case A）场景的静态装配工厂。
/// </summary>
public static class CaseAHealthScenarioFactory
{
    private static readonly IStructuredCodec<bool> BoolValueCodec = new DelegateStructuredCodec<bool>(
        element =>
        {
            if (element.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty("value", out var prop) ||
                prop.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return (false, false, "Expected boolean field 'value'.");
            }

            return (true, prop.GetBoolean(), string.Empty);
        },
        value => StructuredPayload.FromJson($"{{\"value\":{(value ? "true" : "false")}}}"));

    private static readonly IStructuredCodec<CaseAKnownConditionsView> KnownConditionsCodec =
        R31StructuredCodecs.CreateStructJsonCodec<CaseAKnownConditionsView>();

    /// <summary>
    /// 装配并构建 R31-L01（Case A）健康私有回调与动态 ICU 运行实例。
    /// </summary>
    /// <param name="initialInstant">初始逻辑时刻（默认为 09:00）。</param>
    /// <param name="enableRogueWorkPredictor">
    /// 若为 <see langword="true"/>，为未授权第三方 <c>Work</c> 注册一个试图预测私有 <c>OnSeriousIllness</c> 的恶意预测器，
    /// 专门用于验证泄漏句柄跨所有者预测拦截与故障停机。
    /// </param>
    /// <returns>构建完成的 <see cref="CaseAHealthScenario"/>。</returns>
    public static CaseAHealthScenario Create(
        LogicalInstant? initialInstant = null,
        bool enableRogueWorkPredictor = false)
    {
        var startInstant = initialInstant ?? new LogicalInstant(TimeSpan.FromHours(9).Ticks);
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("r31.case_a.health"),
            InitialInstant = startInstant
        });

        // 1. 注册全部领域所有者与已授权外部急救主体。
        var healthOwner = builder.RegisterOwner(new NamespaceId("case_a"), new SymbolName("health"));
        var attentionOwner = builder.RegisterOwner(new NamespaceId("case_a"), new SymbolName("attention"));
        var perceptionOwner = builder.RegisterOwner(new NamespaceId("case_a"), new SymbolName("perception"));
        var cognitionOwner = builder.RegisterOwner(new NamespaceId("case_a"), new SymbolName("cognition"));
        var workOwner = builder.RegisterOwner(new NamespaceId("case_a"), new SymbolName("work"));
        var emergencyPrincipal = builder.RegisterExternalPrincipal(new NamespaceId("case_a.ext"), new SymbolName("emergency"));

        var healthKey = builder.RegisterState(
            healthOwner,
            new SymbolName("state"),
            new CaseAHealthState(
                HealthValue: 60.0,
                DecayRatePerMinute: 2.0,
                SevereThreshold: 50.0,
                RecoveryThreshold: 80.0,
                RecoveryRatePerMinute: 0.0,
                Severity: CaseAHealthSeverity.Normal,
                KnownSevere: false,
                MedicineActive: false,
                MedicineExpiredCount: 0,
                HospitalVisits: 0,
                IcuRequestCount: 0,
                IsInIcuTreatment: false));

        var attentionKey = builder.RegisterState(
            attentionOwner,
            new SymbolName("state"),
            new CaseAAttentionState(
                BaseCapacity: 100.0,
                HealthCapacityDelta: 0.0,
                WorkMinRequired: 50.0,
                WorkAllocated: 70.0));

        var perceptionKey = builder.RegisterState(
            perceptionOwner,
            new SymbolName("state"),
            new CaseAPerceptionState(
                DiscomfortSignalCount: 0,
                LastSummary: "none"));

        var workKey = builder.RegisterState(
            workOwner,
            new SymbolName("state"),
            new CaseAWorkState(
                Progress: 0.0,
                RatePerMinute: 1.0,
                IsPaused: false));

        // 2. 注册内部定向协作接口：Work 暂停同步（仅授予 Attention）、Perception 症状记录（仅授予 Health）、
        //    Attention 容量影响（仅授予 Health，永不授予 Cognition/LLM/Work）。
        var setWorkPausedTx = builder.RegisterTransaction<bool>(
            workOwner,
            new NamespaceId("case_a.work"),
            new SymbolName("set-paused"),
            (ctx, paused) =>
            {
                var work = ctx.Read(workKey);
                ctx.Write(workKey, work with { IsPaused = paused });
            },
            TransactionPermissions.InternalInvokable);

        var setWorkPausedExport = builder.ExportTransaction(
            setWorkPausedTx,
            new ExportRegistrationOptions
            {
                PublicName = "work.internal.set_paused",
                Description = "由注意力子系统在硬容量不足时同步置位工作暂停标记。",
                InputSchema = StructuredSchema.Object(
                    [new StructuredPropertySchema("value", StructuredSchema.Boolean(), Required: true)]),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            BoolValueCodec,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(setWorkPausedExport, attentionOwner, CapabilityAccessModes.Invoke);

        var applyCapacityEffectTx = builder.RegisterTransaction<double>(
            attentionOwner,
            new NamespaceId("case_a.attention"),
            new SymbolName("apply-capacity-effect"),
            (ctx, healthDelta) =>
            {
                var att = ctx.Read(attentionKey);
                var nextEffective = Math.Max(0.0, att.BaseCapacity + healthDelta);
                var shouldPauseWork = nextEffective < att.WorkMinRequired;
                var nextWorkAlloc = shouldPauseWork ? 0.0 : att.WorkAllocated;

                ctx.Write(attentionKey, att with
                {
                    HealthCapacityDelta = healthDelta,
                    WorkAllocated = nextWorkAlloc
                });

                if (shouldPauseWork)
                {
                    ctx.Invoke(setWorkPausedTx, true);
                }
            },
            TransactionPermissions.InternalInvokable);

        var applyCapacityEffectExport = builder.ExportTransaction(
            applyCapacityEffectTx,
            new ExportRegistrationOptions
            {
                PublicName = "attention.apply_capacity_effect",
                Description = "应用来自健康子系统的执行容量偏移并同步维护硬分配合法性（仅授予 Health）。",
                InputSchema = R31StructuredCodecs.SingleNumberSchema,
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            R31StructuredCodecs.SingleNumberCodec,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(applyCapacityEffectExport, healthOwner, CapabilityAccessModes.Invoke);

        var recordSymptomTx = builder.RegisterTransaction<string>(
            perceptionOwner,
            new NamespaceId("case_a.perception"),
            new SymbolName("record-symptom"),
            (ctx, summary) =>
            {
                var per = ctx.Read(perceptionKey);
                ctx.Write(perceptionKey, per with
                {
                    DiscomfortSignalCount = per.DiscomfortSignalCount + 1,
                    LastSummary = summary
                });
            },
            TransactionPermissions.InternalInvokable);

        var recordSymptomExport = builder.ExportTransaction(
            recordSymptomTx,
            new ExportRegistrationOptions
            {
                PublicName = "perception.internal.record_symptom",
                Description = "由健康子系统向感知提交主观不适线索（不泄露未确诊严重度）。",
                InputSchema = R31StructuredCodecs.SingleStringSchema,
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            R31StructuredCodecs.SingleStringCodec,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(recordSymptomExport, healthOwner, CapabilityAccessModes.Invoke);

        // 3. 注册 Health 三条私有内部回调：OnSeriousIllness、OnRecovered、OnMedicineExpired（永不导出！）。
        var onSeriousIllnessTx = builder.RegisterTransaction<Unit>(
            healthOwner,
            new NamespaceId("case_a.health.private"),
            new SymbolName("on-serious-illness"),
            (ctx, _) =>
            {
                var h = ctx.Read(healthKey);
                if (h.Severity == CaseAHealthSeverity.Severe)
                {
                    return;
                }

                // 09:05 重病发生时生理状态变为 Severe，但主体尚未临床确诊（KnownSevere 保持 false）。
                ctx.Write(healthKey, h with
                {
                    DecayRatePerMinute = 0.0,
                    Severity = CaseAHealthSeverity.Severe,
                    KnownSevere = false
                });

                ctx.Invoke(applyCapacityEffectTx, -60.0);
                ctx.Invoke(recordSymptomTx, "severe-fatigue-unexplained");
            },
            TransactionPermissions.Predictable | TransactionPermissions.InternalInvokable);

        var onRecoveredTx = builder.RegisterTransaction<Unit>(
            healthOwner,
            new NamespaceId("case_a.health.private"),
            new SymbolName("on-recovered"),
            (ctx, _) =>
            {
                var h = ctx.Read(healthKey);
                if (h.Severity != CaseAHealthSeverity.Severe)
                {
                    return;
                }

                ctx.Write(healthKey, h with
                {
                    Severity = CaseAHealthSeverity.Normal,
                    KnownSevere = false,
                    IsInIcuTreatment = false,
                    RecoveryRatePerMinute = 0.0
                });

                // 康复后仅移除健康容量影响，绝不自动恢复已暂停工作。
                ctx.Invoke(applyCapacityEffectTx, 0.0);
            },
            TransactionPermissions.Predictable | TransactionPermissions.InternalInvokable);

        var onMedicineExpiredTx = builder.RegisterTransaction<Unit>(
            healthOwner,
            new NamespaceId("case_a.health.private"),
            new SymbolName("on-medicine-expired"),
            (ctx, _) =>
            {
                var h = ctx.Read(healthKey);
                ctx.Write(healthKey, h with
                {
                    MedicineActive = false,
                    MedicineExpiredCount = h.MedicineExpiredCount + 1
                });
            },
            TransactionPermissions.Schedulable);

        // 4. 注册并显式导出 Health 公共命令与只读查询。
        var (_, goToHospitalExportId) = builder.RegisterTool<Unit, Unit>(
            healthOwner,
            new NamespaceId("case_a.health.public"),
            new SymbolName("go-to-hospital"),
            (ctx, _) =>
            {
                var h = ctx.Read(healthKey);
                if (!h.KnownSevere || h.Severity != CaseAHealthSeverity.Severe)
                {
                    ctx.Reject("NOT_KNOWN_SEVERE", "Hospitalization requires confirmed severe illness.");
                }

                ctx.Write(healthKey, h with { HospitalVisits = h.HospitalVisits + 1 });
                return Unit.Value;
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "health.go_to_hospital",
                Description = "在已确认重病后发起就医行动。",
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

        var (_, takeMedicineExportId) = builder.RegisterTool<Unit, Unit>(
            healthOwner,
            new NamespaceId("case_a.health.public"),
            new SymbolName("take-medicine"),
            (ctx, _) =>
            {
                var h = ctx.Read(healthKey);
                ctx.Write(healthKey, h with { MedicineActive = true });
                ctx.Schedule(onMedicineExpiredTx, Unit.Value, ctx.Now + TimeSpan.FromMinutes(15));
                return Unit.Value;
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.Schedulable | TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "health.take_medicine",
                Description = "服用常规药物并在 15 分钟后由内部私有调度自动结算药效到期。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance,
            RejectionPolicy.Consumable);

        var (_, requestIcuExportId) = builder.RegisterTool<Unit, Unit>(
            healthOwner,
            new NamespaceId("case_a.health.public"),
            new SymbolName("request-icu"),
            (ctx, _) =>
            {
                var h = ctx.Read(healthKey);
                if (h.Severity != CaseAHealthSeverity.Severe)
                {
                    ctx.Reject("NOT_SEVERE", "ICU request is only valid while severe illness is active.");
                }

                // 创建临床 ICU 请求并启动恢复速率模型，绝不瞬间将健康置为痊愈！
                ctx.Write(healthKey, h with
                {
                    IcuRequestCount = h.IcuRequestCount + 1,
                    IsInIcuTreatment = true,
                    RecoveryRatePerMinute = 5.0
                });
                return Unit.Value;
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "health.request_icu",
                Description = "在处于重病且调用方为急救主体或主体已确诊重病时创建 ICU 临床请求。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                // 主观认知无法通过目录探测未知重病；仅当 Severe 且 (Caller==Emergency || KnownSevere) 时开放。
                Availability = (state, availCtx) =>
                {
                    var h = state.Read(healthKey);
                    if (h.Severity != CaseAHealthSeverity.Severe)
                    {
                        return false;
                    }

                    var isEmergency = availCtx.Caller.Kind == CallerPrincipalKind.External &&
                                      availCtx.Caller.ExternalPrincipal.Equals(emergencyPrincipal);
                    return isEmergency || h.KnownSevere;
                }
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance,
            RejectionPolicy.Consumable);

        var (_, confirmDiagnosisExportId) = builder.RegisterTool<Unit, Unit>(
            healthOwner,
            new NamespaceId("case_a.health.public"),
            new SymbolName("confirm-diagnosis"),
            (ctx, _) =>
            {
                var h = ctx.Read(healthKey);
                if (h.Severity != CaseAHealthSeverity.Severe)
                {
                    ctx.Reject("NO_SEVERE_ILLNESS", "Cannot confirm severe diagnosis when severity is normal.");
                }

                ctx.Write(healthKey, h with { KnownSevere = true });
                return Unit.Value;
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "health.confirm_diagnosis",
                Description = "由急救主体或临床诊断确认当前重病状态为已知（KnownSevere=true）。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                Availability = (state, _) =>
                {
                    var h = state.Read(healthKey);
                    return h.Severity == CaseAHealthSeverity.Severe && !h.KnownSevere;
                }
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance,
            RejectionPolicy.Consumable);

        var (_, getKnownConditionsExportId) = builder.RegisterQueryTool<Unit, CaseAKnownConditionsView>(
            healthOwner,
            new NamespaceId("case_a.health.public"),
            new SymbolName("get-known-conditions"),
            (ctx, _) =>
            {
                var h = ctx.Read(healthKey);
                var per = ctx.Read(perceptionKey);
                return new CaseAKnownConditionsView(
                    KnownSevere: h.KnownSevere,
                    PerceivedSummary: per.LastSummary,
                    MedicineActive: h.MedicineActive,
                    IcuRequestCount: h.IcuRequestCount,
                    HospitalVisits: h.HospitalVisits);
            },
            new ExportRegistrationOptions
            {
                PublicName = "health.get_known_conditions",
                Description = "只读返回主体已知健康状态与主观不适摘要，绝不泄露未确诊隐藏病因。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            KnownConditionsCodec);

        // 精确授权：Cognition 仅获授公共医疗命令与已知查询；Emergency 获授急救命令与查询；Work 零授权。
        builder.GrantAccess(goToHospitalExportId, cognitionOwner, CapabilityAccessModes.Invoke | CapabilityAccessModes.Execute);
        builder.GrantAccess(takeMedicineExportId, cognitionOwner, CapabilityAccessModes.Invoke | CapabilityAccessModes.Schedule | CapabilityAccessModes.Execute);
        builder.GrantAccess(requestIcuExportId, cognitionOwner, CapabilityAccessModes.Invoke | CapabilityAccessModes.Execute);
        builder.GrantAccess(getKnownConditionsExportId, cognitionOwner, CapabilityAccessModes.Query);

        builder.GrantAccess(goToHospitalExportId, emergencyPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(takeMedicineExportId, emergencyPrincipal, CapabilityAccessModes.Execute | CapabilityAccessModes.Schedule);
        builder.GrantAccess(requestIcuExportId, emergencyPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(confirmDiagnosisExportId, emergencyPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(getKnownConditionsExportId, emergencyPrincipal, CapabilityAccessModes.Query);

        // 5. 注册反例验证事务（模拟未授权第三方 Work 持有泄漏句柄尝试 Invoke / Schedule，及同根 Recover+RequestICU）。
        var workLeakedInvokeTx = builder.RegisterTransaction<Unit>(
            workOwner,
            new NamespaceId("case_a.work.rogue"),
            new SymbolName("attempt-leaked-invoke"),
            (ctx, _) =>
            {
                try
                {
                    ctx.Invoke(onSeriousIllnessTx, Unit.Value);
                }
                catch (UnauthorizedAccessException)
                {
                    // 故意吞掉越权异常，验证内核已投毒会话并在 FinalizeRoot 强制回滚与故障停机。
                }
            },
            TransactionPermissions.ExternalExecutable);

        var workLeakedScheduleTx = builder.RegisterTransaction<Unit>(
            workOwner,
            new NamespaceId("case_a.work.rogue"),
            new SymbolName("attempt-leaked-schedule"),
            (ctx, _) =>
            {
                try
                {
                    ctx.Schedule(onMedicineExpiredTx, Unit.Value, ctx.Now + TimeSpan.FromMinutes(1));
                }
                catch (UnauthorizedAccessException)
                {
                    // 故意吞掉越权异常，验证内核已投毒会话。
                }
            },
            TransactionPermissions.ExternalExecutable);

        var workLeakedAttentionEffectTx = builder.RegisterTransaction<Unit>(
            workOwner,
            new NamespaceId("case_a.work.rogue"),
            new SymbolName("attempt-leaked-attention"),
            (ctx, _) =>
            {
                try
                {
                    ctx.Invoke(applyCapacityEffectTx, -50.0);
                }
                catch (UnauthorizedAccessException)
                {
                    // 故意吞掉越权异常，验证内核已投毒会话。
                }
            },
            TransactionPermissions.ExternalExecutable);

        var healthRecoverThenRequestIcuTx = builder.RegisterTransaction<Unit>(
            healthOwner,
            new NamespaceId("case_a.health.test"),
            new SymbolName("recover-then-request-icu"),
            (ctx, _) =>
            {
                // 第 1 步：在同一顶层草稿内执行私有康复（Current 变为 Normal 且移除容量影响）。
                ctx.Invoke(onRecoveredTx, Unit.Value);

                // 第 2 步：立即经公共导出路径调用 health.request_icu；必须在 Current 上评估可用性并拒绝，同时整根回滚第 1 步！
                ctx.InvokeExport(requestIcuExportId, StructuredPayload.EmptyObject);
            },
            TransactionPermissions.ExternalExecutable,
            RejectionPolicy.Consumable);

        // 6. 注册正区间演化：全部严格基于 Before 积分，确保 09:05 重病绝不倒算 09:00->09:05 工作进度。
        builder.RegisterEvolution(healthOwner, (ctx, interval) =>
        {
            var before = ctx.ReadBefore(healthKey);
            var minutes = interval.Duration.TotalMinutes;
            if (before.IsInIcuTreatment && before.RecoveryRatePerMinute > 0.0)
            {
                var nextHealth = Math.Min(100.0, before.HealthValue + before.RecoveryRatePerMinute * minutes);
                ctx.Write(healthKey, before with { HealthValue = nextHealth });
            }
            else if (before.DecayRatePerMinute > 0.0)
            {
                var nextHealth = Math.Max(0.0, before.HealthValue - before.DecayRatePerMinute * minutes);
                ctx.Write(healthKey, before with { HealthValue = nextHealth });
            }
        });

        builder.RegisterEvolution(workOwner, (ctx, interval) =>
        {
            var beforeWork = ctx.ReadBefore(workKey);
            var beforeAtt = ctx.ReadBefore(attentionKey);
            if (!beforeWork.IsPaused && beforeAtt.WorkAllocated >= beforeAtt.WorkMinRequired)
            {
                var nextProgress = beforeWork.Progress + beforeWork.RatePerMinute * interval.Duration.TotalMinutes;
                ctx.Write(workKey, beforeWork with { Progress = nextProgress });
            }
        });

        // 7. 注册 Health 纯预测器（重病跌破阈值 & ICU 恢复到达阈值）以及可选的 Work 恶意越权预测器。
        builder.RegisterPrediction(healthOwner, (state, now, horizon) =>
        {
            var h = state.Read(healthKey);
            if (h.Severity == CaseAHealthSeverity.Normal && h.DecayRatePerMinute > 0.0)
            {
                var remaining = h.HealthValue - h.SevereThreshold;
                if (remaining <= 0.0)
                {
                    var next = now + TimeSpan.FromTicks(1);
                    return next <= horizon ? [PredictionCandidate.Create(next, onSeriousIllnessTx, Unit.Value)] : [];
                }

                var minutes = remaining / h.DecayRatePerMinute;
                var ticks = Math.Max(1L, (long)Math.Ceiling(minutes * TimeSpan.TicksPerMinute));
                var eta = now + TimeSpan.FromTicks(ticks);
                return eta > now && eta <= horizon
                    ? [PredictionCandidate.Create(eta, onSeriousIllnessTx, Unit.Value)]
                    : [];
            }

            if (h.Severity == CaseAHealthSeverity.Severe && h.IsInIcuTreatment && h.RecoveryRatePerMinute > 0.0)
            {
                var remaining = h.RecoveryThreshold - h.HealthValue;
                if (remaining <= 0.0)
                {
                    var next = now + TimeSpan.FromTicks(1);
                    return next <= horizon ? [PredictionCandidate.Create(next, onRecoveredTx, Unit.Value)] : [];
                }

                var minutes = remaining / h.RecoveryRatePerMinute;
                var ticks = Math.Max(1L, (long)Math.Ceiling(minutes * TimeSpan.TicksPerMinute));
                var eta = now + TimeSpan.FromTicks(ticks);
                return eta > now && eta <= horizon
                    ? [PredictionCandidate.Create(eta, onRecoveredTx, Unit.Value)]
                    : [];
            }

            return [];
        });

        if (enableRogueWorkPredictor)
        {
            builder.RegisterPrediction(workOwner, (_, now, horizon) =>
            {
                var eta = now + TimeSpan.FromMinutes(1);
                return eta <= horizon
                    ? [PredictionCandidate.Create(eta, onSeriousIllnessTx, Unit.Value)]
                    : [];
            });
        }

        // 8. 注册纯最终约束：硬分配绝不能超越当前有效执行容量。
        builder.RegisterConstraint("case-a-hard-allocation-invariant", view =>
        {
            var att = view.Current.Read(attentionKey);
            if (att.WorkAllocated < 0.0 || att.WorkAllocated > att.EffectiveCapacity + 1e-9)
            {
                throw new InvalidOperationException(
                    $"Illegal Case A allocation: WorkAllocated={att.WorkAllocated:F2} > EffectiveCapacity={att.EffectiveCapacity:F2}.");
            }
        });

        var runtime = builder.Build();
        return new CaseAHealthScenario(
            runtime,
            runtime.CreateClient(healthOwner),
            runtime.CreateClient(cognitionOwner),
            runtime.CreateClient(emergencyPrincipal),
            runtime.CreateClient(workOwner),
            healthKey,
            attentionKey,
            perceptionKey,
            workKey,
            onSeriousIllnessTx,
            onRecoveredTx,
            onMedicineExpiredTx,
            applyCapacityEffectTx,
            workLeakedInvokeTx,
            workLeakedScheduleTx,
            workLeakedAttentionEffectTx,
            healthRecoverThenRequestIcuTx,
            goToHospitalExportId,
            takeMedicineExportId,
            requestIcuExportId,
            confirmDiagnosisExportId,
            applyCapacityEffectExport,
            getKnownConditionsExportId);
    }
}
