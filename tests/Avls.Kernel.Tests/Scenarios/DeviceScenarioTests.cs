using System.Globalization;
using Avls.Kernel.DeviceDemo;

namespace Avls.Kernel.Tests.Scenarios;

/// <summary>Independent public-API device scenario, replay and long-run verification.</summary>
public sealed class DeviceScenarioTests
{
    /// <summary>F08/F09/F15: the guide's full autonomous reference trajectory.</summary>
    [Fact]
    public void BaselineAutonomousTrajectory()
    {
        var result = DeviceScenario.Run();
        Assert.Equal(38, result.Temperature);
        Assert.Equal(45, result.Output);
        Assert.Equal(DeviceMode.Cooling, result.Mode);
        Assert.Equal(20, result.Allocation);
        Assert.Equal(100, result.Capacity);
        Assert.Equal(new Decision[] {
            new(10, DeviceMode.Cooling), new(15, DeviceMode.Idle),
            new(18, DeviceMode.Processing), new(23, DeviceMode.Cooling)
        }, result.Decisions);
    }

    /// <summary>F11: partitioned driver targets preserve actual decisions, not necessarily revisions.</summary>
    [Fact]
    public void SegmentedTrajectoryPreservesDomainResults()
    {
        var one = DeviceScenario.Run();
        var split = DeviceScenario.Run([3, 7, 11, 13, 16, 19, 21, 24]);
        Assert.Equal(one.Temperature, split.Temperature);
        Assert.Equal(one.Output, split.Output);
        Assert.Equal(one.Mode, split.Mode);
        Assert.Equal(one.Allocation, split.Allocation);
        Assert.Equal(one.Capacity, split.Capacity);
        Assert.Equal(one.Decisions, split.Decisions);
        Assert.True(split.Revision > one.Revision);
    }

    /// <summary>F12: independent runtimes replay the complete normalized trace across cultures.</summary>
    [Fact]
    public void ReplayIsCultureIndependentForSameDrive()
    {
        var prior = CultureInfo.CurrentCulture;
        var priorUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            var first = DeviceScenario.Run();
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("tr-TR");
            var second = DeviceScenario.Run();
            Assert.Equal(first.Trace, second.Trace);
            Assert.Equal(first.Decisions, second.Decisions);
            Assert.Equal(first.Revision, second.Revision);
        }
        finally
        {
            CultureInfo.CurrentCulture = prior;
            CultureInfo.CurrentUICulture = priorUi;
        }
    }

    /// <summary>Long-run engineering counterexample: bounded queue and no unbounded history.</summary>
    [Fact]
    public void TenThousandWorkItemsCompleteWithBoundedQueue()
    {
        var result = PerformanceProbe.Run();
        Assert.Equal(10000, result.Work);
        Assert.Equal(10000, result.Count);
        Assert.Equal(1, result.PendingPeak);
        Assert.Equal(0, result.PendingFinal);
        Assert.True(result.Batches > 1);
    }

    /// <summary>F14: independent wear module changes the autonomous trajectory without Kernel modifications.</summary>
    [Fact]
    public void WearModuleChangesTrajectoryThroughPublicExtensions()
    {
        var baseline = DeviceScenario.Run();
        var extension = DeviceScenario.Run(extend: WearExtension.Register);
        Assert.Equal(0, baseline.MaintenanceCount);
        Assert.Equal(2, extension.MaintenanceCount);
        Assert.Equal(38, extension.Temperature);
        Assert.Equal(42, extension.Output);
        Assert.Equal(DeviceMode.Processing, extension.Mode);
        Assert.Equal(80, extension.Allocation);
        Assert.Equal(100, extension.Capacity);
        Assert.Equal(new Decision[] {
            new(6, DeviceMode.Idle), new(8, DeviceMode.Processing), new(12, DeviceMode.Cooling),
            new(17, DeviceMode.Idle), new(18, DeviceMode.Processing),
            new(20, DeviceMode.Idle), new(22, DeviceMode.Processing)
        }, extension.Decisions);
    }
}
