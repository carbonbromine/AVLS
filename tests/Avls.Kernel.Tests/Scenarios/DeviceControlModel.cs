// ============================================================================
// 模块分层：Test - Layer 1 参考场景模型（Avls.Kernel.Tests.Scenarios）
// 文件职责：提供严格基于公开 L0/L1 API 装配的非人生“设备控制（Device Control）”参考应用夹具，
//           支撑 §9.1 自主轨迹、F11 分段等价、F12 确定性重放、§9.2/SP05 迟到外部结果、
//           §9.3/F14 磨损扩展证明及 §10.1 长时稳定性测试；不访问任何内核 internal 成员。
// ============================================================================

using System.Globalization;
using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.Scheduling;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Tests.Scenarios;

/// <summary>
/// 表示参考设备控制场景中的离散运行模式。
/// </summary>
public enum DeviceMode
{
    /// <summary>空闲模式：无温度与产出变化，所需配额为 0。</summary>
    Idle = 0,

    /// <summary>冷却模式：温度每分钟下降 2，无产出变化，所需配额为 20。</summary>
    Cooling = 1,

    /// <summary>加工模式：温度每分钟上升 2，产出每分钟增加 3，所需配额为 80。</summary>
    Processing = 2,
}

/// <summary>
/// 表示设备模式切换时发布的不可变领域事实载荷。
/// </summary>
/// <param name="Instant">模式切换生效的逻辑时刻。</param>
/// <param name="From">切换前的设备运行模式。</param>
/// <param name="To">切换后的设备运行模式。</param>
/// <param name="Reason">切换触发原因的稳定机器可读标识。</param>
public readonly record struct ModeChangedPayload(
    LogicalInstant Instant,
    DeviceMode From,
    DeviceMode To,
    string Reason);

/// <summary>
/// 表示恢复评估第一试探候选内暂存的候选事实载荷；候选被拒绝时不得出现在已提交记录中。
/// </summary>
/// <param name="Instant">尝试恢复加工时的逻辑时刻。</param>
/// <param name="RequestedAllocation">候选尝试申请的资源配额。</param>
public readonly record struct ResumeAttemptPayload(
    LogicalInstant Instant,
    int RequestedAllocation);

/// <summary>
/// 表示恢复评估第一试探候选内暂存的临时占位定时器载荷，用于验证 R01 防 ABA 取消语义。
/// </summary>
/// <param name="ScheduledAt">暂存该占位定时器时的逻辑时刻。</param>
public readonly record struct ProvisionalTimerPayload(LogicalInstant ScheduledAt);

/// <summary>
/// 表示通过同步参与者操作请求设备切换模式的隔离参数。
/// </summary>
/// <param name="TargetMode">期望切换到的目标运行模式。</param>
/// <param name="Reason">触发本次模式调整的原因标识。</param>
public readonly record struct ModeTransitionRequest(DeviceMode TargetMode, string Reason);

/// <summary>
/// 表示向维护参与者发起外部诊断请求的命令载荷（用于 §9.2 / SP05）。
/// </summary>
/// <param name="RequestId">诊断请求的稳定业务标识。</param>
public readonly record struct DiagnosticIssuePayload(string RequestId);

/// <summary>
/// 表示外部异步诊断完成后回传的迟到结果命令载荷（用于 §9.2 / SP05）。
/// </summary>
/// <param name="RequestId">关联的诊断请求标识。</param>
/// <param name="Generation">发起请求时的期望代际编号。</param>
/// <param name="Summary">诊断结论摘要文本。</param>
public readonly record struct DiagnosticResultPayload(string RequestId, int Generation, string Summary);

/// <summary>
/// 表示磨损扩展模块触发或完成维护时记录的领域事实载荷（用于 §9.3 / F14）。
/// </summary>
/// <param name="Instant">维护事件发生的逻辑时刻。</param>
/// <param name="WearUnits">事件发生时刻的累计磨损单位。</param>
/// <param name="Kind">事件类别（如 <c>"triggered"</c> 或 <c>"completed"</c>）。</param>
public readonly record struct MaintenanceEventPayload(
    LogicalInstant Instant,
    int WearUnits,
    string Kind);

/// <summary>
/// 用于在真实事务帧内验证设备参与者调用 <see cref="TransactionContext.CancelWork"/> 结果的探针命令载荷。
/// </summary>
/// <param name="TargetWorkId">待尝试取消的工作身份句柄。</param>
public readonly record struct CancelWorkProbePayload(WorkId TargetWorkId);

/// <summary>
/// 记录设备取消探针命令实际返回的布尔结果事实载荷。
/// </summary>
/// <param name="TargetWorkId">被尝试取消的工作身份句柄。</param>
/// <param name="Cancelled"><see cref="TransactionContext.CancelWork"/> 的返回值。</param>
public readonly record struct CancelWorkProbeResult(WorkId TargetWorkId, bool Cancelled);

/// <summary>
/// 表示由 <see cref="JsonValueCodec{T}"/> 隔离存储的可变嵌套诊断请求聚合状态（用于 §9.2 / SP05）。
/// </summary>
public sealed class DiagnosticRequestState
{
    /// <summary>获取或设置当前追踪的诊断请求标识；尚未发起时为 <see langword="null"/>。</summary>
    public string? RequestId { get; set; }

    /// <summary>获取或设置单调递增的诊断请求代际编号。</summary>
    public int Generation { get; set; }

    /// <summary>获取或设置一个值，指示当前请求是否仍在等待外部结果回传。</summary>
    public bool IsPending { get; set; }

    /// <summary>获取或设置一个值，指示当前请求是否已终态结算。</summary>
    public bool IsSettled { get; set; }

