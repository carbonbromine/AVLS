// ============================================================================
// 模块分层：测试验收层 - Layer 2D 世界推进驱动器与 Layer 3 纯化门面装配单元测试
// 文件职责：验证独立剥离的模拟世界时间推进驱动器 (WorldTickDriver) 的三步严格因果顺序、
//           幂等与越界守卫、并发跳帧串行门控安全性，以及收敛后的 EventKernelSubsystem
//           单一真值装配工厂、EventKernelOptions 预设与逆序生命周期释放行为。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Events;
using Avls.Kernel.Events.Contracts;
using Avls.Kernel.Events.Routing;
using Avls.Kernel.Events.Spans;
using Avls.Kernel.Events.Ticking;

namespace Avls.Kernel.Tests;

/// <summary>
/// 针对独立世界时间推进驱动器（<see cref="WorldTickDriver"/>）及职责纯化后的事件微内核组合根（<see cref="EventKernelSubsystem"/>）的单元测试集。
/// </summary>
public sealed class WorldTickDriverAndSubsystemTests
{
    private static readonly DateTimeOffset BaseAnchor =
        new(2026, 12, 2, 9, 0, 0, TimeSpan.FromHours(8));

    /// <summary>
    /// 验证 <see cref="WorldTickDriver.TickWorldAsync"/> 严格遵循“先拨快手动时钟 -&gt; 再广播携带标准步长键的
    /// <see cref="KernelTopics.WorldTick"/> -&gt; 最后推进 <see cref="ISpanManager"/>”三步因果顺序，并校验零步长幂等与非法入参拦截。
    /// </summary>
    [Fact]
    public async Task WorldTickDriver_ShouldAdvanceClockEmitWorldTickAndAdvanceSpansInStrictCausalOrder()
    {
        var clock = new ManualSimulationClock(BaseAnchor);
        var factBus = new BlindFactEventBus();
        using var spanManager = new SpanManager(clock, factBus);
        using var driver = new WorldTickDriver(clock, factBus, spanManager);

        var economyNs = NamespaceId.CreateForPlugin("economy");
        var causalTrace = new List<string>();
        DateTimeOffset? observedTickSimTime = null;
        double? observedPayloadDelta = null;

        using var subTick = factBus.SubscribeTopic(economyNs, KernelTopics.WorldTick, (evt, _) =>
        {
            observedTickSimTime = evt.SimTime;
            observedPayloadDelta = Assert.IsType<double>(evt.Payload[KernelTopics.WorldTickDeltaMinutesPayloadKey]);
            // 在收到 WorldTick 的瞬间，时钟必须已经拨快至 09:15，而 Span 尚未推进（仍为 0 分钟）
            var currentElapsed = spanManager.GetActiveSpan()?.ElapsedMinutes ?? -1.0;
            causalTrace.Add($"world.tick@elapsed={currentElapsed:F1}");
            return ValueTask.CompletedTask;
        });

        using var subSpan = factBus.SubscribeTopic(economyNs, KernelTopics.SpanCompleted, (_, _) =>
        {
            causalTrace.Add("span.completed");
            return ValueTask.CompletedTask;
        });

        await spanManager.StartSpanAsync(new SpanStartRequest
        {
            Owner = economyNs,
            SpanType = "short_task",
            DisplayTitle = "晨会汇报",
            PlannedMinutes = 15.0,
            PulseIntervalMinutes = 15.0
        });

        // 0.0 分钟步长应幂等返回，不产生计数或事件
        await driver.TickWorldAsync(0.0);
        Assert.Equal(0L, driver.CompletedTickCount);
        Assert.Empty(causalTrace);

        // 非法负数与 NaN 步长必须抛出 ArgumentOutOfRangeException
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => driver.TickWorldAsync(-1.0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => driver.TickWorldAsync(double.NaN));

        // 推进 15.0 分钟
        await driver.TickWorldAsync(15.0);

        Assert.Equal(BaseAnchor.AddMinutes(15), clock.Now);
        Assert.Equal(BaseAnchor.AddMinutes(15), observedTickSimTime);
        Assert.Equal(15.0, observedPayloadDelta);
        Assert.Equal(1L, driver.CompletedTickCount);
        Assert.Equal(15.0, driver.TotalAdvancedSimMinutes, precision: 6);
        Assert.Equal(["world.tick@elapsed=0.0", "span.completed"], causalTrace);
    }

