// ============================================================================
// 模块分层：Sample - 非人生设备控制参考模型（Avls.DeviceSimulation）
// 文件职责：构建完全不引用任何人生、认知或宿主程序集的工业设备物理与控制模拟装配器，
//           同时覆盖 L06 热控/供电/磨损闭环与 R31-L05（Case D）私有回调隔离、动态可用性
//           及双外部主体权限隔离验证场景。
// ============================================================================

using System.Globalization;
using System.Text.Json;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.Kernel.Runtime.Scheduling;

namespace Avls.DeviceSimulation;

/// <summary>
/// 表示 L06 工业设备控制器的当前运行模式。
/// </summary>
public enum DeviceOperatingMode
{
    /// <summary>待机状态，不消耗功率也不累积加工量。</summary>
    Idle = 0,

    /// <summary>全功率正常加工状态。</summary>
    Processing = 1,

    /// <summary>降频冷却保护状态，降低功率上限以抑制温升。</summary>
    Cooling = 2,

    /// <summary>降级运行状态，以受限功率维持基础作业。</summary>
    Degraded = 3
}

/// <summary>
/// 表示热力学子系统的不可变状态值对象。
/// </summary>
/// <param name="TemperatureC">当前设备核心温度（摄氏度）。</param>
/// <param name="HeatingRateCPerMinute">每分钟温度变化率（摄氏度/分钟）。</param>
/// <param name="OverheatThresholdC">触发保护降频的过热临界温度（摄氏度）。</param>
/// <param name="IsOverheated">指示当前是否已进入过热保护状态。</param>
public readonly record struct ThermalState(
    double TemperatureC,
    double HeatingRateCPerMinute,
    double OverheatThresholdC,
    bool IsOverheated);

/// <summary>
/// 表示电源供给子系统的不可变状态值对象。
/// </summary>
/// <param name="NominalWatts">额定供电能力（瓦特）。</param>
/// <param name="AvailableWatts">当前可用功率上限（瓦特）。</param>
/// <param name="AllocatedWatts">当前实际分配功率（瓦特，恒小于或等于 <see cref="AvailableWatts"/>）。</param>
public readonly record struct PowerSupplyState(
    double NominalWatts,
    double AvailableWatts,
    double AllocatedWatts);

/// <summary>
/// 表示控制器与作业累计进度的不可变状态值对象。
/// </summary>
/// <param name="Mode">当前运行模式。</param>
/// <param name="RequestedWatts">控制器请求的功率需求（瓦特）。</param>
/// <param name="ProcessedUnits">已完成的物理加工累计量。</param>
/// <param name="MaintenanceCycles">已完成的例行维护次数。</param>
public readonly record struct ControllerState(
    DeviceOperatingMode Mode,
    double RequestedWatts,
    double ProcessedUnits,
    int MaintenanceCycles);

/// <summary>
/// 表示可选磨损扩展插件的不可变状态值对象（不修改主控制分支即可独立挂接）。
/// </summary>
/// <param name="WearUnits">累计机械磨损量。</param>
/// <param name="WearThreshold">触发磨损限制告警的阈值。</param>
/// <param name="AlertsTriggered">已触发的磨损告警边界次数。</param>
public readonly record struct WearExtensionState(
    double WearUnits,
    double WearThreshold,
    int AlertsTriggered);

/// <summary>
/// 表示设备诊断指令的输入参数，用于演示 <see cref="RejectionPolicy.Consumable"/> 迟到或条件拒绝结算。
/// </summary>
/// <param name="ExpectedMaxTemperatureC">允许执行诊断的最高安全温度。</param>
/// <param name="DiagnosticTag">诊断标签。</param>
public readonly record struct DiagnosticCommandArgs(
    double ExpectedMaxTemperatureC,
    string DiagnosticTag);

/// <summary>
/// 封装 L06 已装配完毕的设备模拟运行时、外部操作员客户端及公开状态键与事务句柄，供控制台示例与验收测试驱动。
/// </summary>
public sealed class DeviceSimulationScenario : IDisposable
{
    internal DeviceSimulationScenario(
        KernelRuntime runtime,
        RuntimeClient operatorClient,
        StateKey<ThermalState> thermalKey,
        StateKey<PowerSupplyState> powerKey,
        StateKey<ControllerState> controllerKey,
        StateKey<WearExtensionState>? wearKey,
        TransactionHandle<Unit, Unit> overheatProtectionTx,
        TransactionHandle<Unit, Unit> maintenanceTx,
        TransactionHandle<DiagnosticCommandArgs, string> diagnosticTx,
        TransactionHandle<double, Unit> externalLoadSurgeTx)
    {
        Runtime = runtime;
        OperatorClient = operatorClient;
        ThermalKey = thermalKey;
        PowerKey = powerKey;
        ControllerKey = controllerKey;
        WearKey = wearKey;
        OverheatProtectionTx = overheatProtectionTx;
        MaintenanceTx = maintenanceTx;
        DiagnosticTx = diagnosticTx;
        ExternalLoadSurgeTx = externalLoadSurgeTx;
    }

    /// <summary>获取受测运行实例。</summary>
    public KernelRuntime Runtime { get; }

    /// <summary>获取获授维护、诊断与突波测试权限的外部操作员客户端。</summary>
    public RuntimeClient OperatorClient { get; }

    /// <summary>获取热力学状态键。</summary>
    public StateKey<ThermalState> ThermalKey { get; }

    /// <summary>获取供电状态键。</summary>
    public StateKey<PowerSupplyState> PowerKey { get; }

    /// <summary>获取控制器状态键。</summary>
    public StateKey<ControllerState> ControllerKey { get; }

    /// <summary>获取可选磨损扩展状态键；未启用扩展时为 <see langword="null"/>。</summary>
    public StateKey<WearExtensionState>? WearKey { get; }

    /// <summary>获取私有过热保护预测事务句柄（未对外导出，仅限热力学所有者自主预测）。</summary>
    public TransactionHandle<Unit, Unit> OverheatProtectionTx { get; }