    /// <summary>获取或设置最近一次被接受的诊断结果摘要。</summary>
    public string? LastSummary { get; set; }

    /// <summary>获取或设置可变审计备注列表，用于验证 Codec 路径的深度引用隔离。</summary>
    public List<string> Notes { get; set; } = [];
}

/// <summary>
/// 表示设备控制参考应用在某一已提交快照上的只读状态摘要。
/// </summary>
/// <param name="Instant">快照对应的逻辑时刻。</param>
/// <param name="Revision">快照对应的权威提交版本号。</param>
/// <param name="Temperature">当前温度值（整数）。</param>
/// <param name="Output">当前累计产出值（整数）。</param>
/// <param name="Mode">当前设备运行模式。</param>
/// <param name="Allocation">当前已分配资源配额。</param>
/// <param name="Capacity">当前可用资源上限容量。</param>
/// <param name="WearUnits">若启用了磨损扩展则返回累计磨损单位，否则为 <see langword="null"/>。</param>
public readonly record struct DeviceStateSummary(
    LogicalInstant Instant,
    Revision Revision,
    int Temperature,
    int Output,
    DeviceMode Mode,
    int Allocation,
    int Capacity,
    int? WearUnits);

/// <summary>
/// 可复用的非人生设备控制（Device Control）参考应用装配夹具。
/// </summary>
/// <remarks>
/// 严格通过公开 Layer 0 / Layer 1 契约完成装配，包含四个独立状态所有者（<c>thermal</c>、<c>device</c>、
/// <c>supply</c>、<c>maintenance</c>）及可选的第五个磨损扩展所有者（<c>wear</c>）。
/// 所有领域计算仅依赖整数分钟与确定性基线快照，不依赖任何系统墙钟、随机数或当前线程文化。
/// </remarks>
public sealed class DeviceControlModel : IDisposable
{
    /// <summary>加工模式所需配额。</summary>
    public const int ProcessingAllocation = 80;

    /// <summary>冷却模式所需配额。</summary>
    public const int CoolingAllocation = 20;

    /// <summary>空闲模式所需配额。</summary>
    public const int IdleAllocation = 0;

    /// <summary>过热保护触发温度阈值。</summary>
    public const int OverheatThreshold = 40;

    /// <summary>磨损扩展触发自主维护的累计加工磨损阈值（单位：加工分钟）。</summary>
    public const int WearMaintenanceThreshold = 12;

    private readonly List<WorkId> _rejectedProvisionalTimers = [];
    private int _provisionalTimerExecutions;
    private WorkId? _lastScheduledDeviceTimerId;

    private DeviceControlModel(
        KernelRuntime runtime,
        bool hasWearExtension,
        ParticipantId thermalParticipant,
        ParticipantId deviceParticipant,
        ParticipantId supplyParticipant,
        ParticipantId maintenanceParticipant,
        ParticipantId? wearParticipant,
        OwnerId thermalOwner,
        OwnerId deviceOwner,
        OwnerId supplyOwner,
        OwnerId maintenanceOwner,
        OwnerId? wearOwner,
        StateKey<int> temperatureKey,
        StateKey<DeviceMode> modeKey,
        StateKey<int> outputKey,
        StateKey<int> capacityKey,
        StateKey<int> allocationKey,
        StateKey<DiagnosticRequestState> diagnosticStateKey,
        StateKey<int>? wearUnitsKey,
        BoundarySourceId overheatSource,
        BoundarySourceId? wearLimitSource,
        CommandKey<int> setCapacityCommand,
        CommandKey<Unit> evaluateResumeCommand,
        CommandKey<ProvisionalTimerPayload> provisionalTimerCommand,
        CommandKey<CancelWorkProbePayload> probeCancelWorkCommand,
        CommandKey<LogicalInstant> scheduleDeviceTimerCommand,
        CommandKey<DiagnosticIssuePayload> issueDiagnosticCommand,
        CommandKey<DiagnosticResultPayload> submitDiagnosticResultCommand,
        CommandKey<Unit>? completeMaintenanceCommand,
        ParticipantOperation<int, int> setAllocationOperation,
        ParticipantOperation<ModeTransitionRequest, DeviceMode> transitionModeOperation,
        FactKey<ModeChangedPayload> modeChangedFact,
        FactKey<ResumeAttemptPayload> resumeAttemptCandidateFact,
        FactKey<CancelWorkProbeResult> cancelWorkProbeFact,
        FactKey<DiagnosticIssuePayload> diagnosticIssuedFact,
        FactKey<DiagnosticResultPayload> diagnosticAppliedFact,
        FactKey<MaintenanceEventPayload>? maintenanceTriggeredFact,
        StateChangeRuleId capacityResumeRuleId)
    {
        Runtime = runtime;
        HasWearExtension = hasWearExtension;
        ThermalParticipant = thermalParticipant;
        DeviceParticipant = deviceParticipant;
        SupplyParticipant = supplyParticipant;
        MaintenanceParticipant = maintenanceParticipant;
        WearParticipant = wearParticipant;
        ThermalOwner = thermalOwner;
        DeviceOwner = deviceOwner;
        SupplyOwner = supplyOwner;
        MaintenanceOwner = maintenanceOwner;
        WearOwner = wearOwner;
        TemperatureKey = temperatureKey;
        ModeKey = modeKey;
        OutputKey = outputKey;
        CapacityKey = capacityKey;
        AllocationKey = allocationKey;
        DiagnosticStateKey = diagnosticStateKey;
        WearUnitsKey = wearUnitsKey;
        OverheatSource = overheatSource;
        WearLimitSource = wearLimitSource;
        SetCapacityCommand = setCapacityCommand;
        EvaluateResumeCommand = evaluateResumeCommand;
        ProvisionalTimerCommand = provisionalTimerCommand;
        ProbeCancelWorkCommand = probeCancelWorkCommand;
        ScheduleDeviceTimerCommand = scheduleDeviceTimerCommand;
        IssueDiagnosticCommand = issueDiagnosticCommand;
        SubmitDiagnosticResultCommand = submitDiagnosticResultCommand;
        CompleteMaintenanceCommand = completeMaintenanceCommand;
        SetAllocationOperation = setAllocationOperation;
        TransitionModeOperation = transitionModeOperation;
        ModeChangedFact = modeChangedFact;
        ResumeAttemptCandidateFact = resumeAttemptCandidateFact;
        CancelWorkProbeFact = cancelWorkProbeFact;
        DiagnosticIssuedFact = diagnosticIssuedFact;
        DiagnosticAppliedFact = diagnosticAppliedFact;
        MaintenanceTriggeredFact = maintenanceTriggeredFact;
        CapacityResumeRuleId = capacityResumeRuleId;
    }

