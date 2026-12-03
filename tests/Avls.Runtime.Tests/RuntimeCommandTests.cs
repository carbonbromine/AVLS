// ============================================================================
// 模块分层：K1a 通用运行时验收 (Avls.Runtime.Tests)
// 文件职责：以抽象设备状态检验队列、状态事务、调用作用域、幂等与失败边界。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Common;
using Avls.Kernel.Hosting;

namespace Avls.Runtime.Tests;

/// <summary>写入协调器的确定性反例和契约验收。</summary>
public sealed class RuntimeCommandTests
{
    private static readonly NamespaceId Device = new("device");
    private static readonly NamespaceId Meter = new("meter");
    private static readonly DateTimeOffset Origin = DateTimeOffset.UnixEpoch;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    /// <summary>生命周期推进和命令共用同一版本与逻辑时刻；更旧快照及项版本保持有效。</summary>
    [Fact]
    public async Task Command_CoordinatesTimeAndPublishesImmutableVersionedState()
    {
        var hasDraftValue = false;
        var committedBeforeWrite = true;
        var originalTime = Origin.AddSeconds(-1);
        await using var runtime = Create((tx, command) =>
        {
            tx.SetState("reading", command.Payload!.Value);
            hasDraftValue = tx.ReadState("reading")!.Value.GetProperty("items")[0].GetInt32() == 1;
            committedBeforeWrite = tx.BaseSnapshot.TryReadState(Device, "reading", out _);
            return tx.Now == Origin.AddSeconds(1) && command.OccurredAt == originalTime;
        });
        var client = runtime.Bind(Device);
        await runtime.AdvanceToAsync(Origin.AddSeconds(1));
        var before = runtime.GetSnapshot();
        RuntimeCommand command;
        using (var json = JsonDocument.Parse("""{"items":[1]}"""))
            command = new(Guid.NewGuid(), "write", before.Revision, json.RootElement, originalTime);

        var receipt = await client.ExecuteAsync(command);

        Assert.Equal(new RuntimeCommandResult(RuntimeCommandStatus.Success, 2), receipt);
        Assert.True(hasDraftValue);
        Assert.False(committedBeforeWrite);
        Assert.False(before.TryReadState(Device, "reading", out _));
        var after = runtime.GetSnapshot();
        Assert.True(after.TryReadState(Device, "reading", out var entry));
        Assert.Equal(2, entry!.Revision);
        Assert.Equal(1, entry.Value.GetProperty("items")[0].GetInt32());
        await runtime.AdvanceToAsync(Origin.AddSeconds(2));
        Assert.True(runtime.GetSnapshot().TryReadState(Device, "reading", out var same));
        Assert.Same(entry, same);
    }

