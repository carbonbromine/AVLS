// ============================================================================
// 模块分层：Sample - 非人生设备控制参考控制台入口（Avls.DeviceSimulation）
// 文件职责：演示独立工业设备模拟的自主边界推进、预测过热保护、定时维护、可消费诊断
//           拒绝、磨损扩展插件以及 R31-L05（Case D）私有回调与动态可用性端到端闭环。
// ============================================================================

using Avls.DeviceSimulation;
using Avls.Kernel.Foundation.Primitives;
using static Avls.DeviceSimulation.DeviceWire;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;

// 1. 运行 L06 工业设备热控 + 磨损插件参考闭环（完全零 Life Core / Hosting 引用）。
using (var scenario = DeviceSimulationFactory.Create(enableWearExtension: true))
{
    var runtime = scenario.Runtime;
    var start = runtime.Now;

    runtime.Schedule(scenario.OperatorClient, scenario.MaintenanceTx, Empty, start + TimeSpan.FromMinutes(30));
    runtime.Schedule(
        scenario.OperatorClient,
        scenario.DiagnosticTx,
        Encode(new DiagnosticCommandArgs(ExpectedMaxTemperatureC: 60.0, DiagnosticTag: "pre-maint")),
        start + TimeSpan.FromMinutes(25));

    var receipt = runtime.AdvanceTo(start + TimeSpan.FromMinutes(60));
    var snap = runtime.GetSnapshot();
    var thermal = ReadThermalState(snap.Read(scenario.ThermalKey));
    var power = ReadPowerSupplyState(snap.Read(scenario.PowerKey));
    var ctrl = ReadControllerState(snap.Read(scenario.ControllerKey));
    var wearText = scenario.WearKey is StateHandle wearKey
        ? $"{ReadWearExtensionState(snap.Read(wearKey)).WearUnits:F1} (Alerts={ReadWearExtensionState(snap.Read(wearKey)).AlertsTriggered})"
        : "n/a";

    Console.WriteLine(
        $"[Avls.DeviceSimulation:L06] Stop={receipt.StopReason}, Now={TimeSpan.FromTicks(snap.Now.Ticks)}, Rev={snap.Revision}, " +
        $"Commits={receipt.Commits.Count}, Temp={thermal.TemperatureC:F1}C, Mode={ctrl.Mode}, " +
        $"Power={power.AllocatedWatts:F0}/{power.AvailableWatts:F0}W, Processed={ctrl.ProcessedUnits:F1}, " +
        $"Maint={ctrl.MaintenanceCycles}, Wear={wearText}");
}

// 2. 运行 R31-L05（Case D）：私有过热/维护回调隔离 + 动态可用性自动隐藏与恢复 + 双主体授权边界。
using (var caseD = DeviceControlR31Factory.Create(startRunning: true))
{
    var runtime = caseD.Runtime;
    var start = runtime.Now;
    var adjustPayload = Encode(new AdjustPowerArgs(75));

    var beforeOverheatCatalog = caseD.OperatorClient.Discover();
    var observerCatalog = caseD.ObserverClient.Discover();
    runtime.Schedule(caseD.OperatorClient, caseD.AdjustPowerHandle, adjustPayload, start + TimeSpan.FromMinutes(15));

    // 推进至 T+12m：T+10m 私有 OnOverheat 触发，device.adjust_power 自动隐藏。
    runtime.AdvanceTo(start + TimeSpan.FromMinutes(12));
    var overheatedCatalog = caseD.OperatorClient.Discover();

    // 推进至 T+22m：T+15m 定时调功率干净消费拒绝，T+20m 私有 OnMaintenanceCompleted 恢复运行并重现同一 Handle。
    var advRecover = runtime.AdvanceTo(start + TimeSpan.FromMinutes(22));
    var recoveredCatalog = caseD.OperatorClient.Discover();
    var tempQuery = caseD.ObserverClient.Query(caseD.GetTemperatureHandle, Empty);

    Console.WriteLine(
        $"[Avls.DeviceSimulation:CaseD] OperatorExports(Run={beforeOverheatCatalog.Exports.Count}, Overheated={overheatedCatalog.Exports.Count}, Recovered={recoveredCatalog.Exports.Count}), " +
        $"ObserverExports={observerCatalog.Exports.Count}, QueryStatus={tempQuery.Status}, " +
        $"RejectedScheduled={advRecover.Commits.Count(c => c.Source == Avls.Kernel.Foundation.Transactions.CommitSource.RejectionSettlement)}");
}