    /// <summary>获取已冻结并就绪的底层 <see cref="KernelRuntime"/> 实例。</summary>
    public KernelRuntime Runtime { get; }

    /// <summary>获取一个值，指示本实例是否装配了 §9.3 磨损扩展模块。</summary>
    public bool HasWearExtension { get; }

    /// <summary>获取热控参与者句柄。</summary>
    public ParticipantId ThermalParticipant { get; }

    /// <summary>获取设备控制参与者句柄。</summary>
    public ParticipantId DeviceParticipant { get; }

    /// <summary>获取资源供给参与者句柄。</summary>
    public ParticipantId SupplyParticipant { get; }

    /// <summary>获取维护诊断参与者句柄。</summary>
    public ParticipantId MaintenanceParticipant { get; }

    /// <summary>获取可选的磨损扩展参与者句柄。</summary>
    public ParticipantId? WearParticipant { get; }

    /// <summary>获取热控状态所有者句柄。</summary>
    public OwnerId ThermalOwner { get; }

    /// <summary>获取设备状态所有者句柄。</summary>
    public OwnerId DeviceOwner { get; }

    /// <summary>获取供给状态所有者句柄。</summary>
    public OwnerId SupplyOwner { get; }

    /// <summary>获取维护状态所有者句柄。</summary>
    public OwnerId MaintenanceOwner { get; }

    /// <summary>获取可选的磨损状态所有者句柄。</summary>
    public OwnerId? WearOwner { get; }

    /// <summary>获取温度状态键（初始值 20）。</summary>
    public StateKey<int> TemperatureKey { get; }

    /// <summary>获取设备运行模式状态键（初始值 <see cref="DeviceMode.Processing"/>）。</summary>
    public StateKey<DeviceMode> ModeKey { get; }

    /// <summary>获取累计产出状态键（初始值 0）。</summary>
    public StateKey<int> OutputKey { get; }

    /// <summary>获取供给容量上限状态键（初始值 100）。</summary>
    public StateKey<int> CapacityKey { get; }

    /// <summary>获取当前资源配额状态键（初始值 80）。</summary>
    public StateKey<int> AllocationKey { get; }

    /// <summary>获取采用 <see cref="JsonValueCodec{T}"/> 隔离的诊断请求聚合状态键。</summary>
    public StateKey<DiagnosticRequestState> DiagnosticStateKey { get; }

    /// <summary>获取可选的磨损累计单位状态键（初始值 0）。</summary>
    public StateKey<int>? WearUnitsKey { get; }

    /// <summary>获取过热边界预测源句柄。</summary>
    public BoundarySourceId OverheatSource { get; }

    /// <summary>获取可选的磨损上限预测源句柄。</summary>
    public BoundarySourceId? WearLimitSource { get; }

    /// <summary>获取外部调整供给容量的命令键。</summary>
    public CommandKey<int> SetCapacityCommand { get; }

    /// <summary>获取内部恢复加工评估命令键。</summary>
    public CommandKey<Unit> EvaluateResumeCommand { get; }

    /// <summary>获取第一试探候选内使用的临时占位定时器命令键。</summary>
    public CommandKey<ProvisionalTimerPayload> ProvisionalTimerCommand { get; }

    /// <summary>获取用于探针验证 <see cref="TransactionContext.CancelWork"/> 的命令键。</summary>
    public CommandKey<CancelWorkProbePayload> ProbeCancelWorkCommand { get; }

    /// <summary>获取用于在测试中由设备参与者安排后续有效定时器的命令键。</summary>
    public CommandKey<LogicalInstant> ScheduleDeviceTimerCommand { get; }

    /// <summary>获取发起外部诊断请求的命令键。</summary>
    public CommandKey<DiagnosticIssuePayload> IssueDiagnosticCommand { get; }

    /// <summary>获取提交外部迟到诊断结果的命令键（默认拒绝处置为 <see cref="CommandRejectionDisposition.SettleAndConsume"/>）。</summary>
    public CommandKey<DiagnosticResultPayload> SubmitDiagnosticResultCommand { get; }

    /// <summary>获取可选的维护完成命令键。</summary>
    public CommandKey<Unit>? CompleteMaintenanceCommand { get; }

    /// <summary>获取由设备参与者调用的供给配额设置操作句柄。</summary>
    public ParticipantOperation<int, int> SetAllocationOperation { get; }

    /// <summary>获取由授权协作者调用的设备模式切换操作句柄。</summary>
    public ParticipantOperation<ModeTransitionRequest, DeviceMode> TransitionModeOperation { get; }

