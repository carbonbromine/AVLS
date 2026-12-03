// ============================================================================
// 模块分层：K1b 时序与投递验收 (Avls.Runtime.Tests)
// 文件职责：以可控逻辑时钟验证分段、定时器回滚、故障隔离和早晚边界。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Common;
using Avls.Kernel.Hosting;

namespace Avls.Runtime.Tests;

/// <summary>以稳定逻辑输入验收通用边界及事实投递，不依赖真实外部服务。</summary>
public sealed class RuntimeBoundaryTests
{
    private static readonly NamespaceId Device = new("device");
    private static readonly DateTimeOffset Origin = DateTimeOffset.UnixEpoch;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    /// <summary>在 t1 改变推进速率只影响下一段；同时间到期按注册序且不重复。</summary>
    [Fact]
    public async Task Advance_SplitsAtDueTimes_UsesT0StateAndStableOrder()
    {
        var intervals = new List<(long Start, long End)>();
        var reactions = new List<string>();
        var options = new RuntimeBoundaryOptions(intervals: [new(Device, (tx, interval) =>
        {
            intervals.Add(((interval.Start - Origin).Ticks, (interval.End - Origin).Ticks));
            var rate = tx.BaseSnapshot.TryReadState(Device, "rate", out var entry) ? entry!.Value.GetInt32() : 1;
            tx.SetState("work", Json(Read(tx, "work") + checked((int)interval.Duration.Ticks * rate)));
            return true;
        })]);
        await using var runtime = new RuntimeCoordinator(Origin, [
            new(Device, "arm", (tx, _) =>
                !tx.TryScheduleTimer("invalid", Origin, "change") &&
                !tx.TryScheduleTimer("invalid", At(4), "missing") &&
                tx.TryScheduleTimer("z", At(2), "change", Json(2)) &&
                !tx.TryScheduleTimer("z", At(1), "change") &&
                tx.TryScheduleTimer("a", At(2), "change", Json(3))),
            new(Device, "change", (tx, command) =>
            {
                var rate = command.Payload!.Value.GetInt32();
                reactions.Add($"{tx.Now.Ticks - Origin.Ticks}:{rate}");
                tx.SetState("rate", Json(rate));
                return true;
            })
        ], options);
        Assert.Equal(RuntimeCommandStatus.Success, (await runtime.Bind(Device).ExecuteAsync(Command("arm"))).Status);
        await runtime.AdvanceToAsync(At(5));
        var final = runtime.GetSnapshot();
        await runtime.AdvanceToAsync(At(5));
        Assert.Same(final, runtime.GetSnapshot());
        Assert.Equal(3, final.Revision);
        Assert.Equal(new (long, long)[] { (0, 2), (2, 5) }, intervals);
        Assert.Equal(["2:2", "2:3"], reactions);
        Assert.True(final.TryReadState(Device, "work", out var work));
        Assert.Equal(11, work!.Value.GetInt32());
    }

    /// <summary>先到期的动作可取消并替换同边界下一项；未来替换项不能被旧列表提前消费。</summary>
    [Fact]
    public async Task Timer_CancelAndReplaceAtSameBoundary_DoesNotConsumeReplacementEarly()
    {
        var calls = new List<(int Marker, DateTimeOffset At)>();
        await using var runtime = new RuntimeCoordinator(Origin, [
            new(Device, "arm", (tx, _) => tx.TryScheduleTimer("first", At(1), "reschedule") &&
                tx.TryScheduleTimer("movable", At(1), "take", Json(10))),
            new(Device, "reschedule", (tx, _) => tx.CancelTimer("movable") &&
                tx.TryScheduleTimer("movable", At(3), "take", Json(20))),
            new(Device, "take", (tx, command) =>
            {
                calls.Add((command.Payload!.Value.GetInt32(), tx.Now));
                return true;
            })
        ]);
        Assert.Equal(RuntimeCommandStatus.Success, (await runtime.Bind(Device).ExecuteAsync(Command("arm"))).Status);
        await runtime.AdvanceToAsync(At(2));
        Assert.Empty(calls);
        await runtime.AdvanceToAsync(At(6));
        Assert.Equal((20, At(3)), Assert.Single(calls));
    }

