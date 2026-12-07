// ============================================================================
// 模块分层：Test - L06 非人生设备控制验收测试（Avls.Kernel.Tests.Acceptance）
// 文件职责：通过 KernelRuntime 与 BoundedKernelHost 驱动 Avls.DeviceSimulation
//           （含磨损扩展关闭与开启两种配置），验证自主热控预测、功率硬约束、可消费诊断拒绝与
//           独立磨损扩展插件，同时核查 Avls.DeviceSimulation 仅引用 Avls.Kernel 与 BCL。
// ============================================================================

using System.Reflection;
using System.Xml.Linq;
using Avls.DeviceSimulation;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Execution;

namespace Avls.Kernel.Tests.Acceptance;

/// <summary>
/// 针对 <c>Avls.DeviceSimulation</c> 的 L06 非人生设备模拟端到端验收测试套件。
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
    /// <c>Avls.Kernel</c> 与 BCL，绝对不引用任何 Life Core 或认知领域程序集。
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
            scenario.DiagnosticTx,
            new DiagnosticCommandArgs(ExpectedMaxTemperatureC: 60.0, DiagnosticTag: "pre-maint"),
            t0800 + TimeSpan.FromMinutes(25));
        AdmissionReceipt maintSched = await host.SubmitScheduleAsync(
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
        ExecuteReceipt<Unit> surge = await host.SubmitExecuteAsync(scenario.ExternalLoadSurgeTx, 500.0);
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

        // 初始 Power=800W => Wear rate = 8.0 units/min，阈值 50 => 在 08:06:15 (6.25 min) 触发磨损告警，降额至 500W！
        AdvanceReceipt adv = scenario.Runtime.AdvanceTo(t0800 + TimeSpan.FromMinutes(15));
        Assert.Equal(ExecutionStopReason.Completed, adv.StopReason);

        StateSnapshot snap = scenario.Runtime.GetSnapshot();
        WearExtensionState wear = snap.Read(scenario.WearKey!.Value);
        PowerSupplyState power = snap.Read(scenario.PowerKey);
        ControllerState ctrl = snap.Read(scenario.ControllerKey);

        Assert.Equal(1, wear.AlertsTriggered);
        Assert.True(wear.WearUnits > 50.0);
        Assert.Equal(500.0, power.AvailableWatts, precision: 6);
        Assert.Equal(500.0, power.AllocatedWatts, precision: 6);
        Assert.Equal(DeviceOperatingMode.Cooling, ctrl.Mode);
    }
}