    /// <summary>获取模式切换事实键。</summary>
    public FactKey<ModeChangedPayload> ModeChangedFact { get; }

    /// <summary>获取恢复评估第一候选内暂存的候选事实键。</summary>
    public FactKey<ResumeAttemptPayload> ResumeAttemptCandidateFact { get; }

    /// <summary>获取取消探针结果事实键。</summary>
    public FactKey<CancelWorkProbeResult> CancelWorkProbeFact { get; }

    /// <summary>获取诊断发起事实键。</summary>
    public FactKey<DiagnosticIssuePayload> DiagnosticIssuedFact { get; }

    /// <summary>获取诊断结果生效事实键。</summary>
    public FactKey<DiagnosticResultPayload> DiagnosticAppliedFact { get; }

    /// <summary>获取可选的维护触发/完成事实键。</summary>
    public FactKey<MaintenanceEventPayload>? MaintenanceTriggeredFact { get; }

    /// <summary>获取监听容量上升并自动触发恢复评估的 R06 状态变化规则标识。</summary>
    public StateChangeRuleId CapacityResumeRuleId { get; }

    /// <summary>获取非权威测试观测列表：所有因第一候选被拒而逃逸的临时定时器 <see cref="WorkId"/>。</summary>
    public IReadOnlyList<WorkId> RejectedProvisionalTimers => _rejectedProvisionalTimers;

    /// <summary>获取非权威测试观测计数：临时占位定时器的实际执行次数（正常轨迹应恒为 0）。</summary>
    public int ProvisionalTimerExecutionCount => Volatile.Read(ref _provisionalTimerExecutions);

    /// <summary>获取非权威测试观测值：最近一次通过 <see cref="ScheduleDeviceTimerCommand"/> 安排的有效定时器 <see cref="WorkId"/>。</summary>
    public WorkId? LastScheduledDeviceTimerId => _lastScheduledDeviceTimerId;

    /// <summary>
    /// 将相对于 <see cref="LogicalInstant.Zero"/> 的整数分钟转换为精确的 <see cref="LogicalInstant"/>。
    /// </summary>
    /// <param name="minutes">逻辑分钟偏移量。</param>
    /// <returns>对应的逻辑时刻坐标。</returns>
    public static LogicalInstant Minute(long minutes) => LogicalInstant.Zero + TimeSpan.FromMinutes(minutes);

    /// <summary>
    /// 计算指定设备运行模式对应的强制资源配额。
    /// </summary>
    /// <param name="mode">设备运行模式。</param>
    /// <returns>加工返回 80，冷却返回 20，空闲返回 0。</returns>
    public static int RequiredAllocation(DeviceMode mode) => mode switch
    {
        DeviceMode.Processing => ProcessingAllocation,
        DeviceMode.Cooling => CoolingAllocation,
        _ => IdleAllocation,
    };

