// ============================================================================
// 模块分层：测试验收层 - Layer 0 & Layer 1 基础契约与双时钟单元测试
// 文件职责：验证唯一命名空间校验、跨平台东八区双时钟单调演进与倍率平滑切换、
//           以及盲盒事实事件信封的只读冻结不变式与防跨命名空间冒名保护。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;

namespace Avls.Kernel.Tests;

/// <summary>
/// 针对微内核基础值对象（<see cref="NamespaceId"/>）、双时钟（<see cref="ISimulationClock"/>）
/// 与不可变事件信封（<see cref="FactEvent"/>）的单元测试集。
/// </summary>
public sealed class ContractsAndClockTests
{
    /// <summary>
    /// 验证业务插件命名空间合法性规则，并确保严禁插件抢占微内核保留的 <c>kernel</c> 命名空间。
    /// </summary>
    [Fact]
    public void NamespaceId_ShouldEnforceFormatAndProtectKernelReservedName()
    {
        var eco = NamespaceId.CreateForPlugin("economy");
        Assert.True(eco.IsValid);
        Assert.False(eco.IsKernel);
        Assert.Equal("economy", eco.Value);
        Assert.True(eco.OwnsTopic("economy.salary_paid"));
        Assert.False(eco.OwnsTopic("economy."));
        Assert.False(eco.OwnsTopic("health.fever"));

        Assert.True(NamespaceId.Kernel.IsKernel);
        Assert.Throws<ArgumentException>(() => NamespaceId.CreateForPlugin("kernel"));
        Assert.Throws<ArgumentException>(() => NamespaceId.CreateForPlugin("InvalidUpper"));
        Assert.Throws<ArgumentException>(() => NamespaceId.CreateForPlugin("1starts_with_num"));
        Assert.Throws<ArgumentException>(() => NamespaceId.CreateForPlugin("a"));
    }

    /// <summary>
    /// 验证手动模拟时钟与实时双时钟均显式绑定东八区（UTC+08:00），且严禁时间倒流。
    /// </summary>
    [Fact]
    public void SimulationClocks_ShouldAnchorToAsiaShanghaiAndMaintainMonotonicity()
    {
        // 模拟 Linux 服务器传入 UTC 时刻 17:30，验证自动对齐为东八区次日 01:30 (+08:00)
        var utcAnchor = new DateTimeOffset(2026, 11, 29, 17, 30, 0, TimeSpan.Zero);
        var manualClock = new ManualSimulationClock(utcAnchor);

        Assert.Equal(TimeSpan.FromHours(8), manualClock.Now.Offset);
        Assert.Equal(2026, manualClock.Now.Year);
        Assert.Equal(11, manualClock.Now.Month);
        Assert.Equal(30, manualClock.Now.Day);
        Assert.Equal(1, manualClock.Now.Hour);
        Assert.Equal(30, manualClock.Now.Minute);

        manualClock.Advance(TimeSpan.FromMinutes(45));
        Assert.Equal(2, manualClock.Now.Hour);
        Assert.Equal(15, manualClock.Now.Minute);

        Assert.Throws<ArgumentOutOfRangeException>(() => manualClock.Advance(TimeSpan.FromSeconds(-1)));

        // 验证实时双时钟动态切换倍率时时间不发生回退跳变
        var sysClock = new SystemSimulationClock(utcAnchor, scale: 1.0);
        var t1 = sysClock.Now;
        sysClock.SetScale(120.0);
        var t2 = sysClock.Now;
        Assert.True(t2 >= t1);
        Assert.Equal(120.0, sysClock.Scale);
    }

    /// <summary>
    /// 验证盲盒事实事件强制校验主题归属权，且将外部可变字典深拷贝冻结以防跨订阅者状态污染。
    /// </summary>
    [Fact]
    public void FactEvent_ShouldRejectSpoofedTopicAndFreezePayloadImmutably()
    {
        var health = NamespaceId.CreateForPlugin("health");
        var now = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.FromHours(8));

        // 企图用 health 命名空间伪造 economy 主题事件，必须当场拒绝
        Assert.Throws<ArgumentException>(() => new FactEvent(
            source: health,
            topic: "economy.fake_bonus",
            simTime: now));

        var sourceDict = new Dictionary<string, object?> { ["temp"] = 39.2 };
        var evt = new FactEvent(
            source: health,
            topic: "health.high_fever",
            simTime: now,
            wakeupLevel: WakeupLevel.SoftWakeup,
            urgency: 1.5, // 超出上限应自动钳制为 1.0
            isVisibleToAi: true,
            aiSummary: "高烧39.2度",
            payload: sourceDict,
            semanticTags: ["illness", "fever", "illness"]);

        // 修改原外部字典绝不影响已构造事件的冻结载荷
        sourceDict["temp"] = 36.5;
        Assert.Equal(39.2, evt.Payload["temp"]);
        Assert.Equal(1.0, evt.Urgency);
        Assert.Equal(2, evt.SemanticTags.Count);
    }
}
