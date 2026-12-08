// ============================================================================
// 模块分层：Test - L06 与 R31-L05（Case D）非人生设备控制验收测试（Avls.Kernel.Tests.Acceptance）
// 文件职责：通过 KernelRuntime 与 BoundedKernelHost 驱动 Avls.DeviceSimulation，验证 L06
//           自主热控/供电/磨损扩展闭环与 R31-L05（Case D）私有回调隔离、动态可用性演进、
//           定时任务过时消费拒绝及双外部主体权限隔离，并核查零 Life Core/Hosting 依赖。
// ============================================================================

using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using Avls.DeviceSimulation;
using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;

namespace Avls.Kernel.Tests.Acceptance;

/// <summary>
/// 针对 <c>Avls.DeviceSimulation</c> 的 L06 与 R31-L05（Case D）非人生设备模拟端到端验收测试套件。
/// </summary>
public sealed class DeviceSimulationAcceptanceTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Avls.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing Avls.sln.");
    }

    /// <summary>
    /// L06（引用隔离自检）：验证 <c>Avls.DeviceSimulation</c> 工程文件与编译期程序集引用均只依赖
    /// <c>Avls.Kernel</c> 与 BCL，绝对不引用任何 Life Core、LLM 或宿主程序集。
    /// </summary>
    [Fact]
    public void L06_DeviceSimulationAssemblyAndProject_ShouldReferenceOnlyAvlsKernelAndBcl()
    {
        string repoRoot = FindRepoRoot();
        string csprojPath = Path.Combine(repoRoot, "samples", "Avls.DeviceSimulation", "Avls.DeviceSimulation.csproj");
        XDocument csproj = XDocument.Load(csprojPath);

        string[] projectRefs = csproj.Descendants("ProjectReference")
            .Select(e => e.Attribute("Include")?.Value ?? string.Empty)
            .ToArray();
        Assert.Single(projectRefs);
        Assert.EndsWith("Avls.Kernel.csproj", projectRefs[0], StringComparison.OrdinalIgnoreCase);
        Assert.Empty(csproj.Descendants("PackageReference"));

        Assembly devAssembly = typeof(DeviceSimulationFactory).Assembly;
        AssemblyName[] referenced = devAssembly.GetReferencedAssemblies();

        Assert.Contains(referenced, a => a.Name == "Avls.Kernel");
        Assert.DoesNotContain(referenced, a => a.Name is not null && a.Name.Contains("LifeCore", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referenced, a => a.Name is not null && a.Name.Contains("Hosting", StringComparison.OrdinalIgnoreCase));

        foreach (AssemblyName refAsm in referenced)
        {
            string name = refAsm.Name ?? string.Empty;
            bool isAllowed = name == "Avls.Kernel" ||
                             name == "System.Runtime" ||
                             name == "mscorlib" ||
                             name == "netstandard" ||
                             name.StartsWith("System.", StringComparison.Ordinal);
            Assert.True(isAllowed, $"Unexpected assembly reference in Avls.DeviceSimulation: {name}");
        }
    }

    /// <summary>
    /// L06（基础热控与功率约束闭环）：验证无磨损扩展时自主过热预测（08:20）、低温诊断迟到消费拒绝（08:25）、
    /// 例行维护恢复（08:30）以及经由宿主注入外部供电突波后的联合降频与硬上限约束。
    /// </summary>
    [Fact]
    public async Task L06_WithoutWearExtension_ShouldRunThermalPredictionConsumableDiagMaintenanceAndPowerCap()
    {
        var t0800 = new LogicalInstant(TimeSpan.FromHours(8).Ticks);
        using DeviceSimulationScenario scenario = DeviceSimulationFactory.Create(
            initialInstant: t0800,
            enableWearExtension: false);
        Assert.Null(scenario.WearKey);

        using var host = new BoundedKernelHost(scenario.Runtime, autoDrive: true);

        // 1. 安排 08:25 低温窗口诊断（此时已过热，必触发 Consumable 拒绝）与 08:30 例行维护。
        AdmissionReceipt diagSched = await host.SubmitScheduleAsync(
            scenario.OperatorClient,
            scenario.DiagnosticTx,
            new DiagnosticCommandArgs(ExpectedMaxTemperatureC: 60.0, DiagnosticTag: "pre-maint"),
            t0800 + TimeSpan.FromMinutes(25));
        AdmissionReceipt maintSched = await host.SubmitScheduleAsync(
            scenario.OperatorClient,
            scenario.MaintenanceTx,
            Unit.Value,
            t0800 + TimeSpan.FromMinutes(30));

        Assert.Equal(AdmissionStatus.Accepted, diagSched.Status);
        Assert.Equal(AdmissionStatus.Accepted, maintSched.Status);

        // 2. 推进至 08:22：08:20 自主过热保护应已触发（AvailableWatts=300，Cooling，IsOverheated=true）。
        AdvanceReceipt adv0822 = await host.AdvanceToAsync(t0800 + TimeSpan.FromMinutes(22));
        Assert.Equal(ExecutionStopReason.Completed, adv0822.StopReason);

        StateSnapshot snap0822 = host.GetSnapshot();
        Assert.True(snap0822.Read(scenario.ThermalKey).IsOverheated);
        Assert.Equal(300.0, snap0822.Read(scenario.PowerKey).AvailableWatts, precision: 6);
        Assert.Equal(300.0, snap0822.Read(scenario.PowerKey).AllocatedWatts, precision: 6);
        Assert.Equal(DeviceOperatingMode.Cooling, snap0822.Read(scenario.ControllerKey).Mode);

        // 3. 推进至 09:00：检查 08:25 RejectionSettlement 与 08:30 Maintenance 恢复。
        AdvanceReceipt adv0900 = await host.AdvanceToAsync(t0800 + TimeSpan.FromMinutes(60));
        Assert.Equal(ExecutionStopReason.Completed, adv0900.StopReason);
        Assert.Contains(adv0900.Commits, c => c.Source == CommitSource.RejectionSettlement && c.Rejection?.Code == "temp-out-of-window");

        StateSnapshot snap0900 = host.GetSnapshot();
        Assert.False(snap0900.Read(scenario.ThermalKey).IsOverheated);
        Assert.Equal(1, snap0900.Read(scenario.ControllerKey).MaintenanceCycles);
        Assert.Equal(DeviceOperatingMode.Processing, snap0900.Read(scenario.ControllerKey).Mode);
        Assert.Equal(1000.0, snap0900.Read(scenario.PowerKey).AvailableWatts, precision: 6);

        // 4. 外部 Execute 注入突发供电上限收紧至 500W，验证立即同步降级并遵守硬上限。
        ExecuteReceipt<Unit> surge = await host.SubmitExecuteAsync(scenario.OperatorClient, scenario.ExternalLoadSurgeTx, 500.0);
        Assert.Equal(ExecuteStatus.Committed, surge.Status);
        StateSnapshot snapSurge = host.GetSnapshot();
        Assert.Equal(500.0, snapSurge.Read(scenario.PowerKey).AvailableWatts, precision: 6);
        Assert.Equal(500.0, snapSurge.Read(scenario.PowerKey).AllocatedWatts, precision: 6);
        Assert.Equal(DeviceOperatingMode.Cooling, snapSurge.Read(scenario.ControllerKey).Mode);

        await host.CloseAsync();
    }

    /// <summary>
    /// L06（独立磨损扩展插件）：验证开启磨损扩展后，在零改写既有热控与维护分支前提下，
    /// 磨损子系统独立完成正区间累积并在阈值处自主预测触发 500W 降额。
    /// </summary>
    [Fact]
    public void L06_WithWearExtension_ShouldAutonomouslyTriggerWearLimitWithoutModifyingCoreLogic()
    {
        var t0800 = new LogicalInstant(TimeSpan.FromHours(8).Ticks);
        using DeviceSimulationScenario scenario = DeviceSimulationFactory.Create(
            initialInstant: t0800,
            enableWearExtension: true);
        Assert.NotNull(scenario.WearKey);

        // 初始 Power=800W => Wear rate = 8.0 units/min，阈值 50 => 在 08:06:15 (6.25 min) 触发磨损告警，降额至 500W。
        AdvanceReceipt adv = scenario.Runtime.AdvanceTo(t0800 + TimeSpan.FromMinutes(15));
        Assert.Equal(ExecutionStopReason.Completed, adv.StopReason);

        StateSnapshot snap = scenario.Runtime.GetSnapshot();
        WearExtensionState wear = snap.Read(scenario.WearKey.Value);
        PowerSupplyState power = snap.Read(scenario.PowerKey);
        ControllerState ctrl = snap.Read(scenario.ControllerKey);

        Assert.Equal(1, wear.AlertsTriggered);
        Assert.True(wear.WearUnits > 50.0);
        Assert.Equal(500.0, power.AvailableWatts, precision: 6);
        Assert.Equal(500.0, power.AllocatedWatts, precision: 6);
        Assert.Equal(DeviceOperatingMode.Cooling, ctrl.Mode);
    }

    /// <summary>
    /// R31-L05（Case D）：验证私有过热/维护回调永不导出、Operator 与 Observer 双外部主体严格权限隔离、
    /// 温度演化自动隐藏 <c>device.adjust_power</c>、过热后到达的已调度调功率干净消费拒绝，
    /// 以及维护恢复后同一 <see cref="ExportId"/> 重新开放且定义计数不变。
    /// </summary>
    [Fact]
    public async Task R31_L05_CaseD_DeviceDynamicAvailabilityPrivateCallbacksAndDualPrincipalIsolation_ShouldPass()
    {
        var t0800 = new LogicalInstant(TimeSpan.FromHours(8).Ticks);
        using DeviceControlR31Scenario scenario = DeviceControlR31Factory.Create(
            initialInstant: t0800,
            startRunning: false);

        int initialTxCount = scenario.Runtime.TransactionDefinitionCount;
        int initialQueryCount = scenario.Runtime.QueryDefinitionCount;
        int initialExportCount = scenario.Runtime.ExportCount;

        using var host = new BoundedKernelHost(scenario.Runtime, autoDrive: true);

        // 1. 停机初始态发现（零 Revision 递增）：Operator 可见 device.start 与 device.get_temperature，不可见 adjust_power 与私有回调。
        Revision revBeforeDiscover = host.GetSnapshot().Revision;
        CapabilityCatalogSnapshot opStoppedCatalog = scenario.OperatorClient.Discover();
        CapabilityCatalogSnapshot obsCatalog = scenario.ObserverClient.Discover();
        Assert.Equal(revBeforeDiscover, host.GetSnapshot().Revision);

        string[] opStoppedNames = opStoppedCatalog.Exports.Select(e => e.Name).ToArray();
        Assert.Contains("device.start", opStoppedNames);
        Assert.Contains("device.get_temperature", opStoppedNames);
        Assert.DoesNotContain("device.adjust_power", opStoppedNames);
        Assert.DoesNotContain("device.stop", opStoppedNames);
        Assert.DoesNotContain(opStoppedNames, n => n.Contains("overheat", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(opStoppedNames, n => n.Contains("maintenance", StringComparison.OrdinalIgnoreCase));

        // Observer 仅能发现只读查询 device.get_temperature，绝不能看到任何命令或私有回调。
        ExportDescriptor obsOnly = Assert.Single(obsCatalog.Exports);
        Assert.Equal("device.get_temperature", obsOnly.Name);
        Assert.Equal(CapabilityAccessModes.Query, obsOnly.AllowedModes);

        // 2. Observer 查询温度成功且零 Revision 递增；Observer 尝试执行或调度任何命令或私有回调全部被拒。
        StructuredQueryReceipt obsTempQuery = scenario.ObserverClient.QueryExport("device.get_temperature", StructuredPayload.EmptyObject);
        Assert.Equal(QueryStatus.Succeeded, obsTempQuery.Status);
        Assert.Equal(revBeforeDiscover, host.GetSnapshot().Revision);

        StructuredExecuteReceipt obsStartAttempt = await host.SubmitExecuteExportAsync(
            scenario.ObserverClient,
            "device.start",
            StructuredPayload.EmptyObject);
        Assert.Equal(ExecuteStatus.Rejected, obsStartAttempt.Status);

        AdmissionReceipt obsSchedAttempt = await host.SubmitScheduleExportAsync(
            scenario.ObserverClient,
            scenario.AdjustPowerExportId,
            StructuredPayload.FromJson("{\"targetPowerPercent\":80}"),
            t0800 + TimeSpan.FromMinutes(2));
        Assert.Equal(AdmissionStatus.Rejected, obsSchedAttempt.Status);

        // Operator 试图通过句柄直接触发私有 OnOverheat 或 OnMaintenanceCompleted 也必须被阻断。
        ExecuteReceipt<Unit> opPrivateOverheatAttempt = await host.SubmitExecuteAsync(
            scenario.OperatorClient,
            scenario.OnOverheatPrivateTx,
            Unit.Value);
        Assert.Equal(ExecuteStatus.Rejected, opPrivateOverheatAttempt.Status);

        AdmissionReceipt opPrivateMaintAttempt = await host.SubmitScheduleAsync(
            scenario.OperatorClient,
            scenario.OnMaintenanceCompletedPrivateTx,
            Unit.Value,
            t0800 + TimeSpan.FromMinutes(2));
        Assert.Equal(AdmissionStatus.Rejected, opPrivateMaintAttempt.Status);

        // 3. Operator 启动设备 -> device.adjust_power 动态出现，定义数/导出数不变且 ExportId 与装配期一致。
        StructuredExecuteReceipt startReceipt = await host.SubmitExecuteExportAsync(
            scenario.OperatorClient,
            "device.start",
            StructuredPayload.EmptyObject);
        Assert.Equal(ExecuteStatus.Committed, startReceipt.Status);

        CapabilityCatalogSnapshot opRunningCatalog = scenario.OperatorClient.Discover();
        ExportDescriptor adjustDescriptorBefore = Assert.Single(opRunningCatalog.Exports, e => e.Name == "device.adjust_power");
        Assert.Equal(scenario.AdjustPowerExportId, adjustDescriptorBefore.Id);
        Assert.Equal(CapabilityAccessModes.Execute | CapabilityAccessModes.Schedule, adjustDescriptorBefore.AllowedModes);
        Assert.Equal(initialTxCount, scenario.Runtime.TransactionDefinitionCount);
        Assert.Equal(initialQueryCount, scenario.Runtime.QueryDefinitionCount);
        Assert.Equal(initialExportCount, scenario.Runtime.ExportCount);

        // Observer 即使在设备运行后依然无法看到或调用 device.adjust_power。
        Assert.DoesNotContain(scenario.ObserverClient.Discover().Exports, e => e.Name == "device.adjust_power");
        StructuredExecuteReceipt obsAdjustAttempt = await host.SubmitExecuteExportAsync(
            scenario.ObserverClient,
            scenario.AdjustPowerExportId,
            StructuredPayload.FromJson("{\"targetPowerPercent\":70}"));
        Assert.Equal(ExecuteStatus.Rejected, obsAdjustAttempt.Status);

        // 4. 运行态立即调功率成功，并在 08:00 合法调度一条 08:15 调功率任务（晚于 08:10 预测过热时刻）。
        StructuredExecuteReceipt immediateAdjust = await host.SubmitExecuteExportAsync(
            scenario.OperatorClient,
            adjustDescriptorBefore.Id,
            StructuredPayload.FromJson("{\"targetPowerPercent\":75}"));
        Assert.Equal(ExecuteStatus.Committed, immediateAdjust.Status);
        Assert.Equal(1, host.GetSnapshot().Read(scenario.DeviceKey).AdjustPowerExecutions);
        Assert.Equal(75.0, host.GetSnapshot().Read(scenario.DeviceKey).PowerPercent, precision: 6);

        AdmissionReceipt scheduledAdjust = await host.SubmitScheduleExportAsync(
            scenario.OperatorClient,
            adjustDescriptorBefore.Id,
            StructuredPayload.FromJson("{\"targetPowerPercent\":90}"),
            t0800 + TimeSpan.FromMinutes(15));
        Assert.Equal(AdmissionStatus.Accepted, scheduledAdjust.Status);

        // 5. 推进至 08:12：08:10 私有 OnOverheat 自主预测触发 -> 过热保护生效，device.adjust_power 自动从目录隐藏！
        AdvanceReceipt adv0812 = await host.AdvanceToAsync(t0800 + TimeSpan.FromMinutes(12));
        Assert.Equal(ExecutionStopReason.Completed, adv0812.StopReason);

        DeviceControlState state0812 = host.GetSnapshot().Read(scenario.DeviceKey);
        Assert.Equal(DeviceRunMode.Overheated, state0812.RunMode);
        Assert.Equal(DeviceMaintenanceState.InProgress, state0812.MaintenanceState);
        Assert.Equal(1, state0812.OverheatCount);
        Assert.Equal(0.0, state0812.PowerPercent, precision: 6);

        Assert.DoesNotContain(scenario.OperatorClient.Discover().Exports, e => e.Name == "device.adjust_power");
        Assert.Equal(initialTxCount, scenario.Runtime.TransactionDefinitionCount);
        Assert.Equal(initialExportCount, scenario.Runtime.ExportCount);

        // 过热态直接调用 device.adjust_power 干净拒绝，不使运行时进入故障态。
        StructuredExecuteReceipt overheatedDirectAdjust = await host.SubmitExecuteExportAsync(
            scenario.OperatorClient,
            adjustDescriptorBefore.Id,
            StructuredPayload.FromJson("{\"targetPowerPercent\":50}"));
        Assert.Equal(ExecuteStatus.Rejected, overheatedDirectAdjust.Status);
        Assert.Equal(RuntimeStatus.Running, host.Status);

        // 6. 推进至 08:16：08:15 已调度 device.adjust_power 在 Current 上复核不可用 -> 干净 Consumable 拒绝结算，不执行 handler、不故障！
        AdvanceReceipt adv0816 = await host.AdvanceToAsync(t0800 + TimeSpan.FromMinutes(16));
        Assert.Equal(ExecutionStopReason.Completed, adv0816.StopReason);
        Assert.Equal(RuntimeStatus.Running, host.Status);
        Assert.Contains(
            adv0816.Commits,
            c => c.Source == CommitSource.RejectionSettlement && c.Rejection?.Code == "CAPABILITY_UNAVAILABLE");
        Assert.Equal(1, host.GetSnapshot().Read(scenario.DeviceKey).AdjustPowerExecutions);

        // 7. 推进至 08:21：08:20 私有 OnMaintenanceCompleted 自主触发恢复运行 -> 同一 ExportId 重新开放并可成功执行！
        AdvanceReceipt adv0821 = await host.AdvanceToAsync(t0800 + TimeSpan.FromMinutes(21));
        Assert.Equal(ExecutionStopReason.Completed, adv0821.StopReason);

        DeviceControlState state0821 = host.GetSnapshot().Read(scenario.DeviceKey);
        Assert.Equal(DeviceRunMode.Running, state0821.RunMode);
        Assert.Equal(DeviceMaintenanceState.Completed, state0821.MaintenanceState);
        Assert.Equal(1, state0821.MaintenanceCompletedCount);

        ExportDescriptor adjustDescriptorAfter = Assert.Single(
            scenario.OperatorClient.Discover().Exports,
            e => e.Name == "device.adjust_power");
        Assert.Equal(adjustDescriptorBefore.Id, adjustDescriptorAfter.Id);

        StructuredExecuteReceipt recoveredAdjust = await host.SubmitExecuteExportAsync(
            scenario.OperatorClient,
            adjustDescriptorAfter.Id,
            StructuredPayload.FromJson("{\"targetPowerPercent\":85}"));
        Assert.Equal(ExecuteStatus.Committed, recoveredAdjust.Status);
        Assert.Equal(2, host.GetSnapshot().Read(scenario.DeviceKey).AdjustPowerExecutions);
        Assert.Equal(85.0, host.GetSnapshot().Read(scenario.DeviceKey).PowerPercent, precision: 6);

        // Observer 仍可只读观测恢复后的真实温度与维护统计。
        StructuredQueryReceipt finalQuery = scenario.ObserverClient.QueryExport("device.get_temperature", StructuredPayload.EmptyObject);
        Assert.Equal(QueryStatus.Succeeded, finalQuery.Status);
        Assert.NotNull(finalQuery.Result);
        using (JsonDocument doc = finalQuery.Result.ParseDocument())
        {
            Assert.Equal("Running", doc.RootElement.GetProperty("runMode").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("maintenanceCompletedCount").GetInt32());
            Assert.Equal(85.0, doc.RootElement.GetProperty("powerPercent").GetDouble(), precision: 6);
        }

        await host.CloseAsync();
    }
}
