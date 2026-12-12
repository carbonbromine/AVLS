// ============================================================================
// 模块分层：Sample - 非人生设备控制参考模型（Avls.DeviceSimulation）
// 文件职责：构建完全不引用任何人生、认知或宿主程序集的工业设备物理与控制模拟装配器，
//           同时覆盖 L06 热控/供电/磨损闭环与 R31-L05（Case D）私有回调隔离、动态可用性
//           及双外部主体权限隔离验证场景。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using static Avls.DeviceSimulation.DeviceWire;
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
        StateHandle thermalKey,
        StateHandle powerKey,
        StateHandle controllerKey,
        StateHandle? wearKey,
        TransactionHandle overheatProtectionTx,
        TransactionHandle maintenanceTx,
        TransactionHandle diagnosticTx,
        TransactionHandle externalLoadSurgeTx)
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
    public StateHandle ThermalKey { get; }

    /// <summary>获取供电状态键。</summary>
    public StateHandle PowerKey { get; }

    /// <summary>获取控制器状态键。</summary>
    public StateHandle ControllerKey { get; }

    /// <summary>获取可选磨损扩展状态键；未启用扩展时为 <see langword="null"/>。</summary>
    public StateHandle? WearKey { get; }

    /// <summary>获取私有过热保护预测事务句柄（未对外导出，仅限热力学所有者自主预测）。</summary>
    public TransactionHandle OverheatProtectionTx { get; }

    /// <summary>获取已导出的例行维护事务句柄。</summary>
    public TransactionHandle MaintenanceTx { get; }

    /// <summary>获取已导出且采用可消费拒绝语义的诊断指令事务句柄。</summary>
    public TransactionHandle DiagnosticTx { get; }

    /// <summary>获取已导出的外部注入功率突波事务句柄。</summary>
    public TransactionHandle ExternalLoadSurgeTx { get; }

    /// <summary>释放底层运行实例资源。</summary>
    public void Dispose() => Runtime.Dispose();
}