    /// <summary>
    /// 验证 <see cref="WorldTickDriver"/> 内置异步串行门控锁在多线程并发调用时能够严格保证总推进时间与脉冲次数不丢失、不乱序。
    /// </summary>
    [Fact]
    public async Task WorldTickDriver_ConcurrentTicks_ShouldSerializeSafelyWithoutRaceConditions()
    {
        var clock = new ManualSimulationClock(BaseAnchor);
        var factBus = new BlindFactEventBus();
        using var spanManager = new SpanManager(clock, factBus);
        using var driver = new WorldTickDriver(clock, factBus, spanManager);

        var observedSimTimes = new List<DateTimeOffset>();
        using var sub = factBus.SubscribeTopic(NamespaceId.CreateForPlugin("audit"), KernelTopics.WorldTick, (evt, _) =>
        {
            observedSimTimes.Add(evt.SimTime);
            return ValueTask.CompletedTask;
        });

        var tasks = Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => driver.TickWorldAsync(1.0)))
            .ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(20L, driver.CompletedTickCount);
        Assert.Equal(20.0, driver.TotalAdvancedSimMinutes, precision: 6);
        Assert.Equal(BaseAnchor.AddMinutes(20), clock.Now);
        Assert.Equal(20, observedSimTimes.Count);

        // 验证事件时间戳序列严格单调递增，无并发交错乱序
        for (var i = 1; i < observedSimTimes.Count; i++)
        {
            Assert.True(observedSimTimes[i] > observedSimTimes[i - 1]);
        }
    }

    /// <summary>
    /// 验证收敛后的 <see cref="EventKernelSubsystem.CreateDefault"/>、<see cref="EventKernelSubsystem.CreateWithBusFactories"/>
    /// 以及 <see cref="EventKernelOptions"/> 预设装配完整闭环，并在调用 <see cref="EventKernelSubsystem.Dispose"/> 后安全释放驱动器。
    /// </summary>
    [Fact]
    public async Task EventKernelSubsystem_ConvergedFactoriesAndDispose_ShouldWireLoopAndReleaseCleanly()
    {
        var clock = new ManualSimulationClock(BaseAnchor);
        var observedFaults = new List<SubscriberFaultRecord>();

        var options = EventKernelOptions.DeterministicTest with
        {
            FaultObserver = fault => observedFaults.Add(fault)
        };

        var subsystem = EventKernelSubsystem.CreateDefault(clock, options);
        var buggyNs = NamespaceId.CreateForPlugin("buggy");
        var socialNs = NamespaceId.CreateForPlugin("social");

        subsystem.FactBus.SubscribeTopic(buggyNs, "social.*", (_, _) =>
            throw new InvalidOperationException("模拟订阅故障"));

        await subsystem.FactBus.PublishAsync(new FactEvent(
            source: socialNs,
            topic: "social.ping",
            simTime: clock.Now,
            wakeupLevel: WakeupLevel.SoftWakeup,
            urgency: 0.75,
            isVisibleToAi: true,
            aiSummary: "收到好友问候"));

        Assert.Single(observedFaults);
        Assert.Single(subsystem.GetRecordedFaults());
        Assert.Equal(1, subsystem.CognitiveInbox.PendingWakeupCount);

        // 验证 CreateWithBusFactories 同样通过统一 EventKernelOptions 闭环工作
        using var customSubsystem = EventKernelSubsystem.CreateWithBusFactories(
            clock: new ManualSimulationClock(BaseAnchor),
            factBusFactory: sink => new BlindFactEventBus(wakeupSink: async (e, ct) => await sink(e, ct)),
            intentBusFactory: fBus => new TwoPhaseIntentBus(clock, fBus),
            options: EventKernelOptions.DeterministicTest);

        await customSubsystem.WorldTicker.TickWorldAsync(5.0);
        Assert.Equal(5.0, customSubsystem.WorldTicker.TotalAdvancedSimMinutes, precision: 6);

        // 验证幂等 Dispose 后内部 WorldTicker 已被级联销毁
        subsystem.Dispose();
        subsystem.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => subsystem.WorldTicker.TickWorldAsync(1.0));
    }
}