    /// <summary>获取已导出的例行维护事务句柄。</summary>
    public TransactionHandle<Unit, Unit> MaintenanceTx { get; }

    /// <summary>获取已导出且采用可消费拒绝语义的诊断指令事务句柄。</summary>
    public TransactionHandle<DiagnosticCommandArgs, string> DiagnosticTx { get; }

    /// <summary>获取已导出的外部注入功率突波事务句柄。</summary>
    public TransactionHandle<double, Unit> ExternalLoadSurgeTx { get; }

    /// <summary>释放底层运行实例资源。</summary>
    public void Dispose() => Runtime.Dispose();
}

/// <summary>
/// 提供 L06 独立非人生设备模拟场景的静态装配工厂，完全只依赖 <c>Avls.Kernel</c>。
/// </summary>
public static class DeviceSimulationFactory
{
    private static readonly IStructuredCodec<double> DoubleValueCodec = new DelegateStructuredCodec<double>(
        element =>
        {
            if (element.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty("value", out var prop) ||
                !prop.TryGetDouble(out var v) ||
                !double.IsFinite(v))
            {
                return (false, 0.0, "Expected finite numeric field 'value'.");
            }

            return (true, v, string.Empty);
        },
        value => StructuredPayload.FromJson(
            $"{{\"value\":{value.ToString("R", CultureInfo.InvariantCulture)}}}"));

    private static readonly IStructuredCodec<string> StringResultCodec = new DelegateStructuredCodec<string>(
        element =>
        {
            if (element.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty("result", out var prop) ||
                prop.ValueKind != JsonValueKind.String)
            {
                return (false, string.Empty, "Expected string field 'result'.");
            }

            return (true, prop.GetString() ?? string.Empty, string.Empty);
        },
        value => StructuredPayload.FromJson(
            $"{{\"result\":{JsonSerializer.Serialize(value)}}}"));

    private static readonly IStructuredCodec<DiagnosticCommandArgs> DiagnosticArgsCodec =
        new DelegateStructuredCodec<DiagnosticCommandArgs>(
            element =>
            {
                if (element.ValueKind != JsonValueKind.Object ||
                    !element.TryGetProperty("expectedMaxTemperatureC", out var tempProp) ||
                    !tempProp.TryGetDouble(out var temp) ||
                    !double.IsFinite(temp) ||
                    !element.TryGetProperty("diagnosticTag", out var tagProp) ||
                    tagProp.ValueKind != JsonValueKind.String)
                {
                    return (false, default, "Expected 'expectedMaxTemperatureC' and 'diagnosticTag'.");
                }

                return (true, new DiagnosticCommandArgs(temp, tagProp.GetString() ?? string.Empty), string.Empty);
            },
            value => StructuredPayload.FromJson(
                $"{{\"expectedMaxTemperatureC\":{value.ExpectedMaxTemperatureC.ToString("R", CultureInfo.InvariantCulture)},\"diagnosticTag\":{JsonSerializer.Serialize(value.DiagnosticTag)}}}"));

    /// <summary>
    /// 装配并构建一条完整的工业设备热控、供电约束、维护与可选磨损插件模拟运行时。
    /// </summary>
    /// <param name="initialInstant">模拟初始逻辑时刻。</param>
    /// <param name="enableWearExtension">是否挂载独立磨损监控扩展插件（默认 <see langword="false"/>）。</param>
    /// <returns>已完成注册冻结与初始约束验证的 <see cref="DeviceSimulationScenario"/>。</returns>
    public static DeviceSimulationScenario Create(
        LogicalInstant? initialInstant = null,
        bool enableWearExtension = false)
    {
        var options = new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("device.sim"),
            InitialInstant = initialInstant ?? new LogicalInstant(TimeSpan.FromHours(8).Ticks)
        };

        var builder = new KernelRuntimeBuilder(options);

        // 1. 注册彼此独立的设备子系统权威所有者与外部操作员主体，零引用任何 Life Core 或人类行为概念。
        var thermalOwner = builder.RegisterOwner(new NamespaceId("device.thermal"), new SymbolName("sensor"));
        var powerOwner = builder.RegisterOwner(new NamespaceId("device.power"), new SymbolName("supply"));
        var controllerOwner = builder.RegisterOwner(new NamespaceId("device.control"), new SymbolName("plc"));
        var maintenanceOwner = builder.RegisterOwner(new NamespaceId("device.maintenance"), new SymbolName("scheduler"));
        var operatorPrincipal = builder.RegisterExternalPrincipal(new NamespaceId("device.external"), new SymbolName("operator"));

        var thermalKey = builder.RegisterState(
            thermalOwner,
            new SymbolName("state"),
            new ThermalState(
                TemperatureC: 40.0,
                HeatingRateCPerMinute: 2.0,
                OverheatThresholdC: 80.0,
                IsOverheated: false));

        var powerKey = builder.RegisterState(
            powerOwner,
            new SymbolName("state"),
            new PowerSupplyState(
                NominalWatts: 1000.0,
                AvailableWatts: 1000.0,
                AllocatedWatts: 800.0));

        var controllerKey = builder.RegisterState(
            controllerOwner,
            new SymbolName("state"),
            new ControllerState(
                Mode: DeviceOperatingMode.Processing,
                RequestedWatts: 800.0,
                ProcessedUnits: 0.0,
                MaintenanceCycles: 0));

        var doubleObjectSchema = StructuredSchema.Object(
            [new StructuredPropertySchema("value", StructuredSchema.Number(description: "标量数值"), Required: true)],
            description: "单数值标量输入");

        // 2. 注册并按最小权限显式导出跨所有者协作事务，保证 R3.1 显式导出与静态授权边界。
        var rebalanceControllerTx = builder.RegisterTransaction<double>(
            controllerOwner,
            new NamespaceId("device.control"),
            new SymbolName("rebalance"),
            (ctx, availableWatts) =>
            {
                var ctrl = ctx.Read(controllerKey);
                var nextMode = ctrl.Mode;
                if (availableWatts < ctrl.RequestedWatts && ctrl.Mode == DeviceOperatingMode.Processing)
                {
                    nextMode = DeviceOperatingMode.Cooling;
                }
                else if (availableWatts >= ctrl.RequestedWatts && ctrl.Mode == DeviceOperatingMode.Cooling)
                {
                    nextMode = DeviceOperatingMode.Processing;
                }

                ctx.Write(controllerKey, ctrl with { Mode = nextMode });
            },
            TransactionPermissions.InternalInvokable);