/// <summary>
/// 提供 L06 独立非人生设备模拟场景的静态装配工厂，完全只依赖 <c>Avls.Kernel</c>。
/// </summary>
public static class DeviceSimulationFactory
{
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
            Encode(new ThermalState(
                TemperatureC: 40.0,
                HeatingRateCPerMinute: 2.0,
                OverheatThresholdC: 80.0,
                IsOverheated: false)), new(Valid(ReadThermalState)));

        var powerKey = builder.RegisterState(
            powerOwner,
            new SymbolName("state"),
            Encode(new PowerSupplyState(
                NominalWatts: 1000.0,
                AvailableWatts: 1000.0,
                AllocatedWatts: 800.0)), new(Valid(ReadPowerSupplyState)));

        var controllerKey = builder.RegisterState(
            controllerOwner,
            new SymbolName("state"),
            Encode(new ControllerState(
                Mode: DeviceOperatingMode.Processing,
                RequestedWatts: 800.0,
                ProcessedUnits: 0.0,
                MaintenanceCycles: 0)), new(Valid(ReadControllerState)));

        // 2. 注册并按最小权限显式导出跨所有者协作事务，保证 R3.1 显式导出与静态授权边界。
        builder.GrantRead(controllerKey, powerOwner);
        builder.GrantRead(thermalKey, controllerOwner);
        builder.GrantRead(powerKey, controllerOwner);

        var rebalanceControllerTx = builder.RegisterTransaction(
            controllerOwner,
            new NamespaceId("device.control"),
            new SymbolName("rebalance"),
            (ctx, input) =>
            {
                var availableWatts = Scalar(input);
                var ctrl = ReadControllerState(ctx.Read(controllerKey));
                var nextMode = ctrl.Mode;
                if (availableWatts < ctrl.RequestedWatts && ctrl.Mode == DeviceOperatingMode.Processing)
                {
                    nextMode = DeviceOperatingMode.Cooling;
                }
                else if (availableWatts >= ctrl.RequestedWatts && ctrl.Mode == DeviceOperatingMode.Cooling)
                {
                    nextMode = DeviceOperatingMode.Processing;
                }

                ctx.Write(controllerKey, Encode(ctrl with { Mode = nextMode }));
                return Empty;
            },
            TransactionPermissions.InternalInvokable,
            new(RejectionPolicy.MustSucceed, Valid(Scalar), IsEmpty));

        builder.Export(rebalanceControllerTx, new());
        builder.GrantAccess(rebalanceControllerTx, CallerPrincipal.FromOwner(powerOwner), CapabilityAccessModes.Invoke);

        var applyPowerCapTx = builder.RegisterTransaction(
            powerOwner,
            new NamespaceId("device.power"),
            new SymbolName("apply-cap"),
            (ctx, input) =>
            {
                var newCapWatts = Scalar(input);
                var power = ReadPowerSupplyState(ctx.Read(powerKey));
                var ctrl = ReadControllerState(ctx.Read(controllerKey));
                var clampedAvailable = Math.Clamp(newCapWatts, 0.0, power.NominalWatts);
                var nextAllocated = Math.Min(ctrl.RequestedWatts, clampedAvailable);
                ctx.Write(powerKey, Encode(power with { AvailableWatts = clampedAvailable, AllocatedWatts = nextAllocated }));
                Require(ctx.Invoke(rebalanceControllerTx, Encode(clampedAvailable)), ctx);
                return Empty;
            },
            TransactionPermissions.InternalInvokable,
            new(RejectionPolicy.MustSucceed, Valid(Scalar), IsEmpty));

        builder.Export(applyPowerCapTx, new());
        builder.GrantAccess(applyPowerCapTx, CallerPrincipal.FromOwner(thermalOwner), CapabilityAccessModes.Invoke);
        builder.GrantAccess(applyPowerCapTx, CallerPrincipal.FromOwner(maintenanceOwner), CapabilityAccessModes.Invoke);

        // 过热保护为热力学子系统私有预测回调，永不对外导出。
        var overheatProtectionTx = builder.RegisterTransaction(
            thermalOwner,
            new NamespaceId("device.thermal"),
            new SymbolName("overheat-trip"),
            (ctx, _) =>
            {
                var thermal = ReadThermalState(ctx.Read(thermalKey));
                if (thermal.IsOverheated || thermal.TemperatureC < thermal.OverheatThresholdC - 1e-6)
                {
                    return Empty;
                }

                ctx.Write(thermalKey, Encode(thermal with
                {
                    HeatingRateCPerMinute = -1.5,
                    IsOverheated = true
                }));
                Require(ctx.Invoke(applyPowerCapTx, Encode(300.0)), ctx);
                return Empty;
            },
            TransactionPermissions.Predictable,
            new(RejectionPolicy.MustSucceed, IsEmpty, IsEmpty));

        var resetThermalTx = builder.RegisterTransaction(
            thermalOwner,
            new NamespaceId("device.thermal"),
            new SymbolName("reset-nominal"),
            (ctx, input) =>
            {
                var nominalRate = Scalar(input);
                var thermal = ReadThermalState(ctx.Read(thermalKey));
                ctx.Write(thermalKey, Encode(thermal with
                {
                    TemperatureC = Math.Min(thermal.TemperatureC, 45.0),
                    HeatingRateCPerMinute = nominalRate,
                    IsOverheated = false
                }));
                return Empty;
            },
            TransactionPermissions.InternalInvokable,
            new(RejectionPolicy.MustSucceed, Valid(Scalar), IsEmpty));

        builder.Export(resetThermalTx, new());
        builder.GrantAccess(resetThermalTx, CallerPrincipal.FromOwner(maintenanceOwner), CapabilityAccessModes.Invoke);

        var recordMaintenanceTx = builder.RegisterTransaction(
            controllerOwner,
            new NamespaceId("device.control"),
            new SymbolName("record-maintenance"),
            (ctx, _) =>
            {
                var ctrl = ReadControllerState(ctx.Read(controllerKey));
                ctx.Write(controllerKey, Encode(ctrl with
                {
                    Mode = DeviceOperatingMode.Processing,
                    MaintenanceCycles = ctrl.MaintenanceCycles + 1
                }));
                return Empty;
            },
            TransactionPermissions.InternalInvokable,
            new(RejectionPolicy.MustSucceed, IsEmpty, IsEmpty));

        builder.Export(recordMaintenanceTx, new());
        builder.GrantAccess(recordMaintenanceTx, CallerPrincipal.FromOwner(maintenanceOwner), CapabilityAccessModes.Invoke);

        var maintenanceTx = builder.RegisterTransaction(
            maintenanceOwner,
            new NamespaceId("device.maintenance"),
            new SymbolName("execute"),
            (ctx, _) =>
            {
                Require(ctx.Invoke(resetThermalTx, Encode(1.0)), ctx);
                Require(ctx.Invoke(applyPowerCapTx, Encode(1000.0)), ctx);
                Require(ctx.Invoke(recordMaintenanceTx, Empty), ctx);
                return Empty;
            },
            TransactionPermissions.Schedulable | TransactionPermissions.ExternalExecutable,
            new(RejectionPolicy.MustSucceed, IsEmpty, IsEmpty));

        builder.Export(maintenanceTx, new());
        builder.GrantAccess(maintenanceTx, CallerPrincipal.FromExternal(operatorPrincipal), CapabilityAccessModes.Execute | CapabilityAccessModes.Schedule);

        // 3. 演示 Consumable 拒绝语义：若诊断执行时刻温度超出命令允许上限，干净拒绝并消费工作项。
        var diagnosticTx = builder.RegisterTransaction(
            controllerOwner,
            new NamespaceId("device.control"),
            new SymbolName("diagnostic"),
            (ctx, input) =>
            {
                var cmd = ReadDiagnosticCommandArgs(input);
                var thermal = ReadThermalState(ctx.Read(thermalKey));
                if (thermal.TemperatureC > cmd.ExpectedMaxTemperatureC)
                {
                    ctx.Reject(
                        "temp-out-of-window",
                        $"Temperature {thermal.TemperatureC:F1}C exceeds diagnostic window {cmd.ExpectedMaxTemperatureC:F1}C.");
                }

                return Pack(w => w.Write($"diag-ok:{cmd.DiagnosticTag}@{thermal.TemperatureC:F1}C"));
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable,
            new(RejectionPolicy.Consumable, v => Valid(ReadDiagnosticCommandArgs)(v) && ReadDiagnosticCommandArgs(v).DiagnosticTag.Length is >= 1 and <= 64, Valid(Text)));

        builder.Export(diagnosticTx, new());
        builder.GrantAccess(diagnosticTx, CallerPrincipal.FromExternal(operatorPrincipal), CapabilityAccessModes.Execute | CapabilityAccessModes.Schedule);

        // 4. 演示外部突波事件（Execute）：强制收紧供电上限，直接触发同草稿联合降级。
        var externalLoadSurgeTx = builder.RegisterTransaction(
            powerOwner,
            new NamespaceId("device.power"),
            new SymbolName("external-cap-drop"),
            (ctx, input) =>
            {
                var capWatts = Scalar(input);
                Require(ctx.Invoke(applyPowerCapTx, Encode(capWatts)), ctx);
                return Empty;
            },
            TransactionPermissions.ExternalExecutable,
            new(RejectionPolicy.MustSucceed, Valid(Scalar), IsEmpty));

        builder.Export(externalLoadSurgeTx, new());
        builder.GrantAccess(externalLoadSurgeTx, CallerPrincipal.FromExternal(operatorPrincipal), CapabilityAccessModes.Execute);

        // 5. 注册正时间区间演化：严格基于 Before 状态积分，避免边界末端事件倒算过去区间。
        builder.RegisterEvolution(thermalOwner, (ctx, interval) =>
        {
            var before = ReadThermalState(ctx.ReadBefore(thermalKey));
            var minutes = interval.Duration.TotalMinutes;
            var nextTemp = Math.Max(20.0, before.TemperatureC + before.HeatingRateCPerMinute * minutes);
            ctx.Write(thermalKey, Encode(before with { TemperatureC = nextTemp }));
        });

        builder.RegisterEvolution(controllerOwner, (ctx, interval) =>
        {
            var beforeCtrl = ReadControllerState(ctx.ReadBefore(controllerKey));
            var beforePower = ReadPowerSupplyState(ctx.ReadBefore(powerKey));
            var minutes = interval.Duration.TotalMinutes;
            var throughputFactor = beforePower.AllocatedWatts / 1000.0;
            ctx.Write(controllerKey, Encode(beforeCtrl with
            {
                ProcessedUnits = beforeCtrl.ProcessedUnits + throughputFactor * 10.0 * minutes
            }));
        });

        // 6. 注册纯边界预测器：仅基于当前已提交根计算距离过热临界点的精确到达时刻。
        builder.RegisterPrediction(thermalOwner, (state, now, horizon) =>
        {
            var thermal = ReadThermalState(state.Read(thermalKey));
            if (thermal.IsOverheated || thermal.HeatingRateCPerMinute <= 0.0)
            {
                return [];
            }

            var remainingC = thermal.OverheatThresholdC - thermal.TemperatureC;
            if (remainingC <= 0.0)
            {
                var immediateNext = now + TimeSpan.FromTicks(1);
                return immediateNext <= horizon
                    ? [PredictionCandidate.Create(immediateNext, overheatProtectionTx, Empty)]
                    : [];
            }

            var minutesToThreshold = remainingC / thermal.HeatingRateCPerMinute;
            var ticks = Math.Max(1L, (long)Math.Ceiling(minutesToThreshold * TimeSpan.TicksPerMinute));
            var eta = now + TimeSpan.FromTicks(ticks);
            return eta > now && eta <= horizon
                ? [PredictionCandidate.Create(eta, overheatProtectionTx, Empty)]
                : [];
        });

        // 7. 可选独立磨损扩展插件：不改写任何既有子系统分支，即可独立演化、预测并参与供电降额。
        StateHandle? wearKey = null;
        if (enableWearExtension)
        {
            var wearOwner = builder.RegisterOwner(new NamespaceId("device.wear"), new SymbolName("monitor"));
            builder.GrantAccess(applyPowerCapTx, CallerPrincipal.FromOwner(wearOwner), CapabilityAccessModes.Invoke);

            builder.GrantRead(powerKey, wearOwner);
            wearKey = builder.RegisterState(
                wearOwner,
                new SymbolName("state"),
                Encode(new WearExtensionState(WearUnits: 0.0, WearThreshold: 50.0, AlertsTriggered: 0)), new(Valid(ReadWearExtensionState)));

            var wearAlertTx = builder.RegisterTransaction(
                wearOwner,
                new NamespaceId("device.wear"),
                new SymbolName("wear-limit"),
                (ctx, _) =>
                {
                    var wear = ReadWearExtensionState(ctx.Read(wearKey.Value));
                    if (wear.AlertsTriggered > 0)
                    {
                        return Empty;
                    }

                    ctx.Write(wearKey.Value, Encode(wear with { AlertsTriggered = wear.AlertsTriggered + 1 }));
                    Require(ctx.Invoke(applyPowerCapTx, Encode(500.0)), ctx);
                    return Empty;
                },
                TransactionPermissions.Predictable,
                new(RejectionPolicy.MustSucceed, IsEmpty, IsEmpty));

            builder.RegisterEvolution(wearOwner, (ctx, interval) =>
            {
                var beforeWear = ReadWearExtensionState(ctx.ReadBefore(wearKey.Value));
                var beforePower = ReadPowerSupplyState(ctx.ReadBefore(powerKey));
                var delta = (beforePower.AllocatedWatts / 100.0) * interval.Duration.TotalMinutes;
                ctx.Write(wearKey.Value, Encode(beforeWear with { WearUnits = beforeWear.WearUnits + delta }));
            });

            builder.RegisterPrediction(wearOwner, (state, now, horizon) =>
            {
                var wear = ReadWearExtensionState(state.Read(wearKey.Value));
                var power = ReadPowerSupplyState(state.Read(powerKey));
                var ratePerMinute = power.AllocatedWatts / 100.0;
                if (wear.AlertsTriggered > 0 || ratePerMinute <= 0.0 || wear.WearUnits >= wear.WearThreshold)
                {
                    return [];
                }

                var minutes = (wear.WearThreshold - wear.WearUnits) / ratePerMinute;
                var ticks = Math.Max(1L, (long)Math.Ceiling(minutes * TimeSpan.TicksPerMinute));
                var eta = now + TimeSpan.FromTicks(ticks);
                return eta > now && eta <= horizon
                    ? [PredictionCandidate.Create(eta, wearAlertTx, Empty)]
                    : [];
            });
        }

        // 8. 注册纯最终约束：无论经历多少次联合修改，实际分配功率绝不能超越可用上限。
        builder.RegisterConstraint("power-allocation-within-available", view =>
        {
            var power = ReadPowerSupplyState(view.Current.Read(powerKey));
            var thermal = ReadThermalState(view.Current.Read(thermalKey));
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
/// 表示公共命令 <c>device.adjust_power</c> 的二进制输入参数。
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
        StateHandle deviceKey,
        TransactionHandle onOverheatPrivateTx,
        TransactionHandle onMaintenanceCompletedPrivateTx,
        TransactionHandle startDeviceHandle,
        TransactionHandle stopDeviceHandle,
        TransactionHandle adjustPowerHandle,
        QueryHandle getTemperatureHandle)
    {
        Runtime = runtime;
        OperatorClient = operatorClient;
        ObserverClient = observerClient;
        DeviceKey = deviceKey;
        OnOverheatPrivateTx = onOverheatPrivateTx;
        OnMaintenanceCompletedPrivateTx = onMaintenanceCompletedPrivateTx;
        StartDeviceHandle = startDeviceHandle;
        StopDeviceHandle = stopDeviceHandle;
        AdjustPowerHandle = adjustPowerHandle;
        GetTemperatureHandle = getTemperatureHandle;
    }

    /// <summary>获取受测内核运行实例。</summary>
    public KernelRuntime Runtime { get; }

    /// <summary>获取已授权外部操作员客户端（具备命令执行/调度与温度查询权限）。</summary>
    public RuntimeClient OperatorClient { get; }

    /// <summary>获取只读观测者外部客户端（仅具备 <c>device.get_temperature</c> 查询权限，无任何命令权限）。</summary>
    public RuntimeClient ObserverClient { get; }

    /// <summary>获取设备权威状态键。</summary>
    public StateHandle DeviceKey { get; }

    /// <summary>获取私有过热预测回调句柄（永不导出，供外部越权防御反例验证）。</summary>
    public TransactionHandle OnOverheatPrivateTx { get; }

    /// <summary>获取私有维护完成调度回调句柄（永不导出，供外部越权防御反例验证）。</summary>
    public TransactionHandle OnMaintenanceCompletedPrivateTx { get; }

    /// <summary>获取公共命令 <c>device.start</c> 的稳定能力句柄。</summary>
    public TransactionHandle StartDeviceHandle { get; }

    /// <summary>获取公共命令 <c>device.stop</c> 的稳定能力句柄。</summary>
    public TransactionHandle StopDeviceHandle { get; }

    /// <summary>获取公共命令 <c>device.adjust_power</c> 的稳定能力句柄。</summary>
    public TransactionHandle AdjustPowerHandle { get; }

    /// <summary>获取公共只读查询 <c>device.get_temperature</c> 的稳定能力句柄。</summary>
    public QueryHandle GetTemperatureHandle { get; }

    /// <summary>释放底层运行实例资源。</summary>
    public void Dispose() => Runtime.Dispose();
}

/// <summary>
/// 构造 R31-L05（Case D）非人生设备模拟场景的静态装配工厂，完全只依赖 <c>Avls.Kernel</c>。
/// </summary>
public static class DeviceControlR31Factory
{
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
            Encode(new DeviceControlState(
                TemperatureC: 40.0,
                HeatingRateCPerMinute: startRunning ? 4.0 : 0.0,
                OverheatThresholdC: 80.0,
                PowerPercent: startRunning ? 60.0 : 0.0,
                RunMode: startRunning ? DeviceRunMode.Running : DeviceRunMode.Stopped,
                MaintenanceState: DeviceMaintenanceState.None,
                OverheatCount: 0,
                MaintenanceCompletedCount: 0,
                AdjustPowerExecutions: 0)), new(Valid(ReadDeviceControlState)));

        // 2. 注册两条私有内部回调（OnMaintenanceCompleted 与 OnOverheat），绝不调用 ExportTransaction！
        var onMaintenanceCompletedTx = builder.RegisterTransaction(
            deviceOwner,
            new NamespaceId("device.r31.private"),
            new SymbolName("on-maintenance-completed"),
            (ctx, _) =>
            {
                var current = ReadDeviceControlState(ctx.Read(deviceKey));
                ctx.Write(deviceKey, Encode(current with
                {
                    TemperatureC = 40.0,
                    HeatingRateCPerMinute = 4.0,
                    PowerPercent = 50.0,
                    RunMode = DeviceRunMode.Running,
                    MaintenanceState = DeviceMaintenanceState.Completed,
                    MaintenanceCompletedCount = current.MaintenanceCompletedCount + 1
                }));
                return Empty;
            },
            TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, IsEmpty, IsEmpty));

        var onOverheatTx = builder.RegisterTransaction(
            deviceOwner,
            new NamespaceId("device.r31.private"),
            new SymbolName("on-overheat"),
            (ctx, _) =>
            {
                var current = ReadDeviceControlState(ctx.Read(deviceKey));
                if (current.RunMode != DeviceRunMode.Running || current.TemperatureC < current.OverheatThresholdC - 1e-6)
                {
                    return Empty;
                }

                // 过热触发后立即停功率进入维护冷却，并由设备自身安排 10 分钟后的私有维护恢复回调。
                ctx.Write(deviceKey, Encode(current with
                {
                    HeatingRateCPerMinute = -2.0,
                    PowerPercent = 0.0,
                    RunMode = DeviceRunMode.Overheated,
                    MaintenanceState = DeviceMaintenanceState.InProgress,
                    OverheatCount = current.OverheatCount + 1
                }));

                ctx.Schedule(onMaintenanceCompletedTx, Empty, ctx.Now + TimeSpan.FromMinutes(10));
                return Empty;
            },
            TransactionPermissions.Predictable,
            new(RejectionPolicy.MustSucceed, IsEmpty, IsEmpty));

        // 3. 注册并显式导出公共命令：device.start、device.stop、device.adjust_power。
        var startHandle = builder.RegisterTransaction(
            deviceOwner,
            new NamespaceId("device.r31.public"),
            new SymbolName("start"),
            (ctx, _) =>
            {
                var current = ReadDeviceControlState(ctx.Read(deviceKey));
                if (current.RunMode != DeviceRunMode.Stopped)
                {
                    ctx.Reject("DEVICE_NOT_STOPPED", $"Cannot start device in mode {current.RunMode}.");
                }

                ctx.Write(deviceKey, Encode(current with
                {
                    RunMode = DeviceRunMode.Running,
                    HeatingRateCPerMinute = 4.0,
                    PowerPercent = 60.0
                }));
                return Empty;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable,
            new(RejectionPolicy.Consumable, IsEmpty, IsEmpty));
        builder.Export(startHandle, new(Availability: (state, _) => ReadDeviceControlState(state.Read(deviceKey)).RunMode == DeviceRunMode.Stopped));

        var stopHandle = builder.RegisterTransaction(
            deviceOwner,
            new NamespaceId("device.r31.public"),
            new SymbolName("stop"),
            (ctx, _) =>
            {
                var current = ReadDeviceControlState(ctx.Read(deviceKey));
                if (current.RunMode != DeviceRunMode.Running)
                {
                    ctx.Reject("DEVICE_NOT_RUNNING", $"Cannot stop device in mode {current.RunMode}.");
                }

                ctx.Write(deviceKey, Encode(current with
                {
                    RunMode = DeviceRunMode.Stopped,
                    HeatingRateCPerMinute = 0.0,
                    PowerPercent = 0.0
                }));
                return Empty;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable,
            new(RejectionPolicy.Consumable, IsEmpty, IsEmpty));
        builder.Export(stopHandle, new(Availability: (state, _) => ReadDeviceControlState(state.Read(deviceKey)).RunMode == DeviceRunMode.Running));

        var adjustPowerHandle = builder.RegisterTransaction(
            deviceOwner,
            new NamespaceId("device.r31.public"),
            new SymbolName("adjust_power"),
            (ctx, input) =>
            {
                var args = ReadAdjustPowerArgs(input);
                var current = ReadDeviceControlState(ctx.Read(deviceKey));
                if (current.RunMode != DeviceRunMode.Running)
                {
                    ctx.Reject("DEVICE_NOT_ADJUSTABLE", $"Cannot adjust power when device mode is {current.RunMode}.");
                }

                ctx.Write(deviceKey, Encode(current with
                {
                    PowerPercent = args.TargetPowerPercent,
                    AdjustPowerExecutions = current.AdjustPowerExecutions + 1
                }));
                return Encode(args.TargetPowerPercent);
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable | TransactionPermissions.Schedulable,
            new(RejectionPolicy.Consumable, v => Valid(ReadAdjustPowerArgs)(v) && ReadAdjustPowerArgs(v).TargetPowerPercent is >= 0 and <= 100, Valid(Scalar)));
        builder.Export(adjustPowerHandle, new(Availability: (state, _) => ReadDeviceControlState(state.Read(deviceKey)).RunMode == DeviceRunMode.Running));

        // 4. 注册并导出只读查询 device.get_temperature。
        var getTemperatureHandle = builder.RegisterQuery(
            deviceOwner,
            new NamespaceId("device.r31.public"),
            new SymbolName("get_temperature"),
            (ctx, _) =>
            {
                var d = ReadDeviceControlState(ctx.Read(deviceKey));
                return Encode(new DeviceTemperatureReading(
                    d.TemperatureC,
                    d.RunMode,
                    d.PowerPercent,
                    d.MaintenanceState,
                    d.OverheatCount,
                    d.MaintenanceCompletedCount));
            },
            new QueryRegistrationOptions(IsEmpty, Valid(ReadDeviceTemperatureReading)));
        builder.Export(getTemperatureHandle, new());

        // 5. 装配期精确授予双外部主体权限：Operator 获授命令执行/调度与查询；Observer 仅获授只读查询。
        builder.GrantAccess(startHandle, CallerPrincipal.FromExternal(operatorPrincipal), CapabilityAccessModes.Execute);
        builder.GrantAccess(stopHandle, CallerPrincipal.FromExternal(operatorPrincipal), CapabilityAccessModes.Execute);
        builder.GrantAccess(adjustPowerHandle, CallerPrincipal.FromExternal(operatorPrincipal), CapabilityAccessModes.Execute | CapabilityAccessModes.Schedule);
        builder.GrantAccess(getTemperatureHandle, CallerPrincipal.FromExternal(operatorPrincipal), CapabilityAccessModes.Query);

        builder.GrantAccess(getTemperatureHandle, CallerPrincipal.FromExternal(observerPrincipal), CapabilityAccessModes.Query);

        // 6. 注册基于 Before 的温度正区间演化与私有过热阈值预测器。
        builder.RegisterEvolution(deviceOwner, (ctx, interval) =>
        {
            var before = ReadDeviceControlState(ctx.ReadBefore(deviceKey));
            if (Math.Abs(before.HeatingRateCPerMinute) < 1e-12)
            {
                return;
            }

            var nextTemp = Math.Max(20.0, before.TemperatureC + before.HeatingRateCPerMinute * interval.Duration.TotalMinutes);
            ctx.Write(deviceKey, Encode(before with { TemperatureC = nextTemp }));
        });

        builder.RegisterPrediction(deviceOwner, (state, now, horizon) =>
        {
            var current = ReadDeviceControlState(state.Read(deviceKey));
            if (current.RunMode != DeviceRunMode.Running || current.HeatingRateCPerMinute <= 0.0)
            {
                return [];
            }

            var remainingC = current.OverheatThresholdC - current.TemperatureC;
            if (remainingC <= 0.0)
            {
                var immediate = now + TimeSpan.FromTicks(1);
                return immediate <= horizon
                    ? [PredictionCandidate.Create(immediate, onOverheatTx, Empty)]
                    : [];
            }

            var minutes = remainingC / current.HeatingRateCPerMinute;
            var ticks = Math.Max(1L, (long)Math.Ceiling(minutes * TimeSpan.TicksPerMinute));
            var eta = now + TimeSpan.FromTicks(ticks);
            return eta > now && eta <= horizon
                ? [PredictionCandidate.Create(eta, onOverheatTx, Empty)]
                : [];
        });

        // 7. 注册纯最终约束：温度物理下界与过热态零功率硬不变式。
        builder.RegisterConstraint("device-r31-safety-invariants", view =>
        {
            var d = ReadDeviceControlState(view.Current.Read(deviceKey));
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
            startHandle,
            stopHandle,
            adjustPowerHandle,
            getTemperatureHandle);
    }
}