    /// <summary>
    /// 使用公开 <see cref="RuntimeBuilder"/> 装配全新的设备控制参考应用实例。
    /// </summary>
    /// <param name="options">可选运行时配置与预算上限；为 <see langword="null"/> 时使用默认配置。</param>
    /// <param name="enableWearExtension">是否以纯装配层扩展方式挂载 §9.3 磨损模块（零内核修改）。</param>
    /// <returns>已完成冻结与初态约束校验的 <see cref="DeviceControlModel"/>。</returns>
    public static DeviceControlModel Create(RuntimeOptions? options = null, bool enableWearExtension = false)
    {
        var builder = new RuntimeBuilder(options);

        var thermalNs = new NamespaceId("demo.thermal");
        var deviceNs = new NamespaceId("demo.device");
        var supplyNs = new NamespaceId("demo.supply");
        var maintenanceNs = new NamespaceId("demo.maintenance");

        // 1. 注册 4 个独立参与者与 4 个严格一一对应的状态所有者。
        var thermalP = builder.RegisterParticipant(thermalNs, new SymbolName("thermal"));
        var deviceP = builder.RegisterParticipant(deviceNs, new SymbolName("device"));
        var supplyP = builder.RegisterParticipant(supplyNs, new SymbolName("supply"));
        var maintenanceP = builder.RegisterParticipant(maintenanceNs, new SymbolName("maintenance"));

        var thermalOwner = builder.RegisterOwner(thermalNs, new SymbolName("thermal"), thermalP);
        var deviceOwner = builder.RegisterOwner(deviceNs, new SymbolName("device"), deviceP);
        var supplyOwner = builder.RegisterOwner(supplyNs, new SymbolName("supply"), supplyP);
        var maintenanceOwner = builder.RegisterOwner(maintenanceNs, new SymbolName("maintenance"), maintenanceP);

        ParticipantId? wearP = null;
        OwnerId? wearOwner = null;
        StateKey<int>? wearUnitsKey = null;
        var wearNs = new NamespaceId("demo.wear");

        if (enableWearExtension)
        {
            wearP = builder.RegisterParticipant(wearNs, new SymbolName("wear"));
            wearOwner = builder.RegisterOwner(wearNs, new SymbolName("wear"), wearP.Value);
        }

        // 2. 注册强类型状态（标量走 Direct 路径，可变诊断聚合走 JsonValueCodec 路径）。
        var tempKey = builder.RegisterDirectState(thermalOwner, new SymbolName("temperature"), 20);
        var modeKey = builder.RegisterDirectState(deviceOwner, new SymbolName("mode"), DeviceMode.Processing);
        var outputKey = builder.RegisterDirectState(deviceOwner, new SymbolName("output"), 0);
        var capacityKey = builder.RegisterDirectState(supplyOwner, new SymbolName("capacity"), 100);
        var allocationKey = builder.RegisterDirectState(supplyOwner, new SymbolName("allocation"), ProcessingAllocation);
        var diagnosticCodec = new JsonValueCodec<DiagnosticRequestState>();
        var diagnosticKey = builder.RegisterCodecState(
            maintenanceOwner,
            new SymbolName("diagnostic_request"),
            diagnosticCodec,
            new DiagnosticRequestState());

        if (enableWearExtension)
        {
            wearUnitsKey = builder.RegisterDirectState(wearOwner!.Value, new SymbolName("wear_units"), 0);
        }

        // 3. 注册全局最终约束：Allocation <= Capacity 且模式与配额严格一致。
        builder.RegisterFinalConstraint(
            new SymbolName("power_allocation_invariant"),
            view =>
            {
                var mode = view.Current.Read(modeKey);
                var capacity = view.Current.Read(capacityKey);
                var allocation = view.Current.Read(allocationKey);

                if (capacity < 0)
                {
                    return ValidationResult.Reject("constraint.negative_capacity", "Capacity must be non-negative.");
                }

                if (allocation < 0)
                {
                    return ValidationResult.Reject("constraint.negative_allocation", "Allocation must be non-negative.");
                }

                var required = RequiredAllocation(mode);
                if (allocation != required)
                {
                    return ValidationResult.Reject(
                        "constraint.mode_allocation_mismatch",
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Mode {mode} requires allocation {required}, got {allocation}."));
                }

                if (allocation > capacity)
                {
                    return ValidationResult.Reject(
                        "constraint.allocation_exceeds_capacity",
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Allocation {allocation} exceeds capacity {capacity}."));
                }

                return ValidationResult.Valid;
            });

        // 4. 注册事实键（严格绑定唯一签发参与者）。
        var modeChangedFact = builder.RegisterFact<ModeChangedPayload>(
            deviceNs,
            new SymbolName("mode_changed"),
            deviceP);
        var resumeAttemptFact = builder.RegisterFact<ResumeAttemptPayload>(
            deviceNs,
            new SymbolName("resume_attempt_candidate"),
            deviceP);
        var cancelProbeFact = builder.RegisterFact<CancelWorkProbeResult>(
            deviceNs,
            new SymbolName("cancel_work_probe"),
            deviceP);
        var diagnosticIssuedFact = builder.RegisterFact<DiagnosticIssuePayload>(
            maintenanceNs,
            new SymbolName("diagnostic_issued"),
            maintenanceP);
        var diagnosticAppliedFact = builder.RegisterFact<DiagnosticResultPayload>(
            maintenanceNs,
            new SymbolName("diagnostic_applied"),
            maintenanceP);

        // 5. 注册同步参与者协作操作（仅显式白名单调用方可用）。
        var setAllocationOp = builder.RegisterParticipantOperation<int, int>(
            supplyNs,
            new SymbolName("set_allocation"),
            supplyP,
            (ctx, requested) =>
            {
                if (requested < 0)
                {
                    return ParticipantResult<int>.Reject("supply.negative_allocation", "Requested allocation must be >= 0.");
                }

                ctx.Write(allocationKey, requested);
                return ParticipantResult<int>.Accept(requested);
            },
            allowedCallers: [deviceP]);

        ParticipantId[] transitionCallers = enableWearExtension
            ? [supplyP, maintenanceP, wearP!.Value]
            : [supplyP, maintenanceP];

        var transitionModeOp = builder.RegisterParticipantOperation<ModeTransitionRequest, DeviceMode>(
            deviceNs,
            new SymbolName("transition_mode"),
            deviceP,
            (ctx, req) =>
            {
                var prevMode = ctx.ReadCurrent(modeKey);
                ctx.Write(modeKey, req.TargetMode);

                var required = RequiredAllocation(req.TargetMode);
                if (ctx.ReadCurrent(allocationKey) != required)
                {
                    var allocRes = ctx.Invoke(setAllocationOp, required);
                    if (allocRes.IsRejected)
                    {
                        return ParticipantResult<DeviceMode>.Reject(allocRes.Rejection!.Value);
                    }
                }

                ctx.RecordFact(modeChangedFact, new ModeChangedPayload(ctx.CurrentInstant, prevMode, req.TargetMode, req.Reason));
                return ParticipantResult<DeviceMode>.Accept(req.TargetMode);
            },
            allowedCallers: transitionCallers);

        // 非权威测试观测状态句柄：仅由下面闭包写入，绝不被领域逻辑读取。
        DeviceControlModel? ownerModel = null;

        // 6. 注册命令处理器。
        var provisionalTimerCmd = builder.RegisterCommand<ProvisionalTimerPayload>(
            deviceNs,
            new SymbolName("provisional_timer"),
            deviceP,
            (_, _) =>
            {
                if (ownerModel is not null)
                {
                    Interlocked.Increment(ref ownerModel._provisionalTimerExecutions);
                }

                return CommandResult.Accept();
            },
            allowExternalSubmission: false,
            allowedDeferredCallers: [deviceP]);

        ParticipantId[] resumeCallers = enableWearExtension
            ? [deviceP, maintenanceP, wearP!.Value]
            : [deviceP, maintenanceP];

        var evaluateResumeCmd = builder.RegisterCommand<Unit>(
            deviceNs,
            new SymbolName("evaluate_resume"),
            deviceP,
            (ctx, _) =>
            {
                var beforeMode = ctx.ReadCurrent(modeKey);
                if (beforeMode == DeviceMode.Processing)
                {
                    return CommandResult.Accept();
                }

                // 候选 1（Full 校验）：尝试切回 Processing + 申请 80 配额 + 暂存候选事实 + 暂存占位定时器。
                // 当容量不足（如 T=15 时 Capacity=50）时由全局最终约束拒绝，事实与占位定时器完整回滚。
                WorkId? provisionalId = null;
                var candidate1 = ctx.TryCandidate(
                    CandidateValidationMode.Full,
                    c =>
                    {
                        c.Write(modeKey, DeviceMode.Processing);
                        var allocRes = c.Invoke(setAllocationOp, ProcessingAllocation);
                        if (allocRes.IsRejected)
                        {
                            return ParticipantResult.Reject(allocRes.Rejection!.Value);
                        }

                        c.RecordFact(resumeAttemptFact, new ResumeAttemptPayload(c.CurrentInstant, ProcessingAllocation));
                        provisionalId = c.Defer(
                            provisionalTimerCmd,
                            new ProvisionalTimerPayload(c.CurrentInstant),
                            c.CurrentInstant + TimeSpan.FromMinutes(1));
                        return ParticipantResult.Accept();
                    });

                if (candidate1.IsAccepted)
                {
                    // 第一候选合并成功后立即撤销占位定时器，避免产生无意义的辅助边界。
                    if (provisionalId.HasValue)
                    {
                        ctx.CancelWork(provisionalId.Value);
                    }

                    ctx.RecordFact(
                        modeChangedFact,
                        new ModeChangedPayload(ctx.CurrentInstant, beforeMode, DeviceMode.Processing, "resume_accepted"));
                    return CommandResult.Accept();
                }

                if (provisionalId.HasValue && ownerModel is not null)
                {
                    ownerModel._rejectedProvisionalTimers.Add(provisionalId.Value);
                }

                // 候选 2（Full 校验）：退回 Idle + 释放配额为 0 + 记录模式切换事实。
                var candidate2 = ctx.TryCandidate(
                    CandidateValidationMode.Full,
                    c =>
                    {
                        c.Write(modeKey, DeviceMode.Idle);
                        var relRes = c.Invoke(setAllocationOp, IdleAllocation);
                        if (relRes.IsRejected)
                        {
                            return ParticipantResult.Reject(relRes.Rejection!.Value);
                        }

                        c.RecordFact(
                            modeChangedFact,
                            new ModeChangedPayload(c.CurrentInstant, beforeMode, DeviceMode.Idle, "resume_fallback_idle"));
                        return ParticipantResult.Accept();
                    });

                return candidate2.IsAccepted
                    ? CommandResult.Accept()
                    : CommandResult.Reject(candidate2.Rejection!.Value);
            },
            allowExternalSubmission: false,
            allowedDeferredCallers: resumeCallers);

        var setCapacityCmd = builder.RegisterCommand<int>(
            supplyNs,
            new SymbolName("set_capacity"),
            supplyP,
            (ctx, newCapacity) =>
            {
                if (newCapacity < 0)
                {
                    return CommandResult.RejectAndSettle("supply.invalid_capacity", "Capacity cannot be negative.");
                }

                ctx.Write(capacityKey, newCapacity);

                var currentMode = ctx.ReadCurrent(modeKey);
                if (currentMode == DeviceMode.Processing && newCapacity < ProcessingAllocation)
                {
                    var targetMode = newCapacity >= CoolingAllocation ? DeviceMode.Cooling : DeviceMode.Idle;
                    ctx.Write(allocationKey, RequiredAllocation(targetMode));
                    var transRes = ctx.Invoke(transitionModeOp, new ModeTransitionRequest(targetMode, "capacity_downgrade"));
                    if (transRes.IsRejected)
                    {
                        return CommandResult.Reject(transRes.Rejection!.Value);
                    }
                }
                else if (currentMode == DeviceMode.Cooling && newCapacity < CoolingAllocation)
                {
                    ctx.Write(allocationKey, IdleAllocation);
                    var transRes = ctx.Invoke(transitionModeOp, new ModeTransitionRequest(DeviceMode.Idle, "capacity_downgrade"));
                    if (transRes.IsRejected)
                    {
                        return CommandResult.Reject(transRes.Rejection!.Value);
                    }
                }

                return CommandResult.Accept();
            },
            allowExternalSubmission: true,
            defaultRejectionDisposition: CommandRejectionDisposition.SettleAndConsume);

        var probeCancelCmd = builder.RegisterCommand<CancelWorkProbePayload>(
            deviceNs,
            new SymbolName("probe_cancel_work"),
            deviceP,
            (ctx, payload) =>
            {
                var cancelled = ctx.CancelWork(payload.TargetWorkId);
                ctx.RecordFact(cancelProbeFact, new CancelWorkProbeResult(payload.TargetWorkId, cancelled));
                return CommandResult.Accept();
            },
            allowExternalSubmission: true);

        var scheduleTimerCmd = builder.RegisterCommand<LogicalInstant>(
            deviceNs,
            new SymbolName("schedule_device_timer"),
            deviceP,
            (ctx, effectiveAt) =>
            {
                var id = ctx.Defer(provisionalTimerCmd, new ProvisionalTimerPayload(ctx.CurrentInstant), effectiveAt);
                if (ownerModel is not null)
                {
                    ownerModel._lastScheduledDeviceTimerId = id;
                }

                return CommandResult.Accept();
            },
            allowExternalSubmission: true);

        var issueDiagCmd = builder.RegisterCommand<DiagnosticIssuePayload>(
            maintenanceNs,
            new SymbolName("issue_diagnostic"),
            maintenanceP,
            (ctx, payload) =>
            {
                if (string.IsNullOrWhiteSpace(payload.RequestId))
                {
                    return CommandResult.RejectAndSettle("maintenance.invalid_request_id", "Diagnostic request id cannot be empty.");
                }

                var state = ctx.ReadCurrent(diagnosticKey);
                var nextGen = checked(state.Generation + 1);
                state.RequestId = payload.RequestId;
                state.Generation = nextGen;
                state.IsPending = true;
                state.IsSettled = false;
                state.LastSummary = null;
                state.Notes.Add(string.Create(CultureInfo.InvariantCulture, $"issued:{payload.RequestId}:gen={nextGen}"));
                ctx.Write(diagnosticKey, state);
                ctx.RecordFact(diagnosticIssuedFact, payload);
                return CommandResult.Accept();
            },
            allowExternalSubmission: true,
            defaultRejectionDisposition: CommandRejectionDisposition.SettleAndConsume);

        var submitDiagResultCmd = builder.RegisterCommand<DiagnosticResultPayload>(
            maintenanceNs,
            new SymbolName("submit_diagnostic_result"),
            maintenanceP,
            (ctx, payload) =>
            {
                var state = ctx.ReadCurrent(diagnosticKey);
                var sameRequestAndGen = string.Equals(state.RequestId, payload.RequestId, StringComparison.Ordinal)
                    && state.Generation == payload.Generation;

                if (sameRequestAndGen && state.IsSettled && !state.IsPending)
                {
                    return CommandResult.RejectAndSettle(
                        "maintenance.duplicate_result",
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Diagnostic request '{payload.RequestId}' (gen {payload.Generation}) is already settled."));
                }

                if (!state.IsPending || !sameRequestAndGen)
                {
                    return CommandResult.RejectAndSettle(
                        "maintenance.stale_generation",
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Diagnostic result '{payload.RequestId}' (gen {payload.Generation}) does not match active request '{state.RequestId ?? "<none>"}' (gen {state.Generation})."));
                }

                state.IsPending = false;
                state.IsSettled = true;
                state.LastSummary = payload.Summary;
                state.Notes.Add(string.Create(CultureInfo.InvariantCulture, $"settled:{payload.RequestId}:{payload.Summary}"));
                ctx.Write(diagnosticKey, state);
                ctx.RecordFact(diagnosticAppliedFact, payload);
                return CommandResult.Accept();
            },
            allowExternalSubmission: true,
            defaultRejectionDisposition: CommandRejectionDisposition.SettleAndConsume);

        // 7. 注册 R06 状态变化路由规则：Capacity 上升且提交前 Mode == Idle 时，自动派生同刻恢复评估命令。
        var capacityRuleId = builder.RegisterStateChangeRule(
            new SymbolName("capacity_increased_resume"),
            [capacityKey.Id],
            evaluateResumeCmd,
            (TransactionValidationView view, out Unit payload) =>
            {
                var beforeCap = view.Before.Read(capacityKey);
                var currentCap = view.Current.Read(capacityKey);
                var beforeMode = view.Before.Read(modeKey);
                if (currentCap > beforeCap && beforeMode == DeviceMode.Idle)
                {
                    payload = Unit.Value;
                    return true;
                }

                payload = default;
                return false;
            });

        // 8. 注册独立、可交换的区间演化器（严格基于 ReadBefore 计算）。
        builder.RegisterIntervalEvolver(
            new SymbolName("thermal_evolution"),
            thermalP,
            (ctx, interval, _) =>
            {
                var minutes = GetExactMinutes(interval);
                var mode = ctx.ReadBefore(modeKey);
                var beforeTemp = ctx.ReadBefore(tempKey);

                if (mode == DeviceMode.Processing)
                {
                    ctx.Write(tempKey, checked(beforeTemp + 2 * minutes));
                }
                else if (mode == DeviceMode.Cooling)
                {
                    ctx.Write(tempKey, checked(beforeTemp - 2 * minutes));
                }

                return ParticipantResult.Accept();
            });

        builder.RegisterIntervalEvolver(
            new SymbolName("device_evolution"),
            deviceP,
            (ctx, interval, _) =>
            {
                var minutes = GetExactMinutes(interval);
                var mode = ctx.ReadBefore(modeKey);
                if (mode == DeviceMode.Processing)
                {
                    var beforeOutput = ctx.ReadBefore(outputKey);
                    ctx.Write(outputKey, checked(beforeOutput + 3 * minutes));
                }

                return ParticipantResult.Accept();
            });

        // 9. 注册过热预测提供者与仅绑定该预测源的选择性边界协调器（R05）。
        var overheatSource = builder.RegisterPredictionProvider(
            thermalNs,
            new SymbolName("overheat"),
            (state, horizon) =>
            {
                var mode = state.Read(modeKey);
                var temp = state.Read(tempKey);
                if (mode == DeviceMode.Processing && temp < OverheatThreshold)
                {
                    var minutesToHit = (OverheatThreshold - temp + 1) / 2;
                    var predicted = state.Instant + TimeSpan.FromMinutes(minutesToHit);
                    return predicted <= horizon ? predicted : null;
                }

                return null;
            });

        builder.RegisterBoundaryCoordinator(
            new SymbolName("overheat_response"),
            deviceP,
            BoundaryTrigger.OnSources(overheatSource),
            (ctx, _) =>
            {
                var beforeMode = ctx.ReadCurrent(modeKey);
                ctx.Write(modeKey, DeviceMode.Cooling);
                var allocRes = ctx.Invoke(setAllocationOp, CoolingAllocation);
                if (allocRes.IsRejected)
                {
                    return ParticipantResult.Reject(allocRes.Rejection!.Value);
                }

                ctx.RecordFact(
                    modeChangedFact,
                    new ModeChangedPayload(ctx.CurrentInstant, beforeMode, DeviceMode.Cooling, "overheat"));
                ctx.Defer(evaluateResumeCmd, Unit.Value, ctx.CurrentInstant + TimeSpan.FromMinutes(5));
                return ParticipantResult.Accept();
            });

        // 10. 可选 §9.3 / F14 磨损扩展：纯装配层增量注册，零内核改动。
        BoundarySourceId? wearLimitSource = null;
        CommandKey<Unit>? completeMaintenanceCmd = null;
        FactKey<MaintenanceEventPayload>? maintenanceTriggeredFact = null;

        if (enableWearExtension)
        {
            var wp = wearP!.Value;
            var wk = wearUnitsKey!.Value;

            maintenanceTriggeredFact = builder.RegisterFact<MaintenanceEventPayload>(
                wearNs,
                new SymbolName("maintenance_triggered"),
                wp);

            completeMaintenanceCmd = builder.RegisterCommand<Unit>(
                wearNs,
                new SymbolName("complete_maintenance"),
                wp,
                (ctx, _) =>
                {
                    ctx.Write(wk, 0);
                    ctx.RecordFact(
                        maintenanceTriggeredFact.Value,
                        new MaintenanceEventPayload(ctx.CurrentInstant, 0, "completed"));
                    ctx.Defer(evaluateResumeCmd, Unit.Value);
                    return CommandResult.Accept();
                },
                allowExternalSubmission: false,
                allowedDeferredCallers: [wp]);

            builder.RegisterIntervalEvolver(
                new SymbolName("wear_evolution"),
                wp,
                (ctx, interval, _) =>
                {
                    var minutes = GetExactMinutes(interval);
                    if (ctx.ReadBefore(modeKey) == DeviceMode.Processing)
                    {
                        var beforeWear = ctx.ReadBefore(wk);
                        ctx.Write(wk, checked(beforeWear + minutes));
                    }

                    return ParticipantResult.Accept();
                });

            wearLimitSource = builder.RegisterPredictionProvider(
                wearNs,
                new SymbolName("wear_limit"),
                (state, horizon) =>
                {
                    var mode = state.Read(modeKey);
                    var wear = state.Read(wk);
                    if (mode == DeviceMode.Processing && wear < WearMaintenanceThreshold)
                    {
                        var minutesToHit = WearMaintenanceThreshold - wear;
                        var predicted = state.Instant + TimeSpan.FromMinutes(minutesToHit);
                        return predicted <= horizon ? predicted : null;
                    }

                    return null;
                });

            builder.RegisterBoundaryCoordinator(
                new SymbolName("wear_maintenance"),
                wp,
                BoundaryTrigger.OnSources(wearLimitSource.Value),
                (ctx, _) =>
                {
                    var currentWear = ctx.ReadCurrent(wk);
                    var transRes = ctx.Invoke(
                        transitionModeOp,
                        new ModeTransitionRequest(DeviceMode.Idle, "wear_maintenance"));
                    if (transRes.IsRejected)
                    {
                        return ParticipantResult.Reject(transRes.Rejection!.Value);
                    }

                    ctx.RecordFact(
                        maintenanceTriggeredFact.Value,
                        new MaintenanceEventPayload(ctx.CurrentInstant, currentWear, "triggered"));
                    ctx.Defer(completeMaintenanceCmd.Value, Unit.Value, ctx.CurrentInstant + TimeSpan.FromMinutes(2));
                    return ParticipantResult.Accept();
                },
                order: 10);
        }

        var runtime = builder.Build();
        ownerModel = new DeviceControlModel(
            runtime,
            enableWearExtension,
            thermalP,
            deviceP,
            supplyP,
            maintenanceP,
            wearP,
            thermalOwner,
            deviceOwner,
            supplyOwner,
            maintenanceOwner,
            wearOwner,
            tempKey,
            modeKey,
            outputKey,
            capacityKey,
            allocationKey,
            diagnosticKey,
            wearUnitsKey,
            overheatSource,
            wearLimitSource,
            setCapacityCmd,
            evaluateResumeCmd,
            provisionalTimerCmd,
            probeCancelCmd,
            scheduleTimerCmd,
            issueDiagCmd,
            submitDiagResultCmd,
            completeMaintenanceCmd,
            setAllocationOp,
            transitionModeOp,
            modeChangedFact,
            resumeAttemptFact,
            cancelProbeFact,
            diagnosticIssuedFact,
            diagnosticAppliedFact,
            maintenanceTriggeredFact,
            capacityRuleId);

        return ownerModel;
    }

    /// <summary>
    /// 读取当前已提交权威快照的设备状态摘要。
    /// </summary>
    /// <returns>不可变的 <see cref="DeviceStateSummary"/>。</returns>
    public DeviceStateSummary ReadState()
    {
        var snap = Runtime.GetSnapshot();
        return new DeviceStateSummary(
            snap.Instant,
            snap.Revision,
            snap.Read(TemperatureKey),
            snap.Read(OutputKey),
            snap.Read(ModeKey),
            snap.Read(AllocationKey),
            snap.Read(CapacityKey),
            WearUnitsKey.HasValue ? snap.Read(WearUnitsKey.Value) : null);
    }

    /// <summary>
    /// 关闭并释放底层 <see cref="KernelRuntime"/> 实例。
    /// </summary>
    public void Dispose() => Runtime.Dispose();

    private static int GetExactMinutes(LogicalInterval interval)
    {
        if (interval.Duration.Ticks % TimeSpan.TicksPerMinute != 0)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"DeviceControlModel expects whole-minute intervals, got {interval.Duration.Ticks} ticks."));
        }

        return checked((int)(interval.Duration.Ticks / TimeSpan.TicksPerMinute));
    }
}