        var rebalanceExport = builder.ExportTransaction(
            rebalanceControllerTx,
            new ExportRegistrationOptions
            {
                PublicName = "device.internal.rebalance_controller",
                Description = "根据可用供电上限同步重算控制器运行模式。",
                InputSchema = doubleObjectSchema,
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            DoubleValueCodec,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(rebalanceExport, powerOwner, CapabilityAccessModes.Invoke);

        var applyPowerCapTx = builder.RegisterTransaction<double>(
            powerOwner,
            new NamespaceId("device.power"),
            new SymbolName("apply-cap"),
            (ctx, newCapWatts) =>
            {
                var power = ctx.Read(powerKey);
                var ctrl = ctx.Read(controllerKey);
                var clampedAvailable = Math.Clamp(newCapWatts, 0.0, power.NominalWatts);
                var nextAllocated = Math.Min(ctrl.RequestedWatts, clampedAvailable);
                ctx.Write(powerKey, power with { AvailableWatts = clampedAvailable, AllocatedWatts = nextAllocated });
                ctx.Invoke(rebalanceControllerTx, clampedAvailable);
            },
            TransactionPermissions.InternalInvokable);

        var applyPowerCapExport = builder.ExportTransaction(
            applyPowerCapTx,
            new ExportRegistrationOptions
            {
                PublicName = "device.internal.apply_power_cap",
                Description = "调整电源可用上限并同步协调控制器模式。",
                InputSchema = doubleObjectSchema,
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            DoubleValueCodec,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(applyPowerCapExport, thermalOwner, CapabilityAccessModes.Invoke);
        builder.GrantAccess(applyPowerCapExport, maintenanceOwner, CapabilityAccessModes.Invoke);

        // 过热保护为热力学子系统私有预测回调，永不对外导出。
        var overheatProtectionTx = builder.RegisterTransaction<Unit>(
            thermalOwner,
            new NamespaceId("device.thermal"),
            new SymbolName("overheat-trip"),
            (ctx, _) =>
            {
                var thermal = ctx.Read(thermalKey);
                if (thermal.IsOverheated || thermal.TemperatureC < thermal.OverheatThresholdC - 1e-6)
                {
                    return;
                }

                ctx.Write(thermalKey, thermal with
                {
                    HeatingRateCPerMinute = -1.5,
                    IsOverheated = true
                });
                ctx.Invoke(applyPowerCapTx, 300.0);
            },
            TransactionPermissions.Predictable);

        var resetThermalTx = builder.RegisterTransaction<double>(
            thermalOwner,
            new NamespaceId("device.thermal"),
            new SymbolName("reset-nominal"),
            (ctx, nominalRate) =>
            {
                var thermal = ctx.Read(thermalKey);
                ctx.Write(thermalKey, thermal with
                {
                    TemperatureC = Math.Min(thermal.TemperatureC, 45.0),
                    HeatingRateCPerMinute = nominalRate,
                    IsOverheated = false
                });
            },
            TransactionPermissions.InternalInvokable);

        var resetThermalExport = builder.ExportTransaction(
            resetThermalTx,
            new ExportRegistrationOptions
            {
                PublicName = "device.internal.reset_thermal",
                Description = "在例行维护期间复位热力学状态至常规温升速率。",
                InputSchema = doubleObjectSchema,
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            DoubleValueCodec,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(resetThermalExport, maintenanceOwner, CapabilityAccessModes.Invoke);

        var recordMaintenanceTx = builder.RegisterTransaction<Unit>(
            controllerOwner,
            new NamespaceId("device.control"),
            new SymbolName("record-maintenance"),
            (ctx, _) =>
            {
                var ctrl = ctx.Read(controllerKey);
                ctx.Write(controllerKey, ctrl with
                {
                    Mode = DeviceOperatingMode.Processing,
                    MaintenanceCycles = ctrl.MaintenanceCycles + 1
                });
            },
            TransactionPermissions.InternalInvokable);

        var recordMaintenanceExport = builder.ExportTransaction(
            recordMaintenanceTx,
            new ExportRegistrationOptions
            {
                PublicName = "device.internal.record_maintenance",
                Description = "记录维护完成并恢复控制器加工模式。",
                InputSchema = StructuredSchema.EmptyObject(),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(recordMaintenanceExport, maintenanceOwner, CapabilityAccessModes.Invoke);

        var maintenanceTx = builder.RegisterTransaction<Unit>(
            maintenanceOwner,
            new NamespaceId("device.maintenance"),
            new SymbolName("execute"),
            (ctx, _) =>
            {
                ctx.Invoke(resetThermalTx, 1.0);
                ctx.Invoke(applyPowerCapTx, 1000.0);
                ctx.Invoke(recordMaintenanceTx, Unit.Value);
            },
            TransactionPermissions.Schedulable | TransactionPermissions.ExternalExecutable);

        var maintenanceExport = builder.ExportTransaction(
            maintenanceTx,
            new ExportRegistrationOptions
            {
                PublicName = "device.maintenance.execute",
                Description = "执行例行维护并恢复常规热力学与供电状态。",
                InputSchema = StructuredSchema.EmptyObject(),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(maintenanceExport, operatorPrincipal, CapabilityAccessModes.Execute | CapabilityAccessModes.Schedule);

        // 3. 演示 Consumable 拒绝语义：若诊断执行时刻温度超出命令允许上限，干净拒绝并消费工作项。
        var diagnosticTx = builder.RegisterTransaction<DiagnosticCommandArgs, string>(
            controllerOwner,
            new NamespaceId("device.control"),
            new SymbolName("diagnostic"),
            (ctx, cmd) =>
            {
                var thermal = ctx.Read(thermalKey);
                if (thermal.TemperatureC > cmd.ExpectedMaxTemperatureC)
                {
                    ctx.Reject(
                        "temp-out-of-window",
                        $"Temperature {thermal.TemperatureC:F1}C exceeds diagnostic window {cmd.ExpectedMaxTemperatureC:F1}C.");
                }

                return $"diag-ok:{cmd.DiagnosticTag}@{thermal.TemperatureC:F1}C";
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable,
            RejectionPolicy.Consumable);

        var diagnosticExport = builder.ExportTransaction(
            diagnosticTx,
            new ExportRegistrationOptions
            {
                PublicName = "device.control.diagnostic",
                Description = "在安全温度窗口内执行控制器诊断命令。",
                InputSchema = StructuredSchema.Object(
                    [
                        new StructuredPropertySchema("expectedMaxTemperatureC", StructuredSchema.Number(description: "最高允许诊断温度"), Required: true),
                        new StructuredPropertySchema("diagnosticTag", StructuredSchema.String(minLength: 1, maxLength: 64, description: "诊断标签"), Required: true)
                    ]),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            DiagnosticArgsCodec,
            StringResultCodec);
        builder.GrantAccess(diagnosticExport, operatorPrincipal, CapabilityAccessModes.Execute | CapabilityAccessModes.Schedule);

        // 4. 演示外部突波事件（Execute）：强制收紧供电上限，直接触发同草稿联合降级。
        var externalLoadSurgeTx = builder.RegisterTransaction<double>(
            powerOwner,
            new NamespaceId("device.power"),
            new SymbolName("external-cap-drop"),
            (ctx, capWatts) =>
            {
                ctx.Invoke(applyPowerCapTx, capWatts);
            },
            TransactionPermissions.ExternalExecutable);

        var externalLoadSurgeExport = builder.ExportTransaction(
            externalLoadSurgeTx,
            new ExportRegistrationOptions
            {
                PublicName = "device.power.external_cap_drop",
                Description = "向电源注入外部供电上限收紧事件并触发联合降级。",
                InputSchema = doubleObjectSchema,
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            DoubleValueCodec,
            UnitStructuredCodec.Instance);
        builder.GrantAccess(externalLoadSurgeExport, operatorPrincipal, CapabilityAccessModes.Execute);

        // 5. 注册正时间区间演化：严格基于 Before 状态积分，避免边界末端事件倒算过去区间。
        builder.RegisterEvolution(thermalOwner, (ctx, interval) =>
        {
            var before = ctx.ReadBefore(thermalKey);
            var minutes = interval.Duration.TotalMinutes;
            var nextTemp = Math.Max(20.0, before.TemperatureC + before.HeatingRateCPerMinute * minutes);
            ctx.Write(thermalKey, before with { TemperatureC = nextTemp });
        });

        builder.RegisterEvolution(controllerOwner, (ctx, interval) =>
        {
            var beforeCtrl = ctx.ReadBefore(controllerKey);
            var beforePower = ctx.ReadBefore(powerKey);
            var minutes = interval.Duration.TotalMinutes;
            var throughputFactor = beforePower.AllocatedWatts / 1000.0;
            ctx.Write(controllerKey, beforeCtrl with
            {
                ProcessedUnits = beforeCtrl.ProcessedUnits + throughputFactor * 10.0 * minutes
            });
        });

        // 6. 注册纯边界预测器：仅基于当前已提交根计算距离过热临界点的精确到达时刻。
        builder.RegisterPrediction(thermalOwner, (state, now, horizon) =>
        {
            var thermal = state.Read(thermalKey);
            if (thermal.IsOverheated || thermal.HeatingRateCPerMinute <= 0.0)
            {
                return [];
            }

            var remainingC = thermal.OverheatThresholdC - thermal.TemperatureC;
            if (remainingC <= 0.0)
            {
                var immediateNext = now + TimeSpan.FromTicks(1);
                return immediateNext <= horizon
                    ? [PredictionCandidate.Create(immediateNext, overheatProtectionTx, Unit.Value)]
                    : [];
            }

            var minutesToThreshold = remainingC / thermal.HeatingRateCPerMinute;
            var ticks = Math.Max(1L, (long)Math.Ceiling(minutesToThreshold * TimeSpan.TicksPerMinute));
            var eta = now + TimeSpan.FromTicks(ticks);
            return eta > now && eta <= horizon
                ? [PredictionCandidate.Create(eta, overheatProtectionTx, Unit.Value)]
                : [];
        });

        // 7. 可选独立磨损扩展插件：不改写任何既有子系统分支，即可独立演化、预测并参与供电降额。
        StateKey<WearExtensionState>? wearKey = null;
        if (enableWearExtension)
        {
            var wearOwner = builder.RegisterOwner(new NamespaceId("device.wear"), new SymbolName("monitor"));
            builder.GrantAccess(applyPowerCapExport, wearOwner, CapabilityAccessModes.Invoke);

            wearKey = builder.RegisterState(
                wearOwner,
                new SymbolName("state"),
                new WearExtensionState(WearUnits: 0.0, WearThreshold: 50.0, AlertsTriggered: 0));

            var wearAlertTx = builder.RegisterTransaction<Unit>(
                wearOwner,
                new NamespaceId("device.wear"),
                new SymbolName("wear-limit"),
                (ctx, _) =>
                {
                    var wear = ctx.Read(wearKey.Value);
                    if (wear.AlertsTriggered > 0)
                    {
                        return;
                    }

                    ctx.Write(wearKey.Value, wear with { AlertsTriggered = wear.AlertsTriggered + 1 });
                    ctx.Invoke(applyPowerCapTx, 500.0);
                },
                TransactionPermissions.Predictable);

            builder.RegisterEvolution(wearOwner, (ctx, interval) =>
            {
                var beforeWear = ctx.ReadBefore(wearKey.Value);
                var beforePower = ctx.ReadBefore(powerKey);
                var delta = (beforePower.AllocatedWatts / 100.0) * interval.Duration.TotalMinutes;
                ctx.Write(wearKey.Value, beforeWear with { WearUnits = beforeWear.WearUnits + delta });
            });

            builder.RegisterPrediction(wearOwner, (state, now, horizon) =>
            {
                var wear = state.Read(wearKey.Value);
                var power = state.Read(powerKey);
                var ratePerMinute = power.AllocatedWatts / 100.0;
                if (wear.AlertsTriggered > 0 || ratePerMinute <= 0.0 || wear.WearUnits >= wear.WearThreshold)
                {
                    return [];
                }

                var minutes = (wear.WearThreshold - wear.WearUnits) / ratePerMinute;
                var ticks = Math.Max(1L, (long)Math.Ceiling(minutes * TimeSpan.TicksPerMinute));
                var eta = now + TimeSpan.FromTicks(ticks);
                return eta > now && eta <= horizon
                    ? [PredictionCandidate.Create(eta, wearAlertTx, Unit.Value)]
                    : [];
            });
        }

        // 8. 注册纯最终约束：无论经历多少次联合修改，实际分配功率绝不能超越可用上限。
        builder.RegisterConstraint("power-allocation-within-available", view =>
        {
            var power = view.Current.Read(powerKey);
            var thermal = view.Current.Read(thermalKey);
            if (power.AllocatedWatts < 0.0 || power.AllocatedWatts > power.AvailableWatts + 1e-9)
            {
                throw new InvalidOperationException(
                    $"Illegal power allocation: {power.AllocatedWatts}W > {power.AvailableWatts}W.");
            }

            if (thermal.TemperatureC < -273.15)
            {
                throw new InvalidOperationException("Temperature fell below absolute zero.");
            }
        });

        var runtime = builder.Build();
        var operatorClient = runtime.CreateClient(operatorPrincipal);

        return new DeviceSimulationScenario(
            runtime,
            operatorClient,
            thermalKey,
            powerKey,
            controllerKey,
            wearKey,
            overheatProtectionTx,
            maintenanceTx,
            diagnosticTx,
            externalLoadSurgeTx);
    }
}

/// <summary>
/// 表示 R31-L05（Case D）工业设备的运行模式状态机。
/// </summary>
public enum DeviceRunMode
{
    /// <summary>设备已停机，温升速率为 0，不可调节运行功率。</summary>
    Stopped = 0,

    /// <summary>设备正常运行中，允许调节功率并随时间累积温度。</summary>
    Running = 1,

    /// <summary>设备因过热触发私有保护回调，已强制停功率并进入维护冷却恢复流程。</summary>
    Overheated = 2
}

/// <summary>
/// 表示 R31-L05（Case D）工业设备的维护生命周期状态。
/// </summary>
public enum DeviceMaintenanceState
{
    /// <summary>尚未触发维护流程。</summary>
    None = 0,

    /// <summary>设备正在执行过热后的冷却维护，等待私有维护完成调度到达。</summary>
    InProgress = 1,

    /// <summary>维护已完成，设备已恢复正常运行。</summary>
    Completed = 2
}

/// <summary>
/// 表示 R31-L05（Case D）设备所有者持有的权威不可变状态值对象。
/// </summary>
/// <param name="TemperatureC">设备当前温度（摄氏度）。</param>
/// <param name="HeatingRateCPerMinute">每分钟温度变化速率（摄氏度/分钟）。</param>
/// <param name="OverheatThresholdC">触发私有过热回调的温度阈值（摄氏度）。</param>
/// <param name="PowerPercent">当前运行功率百分比（0–100）。</param>
/// <param name="RunMode">当前设备运行模式。</param>
/// <param name="MaintenanceState">当前维护状态。</param>
/// <param name="OverheatCount">累计触发过热保护次数。</param>
/// <param name="MaintenanceCompletedCount">累计完成维护恢复次数。</param>
/// <param name="AdjustPowerExecutions">累计成功执行 <c>device.adjust_power</c> 的次数。</param>
public readonly record struct DeviceControlState(
    double TemperatureC,
    double HeatingRateCPerMinute,
    double OverheatThresholdC,
    double PowerPercent,
    DeviceRunMode RunMode,
    DeviceMaintenanceState MaintenanceState,
    int OverheatCount,
    int MaintenanceCompletedCount,
    int AdjustPowerExecutions);

/// <summary>
/// 表示通过只读查询 <c>device.get_temperature</c> 对外返回的安全温度与状态读数。
/// </summary>
/// <param name="TemperatureC">当前设备温度（摄氏度）。</param>
/// <param name="RunMode">当前设备运行模式。</param>
/// <param name="PowerPercent">当前运行功率百分比。</param>
/// <param name="MaintenanceState">当前维护状态。</param>
/// <param name="OverheatCount">累计过热次数。</param>
/// <param name="MaintenanceCompletedCount">累计维护恢复次数。</param>
public readonly record struct DeviceTemperatureReading(
    double TemperatureC,
    DeviceRunMode RunMode,
    double PowerPercent,
    DeviceMaintenanceState MaintenanceState,
    int OverheatCount,
    int MaintenanceCompletedCount);

/// <summary>
/// 表示公共命令 <c>device.adjust_power</c> 的结构化输入参数。
/// </summary>
/// <param name="TargetPowerPercent">期望调整到的目标运行功率百分比（范围 0–100）。</param>
public readonly record struct AdjustPowerArgs(double TargetPowerPercent);

/// <summary>
/// 封装 R31-L05（Case D）工业设备动态可用性、私有回调与双外部主体权限隔离场景的全部运行对象。
/// </summary>
public sealed class DeviceControlR31Scenario : IDisposable
{
    internal DeviceControlR31Scenario(
        KernelRuntime runtime,
        RuntimeClient operatorClient,
        RuntimeClient observerClient,
        StateKey<DeviceControlState> deviceKey,
        TransactionHandle<Unit, Unit> onOverheatPrivateTx,
        TransactionHandle<Unit, Unit> onMaintenanceCompletedPrivateTx,
        ExportId startDeviceExportId,
        ExportId stopDeviceExportId,
        ExportId adjustPowerExportId,
        ExportId getTemperatureExportId)
    {
        Runtime = runtime;
        OperatorClient = operatorClient;
        ObserverClient = observerClient;
        DeviceKey = deviceKey;
        OnOverheatPrivateTx = onOverheatPrivateTx;
        OnMaintenanceCompletedPrivateTx = onMaintenanceCompletedPrivateTx;
        StartDeviceExportId = startDeviceExportId;
        StopDeviceExportId = stopDeviceExportId;
        AdjustPowerExportId = adjustPowerExportId;
        GetTemperatureExportId = getTemperatureExportId;
    }

    /// <summary>获取受测内核运行实例。</summary>
    public KernelRuntime Runtime { get; }

    /// <summary>获取已授权外部操作员客户端（具备命令执行/调度与温度查询权限）。</summary>
    public RuntimeClient OperatorClient { get; }

    /// <summary>获取只读观测者外部客户端（仅具备 <c>device.get_temperature</c> 查询权限，无任何命令权限）。</summary>
    public RuntimeClient ObserverClient { get; }

    /// <summary>获取设备权威状态键。</summary>
    public StateKey<DeviceControlState> DeviceKey { get; }

    /// <summary>获取私有过热预测回调句柄（永不导出，供外部越权防御反例验证）。</summary>
    public TransactionHandle<Unit, Unit> OnOverheatPrivateTx { get; }

    /// <summary>获取私有维护完成调度回调句柄（永不导出，供外部越权防御反例验证）。</summary>
    public TransactionHandle<Unit, Unit> OnMaintenanceCompletedPrivateTx { get; }

    /// <summary>获取公共命令 <c>device.start</c> 的稳定导出标识。</summary>
    public ExportId StartDeviceExportId { get; }

    /// <summary>获取公共命令 <c>device.stop</c> 的稳定导出标识。</summary>
    public ExportId StopDeviceExportId { get; }

    /// <summary>获取公共命令 <c>device.adjust_power</c> 的稳定导出标识。</summary>
    public ExportId AdjustPowerExportId { get; }

    /// <summary>获取公共只读查询 <c>device.get_temperature</c> 的稳定导出标识。</summary>
    public ExportId GetTemperatureExportId { get; }

    /// <summary>释放底层运行实例资源。</summary>
    public void Dispose() => Runtime.Dispose();
}

/// <summary>
/// 构造 R31-L05（Case D）非人生设备模拟场景的静态装配工厂，完全只依赖 <c>Avls.Kernel</c>。
/// </summary>
public static class DeviceControlR31Factory
{
    private static readonly IStructuredCodec<AdjustPowerArgs> AdjustPowerArgsCodec =
        new DelegateStructuredCodec<AdjustPowerArgs>(
            element =>
            {
                if (element.ValueKind != JsonValueKind.Object ||
                    !element.TryGetProperty("targetPowerPercent", out var prop) ||
                    !prop.TryGetDouble(out var pct) ||
                    !double.IsFinite(pct) ||
                    pct < 0.0 ||
                    pct > 100.0)
                {
                    return (false, default, "Expected numeric field 'targetPowerPercent' in [0, 100].");
                }

                return (true, new AdjustPowerArgs(pct), string.Empty);
            },
            value => StructuredPayload.FromJson(
                $"{{\"targetPowerPercent\":{value.TargetPowerPercent.ToString("R", CultureInfo.InvariantCulture)}}}"));

    private static readonly IStructuredCodec<double> PowerResultCodec =
        new DelegateStructuredCodec<double>(
            element =>
            {
                if (element.ValueKind != JsonValueKind.Object ||
                    !element.TryGetProperty("powerPercent", out var prop) ||
                    !prop.TryGetDouble(out var pct))
                {
                    return (false, 0.0, "Expected numeric field 'powerPercent'.");
                }

                return (true, pct, string.Empty);
            },
            value => StructuredPayload.FromJson(
                $"{{\"powerPercent\":{value.ToString("R", CultureInfo.InvariantCulture)}}}"));

    private static readonly IStructuredCodec<DeviceTemperatureReading> TemperatureReadingCodec =
        new DelegateStructuredCodec<DeviceTemperatureReading>(
            element =>
            {
                if (element.ValueKind != JsonValueKind.Object ||
                    !element.TryGetProperty("temperatureC", out var tProp) ||
                    !tProp.TryGetDouble(out var temp) ||
                    !element.TryGetProperty("runMode", out var modeProp) ||
                    modeProp.ValueKind != JsonValueKind.String ||
                    !Enum.TryParse<DeviceRunMode>(modeProp.GetString(), ignoreCase: false, out var runMode) ||
                    !element.TryGetProperty("powerPercent", out var pProp) ||
                    !pProp.TryGetDouble(out var power) ||
                    !element.TryGetProperty("maintenanceState", out var mProp) ||
                    mProp.ValueKind != JsonValueKind.String ||
                    !Enum.TryParse<DeviceMaintenanceState>(mProp.GetString(), ignoreCase: false, out var maint) ||
                    !element.TryGetProperty("overheatCount", out var oProp) ||
                    !oProp.TryGetInt32(out var overheatCount) ||
                    !element.TryGetProperty("maintenanceCompletedCount", out var mcProp) ||
                    !mcProp.TryGetInt32(out var maintCount))
                {
                    return (false, default, "Invalid DeviceTemperatureReading JSON payload.");
                }

                return (true, new DeviceTemperatureReading(temp, runMode, power, maint, overheatCount, maintCount), string.Empty);
            },
            value => StructuredPayload.FromJson(
                $"{{\"temperatureC\":{value.TemperatureC.ToString("R", CultureInfo.InvariantCulture)}," +
                $"\"runMode\":{JsonSerializer.Serialize(value.RunMode.ToString())}," +
                $"\"powerPercent\":{value.PowerPercent.ToString("R", CultureInfo.InvariantCulture)}," +
                $"\"maintenanceState\":{JsonSerializer.Serialize(value.MaintenanceState.ToString())}," +
                $"\"overheatCount\":{value.OverheatCount}," +
                $"\"maintenanceCompletedCount\":{value.MaintenanceCompletedCount}}}"));

    /// <summary>
    /// 装配并构建 R31-L05（Case D）工业设备动态控制场景，严格隔离私有回调与双外部主体权限。
    /// </summary>
    /// <param name="initialInstant">模拟初始逻辑时刻（默认为 08:00）。</param>
    /// <param name="startRunning">初始是否处于运行状态（默认 <see langword="false"/>，以便验证启动前隐藏调功率命令）。</param>
    /// <returns>构建完成的 <see cref="DeviceControlR31Scenario"/>。</returns>
    public static DeviceControlR31Scenario Create(
        LogicalInstant? initialInstant = null,
        bool startRunning = false)
    {
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("device.r31.case_d"),
            InitialInstant = initialInstant ?? new LogicalInstant(TimeSpan.FromHours(8).Ticks)
        });

        // 1. 注册单一设备权威所有者与两个外部主体：已授权 Operator 与只读 Observer。
        var deviceOwner = builder.RegisterOwner(new NamespaceId("device.r31"), new SymbolName("controller"));
        var operatorPrincipal = builder.RegisterExternalPrincipal(new NamespaceId("device.r31.ext"), new SymbolName("operator"));
        var observerPrincipal = builder.RegisterExternalPrincipal(new NamespaceId("device.r31.ext"), new SymbolName("observer"));

        var deviceKey = builder.RegisterState(
            deviceOwner,
            new SymbolName("state"),
            new DeviceControlState(
                TemperatureC: 40.0,
                HeatingRateCPerMinute: startRunning ? 4.0 : 0.0,
                OverheatThresholdC: 80.0,
                PowerPercent: startRunning ? 60.0 : 0.0,
                RunMode: startRunning ? DeviceRunMode.Running : DeviceRunMode.Stopped,
                MaintenanceState: DeviceMaintenanceState.None,
                OverheatCount: 0,
                MaintenanceCompletedCount: 0,
                AdjustPowerExecutions: 0));

        // 2. 注册两条私有内部回调（OnMaintenanceCompleted 与 OnOverheat），绝不调用 ExportTransaction！
        var onMaintenanceCompletedTx = builder.RegisterTransaction<Unit>(
            deviceOwner,
            new NamespaceId("device.r31.private"),
            new SymbolName("on-maintenance-completed"),
            (ctx, _) =>
            {
                var current = ctx.Read(deviceKey);
                ctx.Write(deviceKey, current with
                {
                    TemperatureC = 40.0,
                    HeatingRateCPerMinute = 4.0,
                    PowerPercent = 50.0,
                    RunMode = DeviceRunMode.Running,
                    MaintenanceState = DeviceMaintenanceState.Completed,
                    MaintenanceCompletedCount = current.MaintenanceCompletedCount + 1
                });
            },
            TransactionPermissions.Schedulable);

        var onOverheatTx = builder.RegisterTransaction<Unit>(
            deviceOwner,
            new NamespaceId("device.r31.private"),
            new SymbolName("on-overheat"),
            (ctx, _) =>
            {
                var current = ctx.Read(deviceKey);
                if (current.RunMode != DeviceRunMode.Running || current.TemperatureC < current.OverheatThresholdC - 1e-6)
                {
                    return;
                }

                // 过热触发后立即停功率进入维护冷却，并由设备自身安排 10 分钟后的私有维护恢复回调。
                ctx.Write(deviceKey, current with
                {
                    HeatingRateCPerMinute = -2.0,
                    PowerPercent = 0.0,
                    RunMode = DeviceRunMode.Overheated,
                    MaintenanceState = DeviceMaintenanceState.InProgress,
                    OverheatCount = current.OverheatCount + 1
                });

                ctx.Schedule(onMaintenanceCompletedTx, Unit.Value, ctx.Now + TimeSpan.FromMinutes(10));
            },
            TransactionPermissions.Predictable);

        // 3. 注册并显式导出公共命令：device.start、device.stop、device.adjust_power。
        var (_, startExportId) = builder.RegisterTool<Unit, Unit>(
            deviceOwner,
            new NamespaceId("device.r31.public"),
            new SymbolName("start-device"),
            (ctx, _) =>
            {
                var current = ctx.Read(deviceKey);
                if (current.RunMode != DeviceRunMode.Stopped)
                {
                    ctx.Reject("DEVICE_NOT_STOPPED", $"Cannot start device in mode {current.RunMode}.");
                }

                ctx.Write(deviceKey, current with
                {
                    RunMode = DeviceRunMode.Running,
                    HeatingRateCPerMinute = 4.0,
                    PowerPercent = 60.0
                });
                return Unit.Value;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable,
            new ExportRegistrationOptions
            {
                PublicName = "device.start",
                Description = "启动处于停机状态的工业设备进入正常运行模式。",
                InputSchema = StructuredSchema.EmptyObject("无额外参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                Availability = (state, _) => state.Read(deviceKey).RunMode == DeviceRunMode.Stopped
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance,
            RejectionPolicy.Consumable);

        var (_, stopExportId) = builder.RegisterTool<Unit, Unit>(
            deviceOwner,
            new NamespaceId("device.r31.public"),
            new SymbolName("stop-device"),
            (ctx, _) =>
            {
                var current = ctx.Read(deviceKey);
                if (current.RunMode != DeviceRunMode.Running)
                {
                    ctx.Reject("DEVICE_NOT_RUNNING", $"Cannot stop device in mode {current.RunMode}.");
                }

                ctx.Write(deviceKey, current with
                {
                    RunMode = DeviceRunMode.Stopped,
                    HeatingRateCPerMinute = 0.0,
                    PowerPercent = 0.0
                });
                return Unit.Value;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable,
            new ExportRegistrationOptions
            {
                PublicName = "device.stop",
                Description = "停止正在运行的工业设备进入停机状态。",
                InputSchema = StructuredSchema.EmptyObject("无额外参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                Availability = (state, _) => state.Read(deviceKey).RunMode == DeviceRunMode.Running
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance,
            RejectionPolicy.Consumable);

        var (_, adjustPowerExportId) = builder.RegisterTool<AdjustPowerArgs, double>(
            deviceOwner,
            new NamespaceId("device.r31.public"),
            new SymbolName("adjust-power"),
            (ctx, args) =>
            {
                var current = ctx.Read(deviceKey);
                if (current.RunMode != DeviceRunMode.Running)
                {
                    ctx.Reject("DEVICE_NOT_ADJUSTABLE", $"Cannot adjust power when device mode is {current.RunMode}.");
                }

                ctx.Write(deviceKey, current with
                {
                    PowerPercent = args.TargetPowerPercent,
                    AdjustPowerExecutions = current.AdjustPowerExecutions + 1
                });
                return args.TargetPowerPercent;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable | TransactionPermissions.Schedulable,
            new ExportRegistrationOptions
            {
                PublicName = "device.adjust_power",
                Description = "在设备正常运行且未过热时动态调节设备功率百分比。",
                InputSchema = StructuredSchema.Object(
                    [
                        new StructuredPropertySchema(
                            "targetPowerPercent",
                            StructuredSchema.Number(minimum: 0.0, maximum: 100.0, description: "目标功率百分比（0–100）"),
                            Required: true)
                    ],
                    description: "功率调节参数"),
                OutputSchema = StructuredSchema.Object(
                    [
                        new StructuredPropertySchema(
                            "powerPercent",
                            StructuredSchema.Number(minimum: 0.0, maximum: 100.0, description: "调节后的功率百分比"),
                            Required: true)
                    ],
                    description: "功率调节结果"),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                // 仅当设备处于 Running 且未过热时对外可用，过热或停机后目录与执行路径自动隐藏并拒绝。
                Availability = (state, _) => state.Read(deviceKey).RunMode == DeviceRunMode.Running
            },
            AdjustPowerArgsCodec,
            PowerResultCodec,
            RejectionPolicy.Consumable);

        // 4. 注册并导出只读查询 device.get_temperature。
        var (_, getTemperatureExportId) = builder.RegisterQueryTool<Unit, DeviceTemperatureReading>(
            deviceOwner,
            new NamespaceId("device.r31.public"),
            new SymbolName("get-temperature"),
            (ctx, _) =>
            {
                var d = ctx.Read(deviceKey);
                return new DeviceTemperatureReading(
                    d.TemperatureC,
                    d.RunMode,
                    d.PowerPercent,
                    d.MaintenanceState,
                    d.OverheatCount,
                    d.MaintenanceCompletedCount);
            },
            new ExportRegistrationOptions
            {
                PublicName = "device.get_temperature",
                Description = "只读查询设备当前温度、运行模式与维护统计，不推进时间也不递增版本号。",
                InputSchema = StructuredSchema.EmptyObject("无额外参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            TemperatureReadingCodec);

        // 5. 装配期精确授予双外部主体权限：Operator 获授命令执行/调度与查询；Observer 仅获授只读查询。
        builder.GrantAccess(startExportId, operatorPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(stopExportId, operatorPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(adjustPowerExportId, operatorPrincipal, CapabilityAccessModes.Execute | CapabilityAccessModes.Schedule);
        builder.GrantAccess(getTemperatureExportId, operatorPrincipal, CapabilityAccessModes.Query);

        builder.GrantAccess(getTemperatureExportId, observerPrincipal, CapabilityAccessModes.Query);

        // 6. 注册基于 Before 的温度正区间演化与私有过热阈值预测器。
        builder.RegisterEvolution(deviceOwner, (ctx, interval) =>
        {
            var before = ctx.ReadBefore(deviceKey);
            if (Math.Abs(before.HeatingRateCPerMinute) < 1e-12)
            {
                return;
            }

            var nextTemp = Math.Max(20.0, before.TemperatureC + before.HeatingRateCPerMinute * interval.Duration.TotalMinutes);
            ctx.Write(deviceKey, before with { TemperatureC = nextTemp });
        });

        builder.RegisterPrediction(deviceOwner, (state, now, horizon) =>
        {
            var current = state.Read(deviceKey);
            if (current.RunMode != DeviceRunMode.Running || current.HeatingRateCPerMinute <= 0.0)
            {
                return [];
            }

            var remainingC = current.OverheatThresholdC - current.TemperatureC;
            if (remainingC <= 0.0)
            {
                var immediate = now + TimeSpan.FromTicks(1);
                return immediate <= horizon
                    ? [PredictionCandidate.Create(immediate, onOverheatTx, Unit.Value)]
                    : [];
            }

            var minutes = remainingC / current.HeatingRateCPerMinute;
            var ticks = Math.Max(1L, (long)Math.Ceiling(minutes * TimeSpan.TicksPerMinute));
            var eta = now + TimeSpan.FromTicks(ticks);
            return eta > now && eta <= horizon
                ? [PredictionCandidate.Create(eta, onOverheatTx, Unit.Value)]
                : [];
        });

        // 7. 注册纯最终约束：温度物理下界与过热态零功率硬不变式。
        builder.RegisterConstraint("device-r31-safety-invariants", view =>
        {
            var d = view.Current.Read(deviceKey);
            if (d.TemperatureC < -273.15)
            {
                throw new InvalidOperationException("Device temperature fell below absolute zero.");
            }

            if (d.PowerPercent < 0.0 || d.PowerPercent > 100.0)
            {
                throw new InvalidOperationException($"Illegal PowerPercent: {d.PowerPercent}.");
            }

            if (d.RunMode == DeviceRunMode.Overheated && d.PowerPercent > 0.0)
            {
                throw new InvalidOperationException("Overheated device must maintain zero power output.");
            }
        });

        var runtime = builder.Build();
        return new DeviceControlR31Scenario(
            runtime,
            runtime.CreateClient(operatorPrincipal),
            runtime.CreateClient(observerPrincipal),
            deviceKey,
            onOverheatTx,
            onMaintenanceCompletedTx,
            startExportId,
            stopExportId,
            adjustPowerExportId,
            getTemperatureExportId);
    }
}
