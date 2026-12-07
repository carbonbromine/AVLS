// ============================================================================
// 模块分层：Sample - 非人生设备控制参考模型（Avls.DeviceSimulation）
// 文件职责：构建完全不引用任何人生/认知概念的工业设备物理与控制模拟装配器，
//           验证 Avls.Kernel 的语义失明性、正区间演化、阈值预测、联合 Invoke 约束与可扩展性。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.Kernel.Runtime.Scheduling;

namespace Avls.DeviceSimulation;

/// <summary>
/// 表示工业设备控制器的当前运行模式。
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
/// 封装已装配完毕的设备模拟运行时及全部公开状态键与事务句柄，供控制台示例与验收测试直接驱动。
/// </summary>
public sealed class DeviceSimulationScenario : IDisposable
{
    internal DeviceSimulationScenario(
        KernelRuntime runtime,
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

    /// <summary>获取热力学状态键。</summary>
    public StateKey<ThermalState> ThermalKey { get; }

    /// <summary>获取供电状态键。</summary>
    public StateKey<PowerSupplyState> PowerKey { get; }

    /// <summary>获取控制器状态键。</summary>
    public StateKey<ControllerState> ControllerKey { get; }

    /// <summary>获取可选磨损扩展状态键；未启用扩展时为 <see langword="null"/>。</summary>
    public StateKey<WearExtensionState>? WearKey { get; }

    /// <summary>获取过热保护边界事务句柄。</summary>
    public TransactionHandle<Unit, Unit> OverheatProtectionTx { get; }

    /// <summary>获取例行维护事务句柄。</summary>
    public TransactionHandle<Unit, Unit> MaintenanceTx { get; }

    /// <summary>获取可消费拒绝语义的诊断指令事务句柄。</summary>
    public TransactionHandle<DiagnosticCommandArgs, string> DiagnosticTx { get; }

    /// <summary>获取外部注入功率突波的立即执行事务句柄。</summary>
    public TransactionHandle<double, Unit> ExternalLoadSurgeTx { get; }

    /// <summary>释放底层运行实例资源。</summary>
    public void Dispose() => Runtime.Dispose();
}

/// <summary>
/// 提供独立非人生设备模拟场景的静态装配工厂，完全只依赖 <c>Avls.Kernel</c>。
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

        // 1. 注册彼此独立的设备子系统权威所有者，零引用任何 Life Core 或人类行为概念。
        var thermalOwner = builder.RegisterOwner(new NamespaceId("device.thermal"), new SymbolName("sensor"));
        var powerOwner = builder.RegisterOwner(new NamespaceId("device.power"), new SymbolName("supply"));
        var controllerOwner = builder.RegisterOwner(new NamespaceId("device.control"), new SymbolName("plc"));
        var maintenanceOwner = builder.RegisterOwner(new NamespaceId("device.maintenance"), new SymbolName("scheduler"));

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

        // 2. 注册子系统协作事务：供电上限收紧时同步经 Invoke 重算控制器分配，保证单根提交原子合法。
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

        var coolThermalTx = builder.RegisterTransaction<double>(
            thermalOwner,
            new NamespaceId("device.thermal"),
            new SymbolName("set-cooling"),
            (ctx, nextRate) =>
            {
                var thermal = ctx.Read(thermalKey);
                ctx.Write(thermalKey, thermal with
                {
                    HeatingRateCPerMinute = nextRate,
                    IsOverheated = nextRate < 0.0
                });
            },
            TransactionPermissions.InternalInvokable);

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

                // 触发过热保护：先标记进入冷却速率，再联合调用供电上限与控制器降频，一并原子提交。
                ctx.Write(thermalKey, thermal with
                {
                    HeatingRateCPerMinute = -1.5,
                    IsOverheated = true
                });
                ctx.Invoke(applyPowerCapTx, 300.0);
            },
            TransactionPermissions.Predictable | TransactionPermissions.ExternalExecutable);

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
        return new DeviceSimulationScenario(
            runtime,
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