    /// <summary>拒绝或第二项暂存后抛错都不发布状态，也不覆盖可读快照。</summary>
    [Theory]
    [InlineData(false, RuntimeCommandStatus.Rejected)]
    [InlineData(true, RuntimeCommandStatus.Fault)]
    public async Task Command_FailureAfterMultipleWrites_RollsBackAllChanges(bool fault, RuntimeCommandStatus expected)
    {
        await using var runtime = new RuntimeCoordinator(Origin, [
            new(Device, "seed", (tx, _) => { tx.SetState("existing", Json(10)); return true; }),
            new(Device, "write", (tx, _) =>
            {
                tx.RemoveState("existing");
                tx.SetState("new", Json(20));
                if (fault) throw new InvalidOperationException("controlled fault");
                return false;
            })
        ]);
        var client = runtime.Bind(Device);
        Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(Command("seed"))).Status);
        var before = runtime.GetSnapshot();

        var result = await client.ExecuteAsync(Command());

        Assert.Equal(expected, result.Status);
        Assert.Equal(before.Revision, result.Revision);
        Assert.Same(before, runtime.GetSnapshot());
        Assert.True(before.TryReadState(Device, "existing", out var prior));
        Assert.Equal(10, prior!.Value.GetInt32());
        Assert.False(before.TryReadState(Device, "new", out _));
    }

    /// <summary>无必需处理器与预检否决均拒绝；没有可选预检不阻断注册命令。</summary>
    [Fact]
    public async Task Command_DistinguishesMissingHandlerFromAbsentOrDenyingVeto()
    {
        var called = 0;
        await using var runtime = new RuntimeCoordinator(Origin,
            [new(Device, "allow", (_, _) => { called++; return true; }),
             new(Device, "deny", (_, _) => { called++; return true; }, (s, _) => s.Revision == 0)]);
        var client = runtime.Bind(Device);
        Assert.Equal("handler_missing", (await client.ExecuteAsync(Command("missing"))).Code);
        Assert.Equal(RuntimeCommandStatus.Rejected, (await client.ExecuteAsync(Command("deny"))).Status);
        Assert.Equal(0, called);
        Assert.Equal(0, runtime.GetSnapshot().Revision);
        Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(Command("allow"))).Status);
        Assert.Equal(1, called);
    }

    /// <summary>提交时使用最新版本；同一 ID 的等价重试返原回执而非再次处理。</summary>
    [Fact]
    public async Task Command_RejectsStaleRevisionAndConflictingId_ButReplaysExactSuccess()
    {
        var calls = 0;
        await using var runtime = Create((_, _) => { calls++; return true; });
        var client = runtime.Bind(Device);
        var once = new RuntimeCommand(Guid.NewGuid(), "write", 0, Json(1));
        var result = await client.ExecuteAsync(once);
        Assert.Equal(new RuntimeCommandResult(RuntimeCommandStatus.Success, 1), result);
        Assert.Equal(result, await client.ExecuteAsync(new RuntimeCommand(once.Id, "write", 0, Json(1))));
        Assert.Equal("command_id_reused", (await client.ExecuteAsync(new RuntimeCommand(once.Id, "write", 0, Json(2)))).Code);
        Assert.Equal("revision_mismatch", (await client.ExecuteAsync(new RuntimeCommand(Guid.NewGuid(), "write", 0))).Code);
        Assert.Equal(1, calls);
        Assert.Equal(1, runtime.GetSnapshot().Revision);
    }

    /// <summary>幂等窗口先逐出最早成功命令；失效的幂等历史不会被描述为永久保障。</summary>
    [Fact]
    public async Task Command_DeduplicationWindow_HasExplicitFifoEviction()
    {
        await using var runtime = new RuntimeCoordinator(Origin, [new(Device, "write", (_, _) => true)], deduplicationCapacity: 1);
        var client = runtime.Bind(Device);
        var first = Command();
        var second = Command();
        Assert.Equal(1, (await client.ExecuteAsync(first)).Revision);
        Assert.Equal(2, (await client.ExecuteAsync(second)).Revision);
        Assert.Equal(2, (await client.ExecuteAsync(second)).Revision);
        Assert.Equal(3, (await client.ExecuteAsync(first)).Revision);
    }

    /// <summary>宿主在签发前验证所有者；载荷里的所有者字段不能跨模块路由或写入。</summary>
    [Fact]
    public async Task Command_DerivesOwnerFromBoundClient_NotPayloadAndNotCommandName()
    {
        await using var runtime = new RuntimeCoordinator(Origin, [
            new(Device, "write", (tx, _) => { tx.SetState("reading", Json(1)); return true; }),
            new(Meter, "write", (tx, _) => { tx.SetState("reading", Json(2)); return true; })
        ]);
        Assert.Throws<ArgumentException>(() => runtime.Bind(new NamespaceId("other")));
        Assert.Throws<ArgumentException>(() => new RuntimeCommandRegistration(NamespaceId.Kernel, "write", (_, _) => true));
        var first = runtime.Bind(Device);
        var second = runtime.Bind(Meter);
        var command = new RuntimeCommand(Guid.NewGuid(), "write", payload: JsonSerializer.SerializeToElement(new { owner = "meter" }));
        Assert.Equal(RuntimeCommandStatus.Success, (await first.ExecuteAsync(command)).Status);
        var initial = runtime.GetSnapshot();
        Assert.True(initial.TryReadState(Device, "reading", out var left));
        Assert.False(initial.TryReadState(Meter, "reading", out _));
        Assert.Equal(RuntimeCommandStatus.Success, (await second.ExecuteAsync(command)).Status);
        Assert.True(runtime.GetSnapshot().TryReadState(Meter, "reading", out var right));
        Assert.Equal(1, left!.Value.GetInt32());
        Assert.Equal(2, right!.Value.GetInt32());
    }

    /// <summary>回调内嵌套提交立即拒绝，逸出的草稿也不能在回调结束后写入。</summary>
    [Fact]
    public async Task Command_ReentrantSubmitDoesNotEnqueue_AndEscapedDraftCannotWrite()
    {
        RuntimeClient? client = null;
        RuntimeTransaction? escaped = null;
        ValueTask<RuntimeCommandResult> nested = default;
        var wasSynchronous = false;
        await using var runtime = new RuntimeCoordinator(Origin, [
            new(Device, "write", (tx, _) =>
            {
                escaped = tx;
                nested = client!.ExecuteAsync(Command("other"));
                wasSynchronous = nested.IsCompletedSuccessfully;
                return true;
            }),
            new(Device, "other", (tx, _) => { tx.SetState("nested", Json(1)); return true; })
        ]);
        client = runtime.Bind(Device);
        Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(Command())).Status);
        Assert.True(wasSynchronous);
        Assert.Equal("reentrant_write", (await nested).Code);
        Assert.Throws<InvalidOperationException>(() => escaped!.SetState("escaped", Json(2)));
        var snapshot = runtime.GetSnapshot();
        Assert.Equal(1, snapshot.Revision);
        Assert.False(snapshot.TryReadState(Device, "nested", out _));
        Assert.False(snapshot.TryReadState(Device, "escaped", out _));
    }

    /// <summary>在验证回调中已写草稿，提交前触发的取消仍完整回滚。</summary>
    [Fact]
    public async Task Command_CanceledInsideHandler_DoesNotPublishOrMarkSucceeded()
    {
        using var cancel = new CancellationTokenSource();
        await using var runtime = Create((tx, _) =>
        {
            tx.SetState("reading", Json(1));
            cancel.Cancel();
            return true;
        });
        var client = runtime.Bind(Device);
        var before = runtime.GetSnapshot();
        var command = Command();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ExecuteAsync(command, cancel.Token).AsTask());
        Assert.Same(before, runtime.GetSnapshot());
        Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(command)).Status);
        Assert.Equal(1, runtime.GetSnapshot().Revision);
    }

    /// <summary>并发命令按接纳顺序执行；队列满与等待期间取消不产生幽灵写入。</summary>
    [Fact]
    public async Task Queue_SerializesAdmissionAndRefusesOverflow_WithoutExecutingCanceledWork()
    {
        using var release = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        var active = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        await using var runtime = new RuntimeCoordinator(Origin, [
            new(Device, "hold", (_, _) =>
            {
                order.Add("hold");
                active.TrySetResult();
                return release.Wait(Deadline);
            }),
            new(Device, "write", (_, command) => { order.Add(command.Payload!.Value.GetString()!); return true; })
        ], queueCapacity: 2);
        var client = runtime.Bind(Device);
        var holding = client.ExecuteAsync(Command("hold")).AsTask();
        await active.Task.WaitAsync(Deadline);
        Task<RuntimeCommandResult> second;
        Task<RuntimeCommandResult> third;
        try
        {
            second = client.ExecuteAsync(new RuntimeCommand(Guid.NewGuid(), "write", payload: JsonSerializer.SerializeToElement("canceled")), cancel.Token).AsTask();
            third = client.ExecuteAsync(new RuntimeCommand(Guid.NewGuid(), "write", payload: JsonSerializer.SerializeToElement("third"))).AsTask();
            var full = await client.ExecuteAsync(Command());
            Assert.Equal("queue_full", full.Code);
            cancel.Cancel();
        }
        finally
        {
            release.Set();
        }
        Assert.Equal(1, (await holding.WaitAsync(Deadline)).Revision);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Deadline));
        Assert.Equal(2, (await third.WaitAsync(Deadline)).Revision);
        Assert.Equal(["hold", "third"], order);
    }

    private static RuntimeCoordinator Create(Func<RuntimeTransaction, RuntimeCommand, bool> handler) =>
        new(Origin, [new(Device, "write", handler)]);

    private static RuntimeCommand Command(string name = "write") => new(Guid.NewGuid(), name);
    private static JsonElement Json(int value) => JsonSerializer.SerializeToElement(value);
}
