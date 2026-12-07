// ============================================================================
// 模块分层：Sample - 非人生设备控制参考控制台入口（Avls.DeviceSimulation）
// 文件职责：演示独立工业设备模拟的自主边界推进、预测过热保护、定时维护、可消费诊断
//           拒绝及可选磨损扩展插件的端到端运行闭环。
// ============================================================================

using Avls.DeviceSimulation;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Execution;

using var scenario = DeviceSimulationFactory.Create(enableWearExtension: true);
var runtime = scenario.Runtime;
var start = runtime.Now;

// 1. 安排 08:30 例行维护，并在 08:25 安排一条低温窗口诊断命令（届时过热将触发 Consumable 拒绝）。
runtime.Schedule(scenario.MaintenanceTx, Unit.Value, start + TimeSpan.FromMinutes(30));
runtime.Schedule(
    scenario.DiagnosticTx,
    new DiagnosticCommandArgs(ExpectedMaxTemperatureC: 60.0, DiagnosticTag: "pre-maint"),
    start + TimeSpan.FromMinutes(25));

// 2. 推进至 09:00：期间经过磨损限制预测、08:20 过热预测边界、08:25 诊断拒绝消费、08:30 维护恢复。
var receipt = runtime.AdvanceTo(start + TimeSpan.FromMinutes(60));
var snap = runtime.GetSnapshot();
var thermal = snap.Read(scenario.ThermalKey);
var power = snap.Read(scenario.PowerKey);
var ctrl = snap.Read(scenario.ControllerKey);
var wear = snap.Read(scenario.WearKey!.Value);

Console.WriteLine(
    $"[Avls.DeviceSimulation] Stop={receipt.StopReason}, Now={TimeSpan.FromTicks(snap.Now.Ticks)}, Rev={snap.Revision}, " +
    $"Commits={receipt.Commits.Count}, Temp={thermal.TemperatureC:F1}C, Mode={ctrl.Mode}, " +
    $"Power={power.AllocatedWatts:F0}/{power.AvailableWatts:F0}W, Processed={ctrl.ProcessedUnits:F1}, " +
    $"Maint={ctrl.MaintenanceCycles}, Wear={wear.WearUnits:F1} (Alerts={wear.AlertsTriggered})");