    /// <summary>更晚边界异常或取消回滚状态、时钟和事实，且到期项可在下一次推进重新执行。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Advance_FailedBoundaryPreservesPreviousCommit_AndCanRetrySameTimer(bool cancelInstead)
    {
        using var token = new CancellationTokenSource();
        var fail = true;
        var facts = new List<RuntimeFact>();
        var possible = new RuntimeBoundaryOptions(observers: [fact => { facts.Add(fact); return ValueTask.CompletedTask; }]);
        await using var runtime = new RuntimeCoordinator(Origin, [
            new(Device, "arm", (tx, _) => tx.TryScheduleTimer("one", At(1), "write", Json(1)) &&
                tx.TryScheduleTimer("two", At(2), "write", Json(2))),
            new(Device, "write", (tx, command) =>
            {
                var value = command.Payload!.Value;
                tx.SetState("value", value);
                tx.PublishFact("device.value", payload: value);
                if (value.GetInt32() == 2 && fail)
                {
                    if (cancelInstead) token.Cancel();
                    else throw new InvalidOperationException("fault before commit");
                }
                return true;
            })
        ], possible);
        Assert.Equal(RuntimeCommandStatus.Success, (await runtime.Bind(Device).ExecuteAsync(Command("arm"))).Status);
        if (cancelInstead)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.AdvanceToAsync(At(3), token.Token).AsTask());
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.AdvanceToAsync(At(3)).AsTask());
        var saved = runtime.GetSnapshot();
        Assert.Equal(At(1), saved.Now);
        Assert.Equal(2, saved.Revision);
        Assert.True(saved.TryReadState(Device, "value", out var entry));
        Assert.Equal(1, entry!.Value.GetInt32());
        fail = false;
        await runtime.AdvanceToAsync(At(3));
        var after = runtime.GetSnapshot();
        Assert.Equal(At(3), after.Now);
        Assert.Equal(4, after.Revision);
        await runtime.DisposeAsync();
        Assert.Equal([2L, 3L], facts.Select(f => f.Revision));
        Assert.Equal([1, 2], facts.Select(f => f.Payload!.Value.GetInt32()));
    }

    /// <summary>单次步进预算耗尽停止在最近合法边界，不重复触发或越过未处理定时器。</summary>
    [Fact]
    public async Task Advance_BoundaryBudgetLeavesAResumablePrefix()
    {
        var options = new RuntimeBoundaryOptions(maxBoundariesPerAdvance: 1);
        var calls = new List<DateTimeOffset>();
        await using var runtime = new RuntimeCoordinator(Origin, [
            new(Device, "arm", (tx, _) => tx.TryScheduleTimer("timer", At(2), "observe")),
            new(Device, "observe", (tx, _) => { calls.Add(tx.Now); return true; })
        ], options);
        Assert.Equal(RuntimeCommandStatus.Success, (await runtime.Bind(Device).ExecuteAsync(Command("arm"))).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.AdvanceToAsync(At(8)).AsTask());
        Assert.Equal(At(2), runtime.GetSnapshot().Now);
        await runtime.AdvanceToAsync(At(8));
        Assert.Equal(At(8), runtime.GetSnapshot().Now);
        Assert.Equal(At(2), Assert.Single(calls));
    }

    /// <summary>发布深克隆事实，观察者能读取已提交状态；坏监听和因果重入不阻断写入。</summary>
    [Fact]
    public async Task Outbox_PublishesAfterSnapshot_ContainsFaultsAndBoundsObserverCommands()
    {
        RuntimeCoordinator? instance = null;
        RuntimeClient? client = null;
        var chain = new TaskCompletionSource<RuntimeCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<(RuntimeFact Fact, long SnapshotRevision)>();
        var correlation = new Guid("11111111-2222-3333-4444-555555555555");
        var options = new RuntimeBoundaryOptions(maxCausalDepth: 1, observers: [
            _ => throw new InvalidOperationException("broken observer"),
            async fact =>
            {
                seen.Add((fact, instance!.GetSnapshot().Revision));
                if (fact.Topic == "device.root")
                    await client!.ExecuteAsync(Command("follow"));
                if (fact.Topic == "device.child")
                    chain.TrySetResult(await client!.ExecuteAsync(Command("follow")));
            }
        ]);
        await using var runtime = new RuntimeCoordinator(Origin, [
            new(Device, "seed", (tx, _) =>
            {
                using var document = JsonDocument.Parse("""{"inner":[9]}""");
                tx.PublishFact("device.root", 2, document.RootElement, correlation);
                tx.PublishFact("device.next");
                return true;
            }),
            new(Device, "follow", (tx, _) => { tx.PublishFact("device.child"); return true; })
        ], options);
        instance = runtime;
        client = runtime.Bind(Device);
        var original = Command("seed");
        Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(original)).Status);
        Assert.Equal("causality_limit", (await chain.Task.WaitAsync(Deadline)).Code);
        Assert.Equal(2, runtime.GetSnapshot().Revision);
        await runtime.DisposeAsync();
        Assert.Equal(["device.root", "device.next", "device.child"], seen.Select(x => x.Fact.Topic));
        Assert.Equal([(1L, 0), (1L, 1), (2L, 0)], seen.Select(x => (x.Fact.Revision, x.Fact.Sequence)));
        Assert.All(seen, x => Assert.True(x.SnapshotRevision >= x.Fact.Revision));
        var root = seen[0].Fact;
        Assert.Equal(Device, root.Source);
        Assert.Equal(original.Id, root.CausationId);
        Assert.Equal(correlation, root.CorrelationId);
        Assert.Equal(2, root.SchemaVersion);
        Assert.Equal(9, root.Payload!.Value.GetProperty("inner")[0].GetInt32());
        Assert.Equal(3, runtime.FactDeliveryFailureCount);
    }

    /// <summary>等待监听器时写队列仍可推进；超过投递容量的事务不会留下状态或延后事实。</summary>
    [Fact]
    public async Task Outbox_BackpressureRollsBackStateWhileUnrelatedCommandsContinue()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new List<string>();
        var options = new RuntimeBoundaryOptions(outboxCapacity: 1, observers: [async fact =>
        {
            delivered.Add(fact.Topic);
            started.TrySetResult();
            await release.Task;
        }]);
        await using var runtime = new RuntimeCoordinator(Origin, [
            new(Device, "first", (tx, _) => { tx.PublishFact("device.first"); return true; }),
            new(Device, "full", (tx, _) =>
            {
                tx.SetState("disallowed", Json(5));
                tx.PublishFact("device.full");
                return true;
            }),
            new(Device, "wrong-source", (tx, _) =>
            {
                tx.SetState("disallowed", Json(6));
                tx.PublishFact("other.not-owned");
                return true;
            })
        ], options);
        try
        {
            var client = runtime.Bind(Device);
            Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(Command("first"))).Status);
            await started.Task.WaitAsync(Deadline);
            var before = runtime.GetSnapshot();
            var saturated = await client.ExecuteAsync(Command("full")).AsTask().WaitAsync(Deadline);
            Assert.Equal("outbox_full", saturated.Code);
            Assert.Equal(RuntimeCommandStatus.Fault, (await client.ExecuteAsync(Command("wrong-source"))).Status);
            Assert.Same(before, runtime.GetSnapshot());
            await runtime.AdvanceToAsync(At(1)).AsTask().WaitAsync(Deadline);
            Assert.Equal(2, runtime.GetSnapshot().Revision);
            Assert.False(runtime.GetSnapshot().TryReadState(Device, "disallowed", out _));
        }
        finally
        {
            release.TrySetResult();
        }
        await runtime.DisposeAsync();
        Assert.Equal("device.first", Assert.Single(delivered));
    }

    /// <summary>同一输入轨迹下，即使区间注册枚举顺序不同，阶段与事实身份仍可复现。</summary>
    [Fact]
    public async Task Advance_ReplaysSameTrace_IndependentOfIntervalRegistrationEnumeration()
    {
        var alpha = new NamespaceId("alpha");
        var bravo = new NamespaceId("bravo");
        var id = new Guid("44444444-2222-3333-4444-555555555555");
        var first = await Run(false);
        var second = await Run(true);
        Assert.Equal(first, second);
        Assert.Equal(["alpha.interval", "bravo.interval", "device.tick", "alpha.interval", "bravo.interval"],
            first.Select(x => x.Topic));

        async Task<(string Topic, DateTimeOffset At, long Revision, int Sequence, Guid? Cause)[]> Run(bool reverse)
        {
            var facts = new List<(string, DateTimeOffset, long, int, Guid?)>();
            RuntimeIntervalRegistration[] modules = [MakeInterval(alpha), MakeInterval(bravo)];
            if (reverse) Array.Reverse(modules);
            var options = new RuntimeBoundaryOptions(intervals: modules, observers: [fact =>
            {
                facts.Add((fact.Topic, fact.At, fact.Revision, fact.Sequence, fact.CausationId));
                return ValueTask.CompletedTask;
            }]);
            await using var runtime = new RuntimeCoordinator(Origin, [
                new(Device, "arm", (tx, _) => tx.TryScheduleTimer("run", At(1), "tick")),
                new(Device, "tick", (tx, _) => { tx.PublishFact("device.tick"); return true; })
            ], options);
            Assert.Equal(RuntimeCommandStatus.Success, (await runtime.Bind(Device).ExecuteAsync(new RuntimeCommand(id, "arm"))).Status);
            await runtime.AdvanceToAsync(At(2));
            await runtime.DisposeAsync();
            return [.. facts];
        }

        static RuntimeIntervalRegistration MakeInterval(NamespaceId owner) => new(owner, (tx, _) =>
        {
            tx.PublishFact(tx.Owner.Value + ".interval");
            return true;
        });
    }

    private static DateTimeOffset At(int tick) => Origin.AddTicks(tick);
    private static RuntimeCommand Command(string name) => new(Guid.NewGuid(), name);
    private static JsonElement Json(int value) => JsonSerializer.SerializeToElement(value);
    private static int Read(RuntimeTransaction tx, string key) => tx.ReadState(key)?.Value.GetInt32() ?? 0;
}
