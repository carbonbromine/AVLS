// ============================================================================
// 模块分层：K3 通用执行验收 (Avls.Runtime.Tests)
// 文件职责：以假工作者和单调时间复现物理槽耗尽、结果失效及取消竞争。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Common;
using Avls.Kernel.Execution;
using Avls.Kernel.Hosting;

namespace Avls.Runtime.Tests;

/// <summary>异步执行与原单写协调器的边界验收。</summary>
public sealed class RuntimeExecutionTests
{
    private static readonly NamespaceId Sensor = new("sensor");
    private static readonly DateTimeOffset Origin = DateTimeOffset.UnixEpoch;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    /// <summary>组内重复有明确定义；固定防抖、并发、容量与取消都不改写运行时。</summary>
    [Fact]
    public async Task Group_UsesBoundedFifoAndExactReplayWithoutImplicitMerge()
    {
        var clock = new TestClock();
        await using var runtime = Runtime();
        using var queue = Queue(runtime, clock, new(parallelism: 2, pendingCapacity: 2,
            debounce: TimeSpan.FromSeconds(3)));
        var first = new RuntimeExecutionRequest(Guid.NewGuid(), "stable", 0);
        var second = Request();
        var third = Request();
        Assert.Equal(Sensor, queue.Owner);
        Assert.Equal(ExecutionAdmission.Enqueued, queue.Enqueue(first).Admission);
        Assert.Equal(ExecutionAdmission.Duplicate, queue.Enqueue(new(first.Id, "stable", 0)).Admission);
        Assert.Equal(ExecutionAdmission.Conflict, queue.Enqueue(new(first.Id, "stable", 1)).Admission);
        Assert.Equal(ExecutionAdmission.Conflict, queue.Enqueue(new(Guid.NewGuid(), "stable", 0)).Admission);
        Assert.Equal(ExecutionAdmission.Enqueued, queue.Enqueue(second).Admission);
        Assert.Equal(ExecutionAdmission.QueueFull, queue.Enqueue(third).Admission);
        Assert.Null(queue.TryClaim());
        clock.Advance(3);
        using var a = queue.TryClaim()!;
        using var b = queue.TryClaim()!;
        Assert.Equal(first.Id, a.Request.Id);
        Assert.Equal(second.Id, b.Request.Id);
        Assert.Equal(ExecutionAdmission.Enqueued, queue.Enqueue(third).Admission);
        clock.Advance(3);
        Assert.Null(queue.TryClaim());
        Assert.True(queue.Cancel(third.Id));
        Assert.Equal(ExecutionStatus.Cancelled, queue.Find(third.Id)!.Status);
        Assert.False(queue.Find(third.Id)!.RetainsSlot);
        Assert.Equal(ExecutionStatus.Failed, a.Fail("transport_error").Status);
        b.Dispose();
        Assert.Equal("worker_abandoned", queue.Find(second.Id)!.Code);
        Assert.Equal(0, runtime.GetSnapshot().Revision);
    }

    /// <summary>租约超时后(含工作者忽略取消)仍限制物理并发，且迟到结果不会提交。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevokedLease_DropsLateOutput_ButContinuesCountingPhysicalSlot(bool cancel)
    {
        var clock = new TestClock();
        var calls = 0;
        await using var runtime = Runtime((_, _) => { calls++; return true; });
        var options = new RuntimeExecutionOptions(leaseTimeout: TimeSpan.FromSeconds(2));
        using var queue = Queue(runtime, clock, options);
        var request = Request();
        var next = Request();
        queue.Enqueue(request);
        queue.Enqueue(next);
        using var late = queue.TryClaim()!;
        if (cancel) Assert.True(queue.Cancel(request.Id));
        else clock.Advance(2);
        queue.Poll();
        var expected = cancel ? ExecutionStatus.Cancelled : ExecutionStatus.Expired;
        Assert.Equal(expected, queue.Find(request.Id)!.Status);
        Assert.True(queue.Find(request.Id)!.RetainsSlot);
        Assert.True(late.CancellationToken.IsCancellationRequested);
        Assert.Null(queue.TryClaim());
        var stale = await late.CompleteAsync(JsonSerializer.SerializeToElement(123));
        Assert.Equal(expected, stale.Status);
        Assert.False(stale.RetainsSlot);
        Assert.Equal(0, calls);
        using var active = queue.TryClaim()!;
        Assert.Equal(next.Id, active.Request.Id);
        Assert.Equal(ExecutionStatus.Succeeded, (await active.CompleteAsync()).Status);
        Assert.Equal(1, calls);
    }

    /// <summary>独立有效期能撤销短命的后入队请求，系统墙钟跳变不产生技术到期。</summary>
    [Fact]
    public async Task Request_ExpiresUsingMonotonicTime_WithoutHeadOfLineBlocking()
    {
        var clock = new TestClock();
        await using var runtime = Runtime();
        using var queue = Queue(runtime, clock, new(maxQueueWait: TimeSpan.FromSeconds(8),
            debounce: TimeSpan.FromSeconds(2), leaseTimeout: TimeSpan.FromSeconds(8)));
        var longer = Request();
        var shorter = new RuntimeExecutionRequest(Guid.NewGuid(), validFor: TimeSpan.FromSeconds(1));
        queue.Enqueue(longer);
        queue.Enqueue(shorter);
        clock.Utc = Origin.AddDays(20);
        Assert.Null(queue.TryClaim());
        Assert.Equal(ExecutionStatus.Queued, queue.Find(shorter.Id)!.Status);
        clock.Advance(1);
        Assert.Equal("request_expired", queue.Find(shorter.Id)!.Code);
        Assert.Equal(ExecutionStatus.Queued, queue.Find(longer.Id)!.Status);
        clock.Advance(7);
        Assert.Equal("queue_expired", queue.Find(longer.Id)!.Code);
    }

    /// <summary>世界可独立推进；授权被撤回后，旧版本结果在写队列按最新状态拒绝。</summary>
    [Fact]
    public async Task Result_ValidatesAgainstLatestDomainState_NotLeasedSnapshot()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long? validatedRevision = null;
        await using var runtime = new RuntimeCoordinator(Origin, [
            new(Sensor, "authorize", (tx, _) => { tx.SetState("permit", JsonSerializer.SerializeToElement(true)); return true; }),
            new(Sensor, "revoke", (tx, _) => { tx.RemoveState("permit"); return true; }),
            new(Sensor, "result", (tx, command) =>
            {
                tx.SetState("would-write", command.Payload!.Value.GetProperty("result"));
                validatedRevision = tx.BaseSnapshot.Revision;
                return tx.ReadState("permit") is not null;
            })
        ]);
        var clock = new TestClock();
        var client = runtime.Bind(Sensor);
        using var queue = Queue(runtime, clock);
        Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(Command("authorize"))).Status);
        queue.Enqueue(new RuntimeExecutionRequest(Guid.NewGuid(), relatedRevision: 1));
        using var lease = queue.TryClaim()!;
        var stalledWorker = WorkOutsideRuntime();
        await entered.Task.WaitAsync(Deadline);
        try
        {
            await runtime.AdvanceToAsync(Origin.AddHours(2)).AsTask().WaitAsync(Deadline);
            Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(Command("revoke"))).Status);
            Assert.Equal(3, runtime.GetSnapshot().Revision);
        }
        finally { release.TrySetResult(); }
        var completion = await stalledWorker.WaitAsync(Deadline);
        Assert.Equal(ExecutionStatus.ResultRejected, completion.Status);
        Assert.Equal(RuntimeCommandStatus.Rejected, completion.CommandResult!.Value.Status);
        Assert.Equal(3, validatedRevision);
        var latest = runtime.GetSnapshot();
        Assert.Equal(Origin.AddHours(2), latest.Now);
        Assert.False(latest.TryReadState(Sensor, "would-write", out _));
        Assert.False(completion.RetainsSlot);

        async Task<RuntimeExecutionReceipt> WorkOutsideRuntime()
        {
            entered.TrySetResult();
            await release.Task;
            return await lease.CompleteAsync(JsonSerializer.SerializeToElement("late"));
        }
    }

    /// <summary>结果深克隆，重复交付只进一次；正在验证的请求不被组端撤销。</summary>
    [Fact]
    public async Task Delivery_UsesBoundOwnerAndExactlyOneRuntimeCommandPerLease()
    {
        using var release = new ManualResetEventSlim();
        var received = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid noticedId = default;
        await using var runtime = Runtime((tx, command) =>
        {
            var payload = command.Payload!.Value;
            noticedId = payload.GetProperty("requestId").GetGuid();
            tx.SetState("reply", payload.GetProperty("result"));
            received.TrySetResult(payload);
            return release.Wait(Deadline);
        });
        var clock = new TestClock();
        using var queue = Queue(runtime, clock);
        RuntimeExecutionRequest request;
        using (var json = JsonDocument.Parse("""{"inputs":[1,2]}"""))
            request = new(Guid.NewGuid(), "replay", relatedRevision: 0, payload: json.RootElement);
        queue.Enqueue(request);
        using var lease = queue.TryClaim()!;
        Task<RuntimeExecutionReceipt> completing;
        using (var json = JsonDocument.Parse("""{"nested":[7]}"""))
            completing = lease.CompleteAsync(json.RootElement).AsTask();
        try
        {
            var payload = await received.Task.WaitAsync(Deadline);
            Assert.Equal(2, payload.GetProperty("request").GetProperty("inputs")[1].GetInt32());
            Assert.Equal(0, payload.GetProperty("relatedRevision").GetInt64());
            Assert.Equal(ExecutionStatus.Completing, (await lease.CompleteAsync()).Status);
            Assert.False(queue.Cancel(request.Id));
            clock.Advance(120);
            queue.Poll();
            Assert.Equal(ExecutionStatus.Completing, queue.Find(request.Id)!.Status);
        }
        finally { release.Set(); }
        var done = await completing.WaitAsync(Deadline);
        Assert.Equal(ExecutionStatus.Succeeded, done.Status);
        Assert.Equal(request.Id, noticedId);
        Assert.Equal(done, await lease.CompleteAsync());
        var committed = runtime.GetSnapshot();
        Assert.Equal(1, committed.Revision);
        Assert.True(committed.TryReadState(Sensor, "reply", out var entry));
        Assert.Equal(7, entry!.Value.GetProperty("nested")[0].GetInt32());
    }

    /// <summary>历史可被逐出，但物理未释放的撤销租约绝不能误作用于后来的同 ID 新申请。</summary>
    [Fact]
    public async Task History_IsBounded_AndOldLeaseCannotAffectReusedIdAfterEviction()
    {
        var clock = new TestClock();
        await using var runtime = Runtime();
        using var queue = Queue(runtime, clock, new(historyCapacity: 1));
        var original = new RuntimeExecutionRequest(Guid.NewGuid(), "key");
        queue.Enqueue(original);
        using var obsolete = queue.TryClaim()!;
        queue.Cancel(original.Id);
        var idle = Request();
        queue.Enqueue(idle);
        queue.Cancel(idle.Id);
        Assert.True(queue.Find(original.Id)!.RetainsSlot);
        obsolete.Dispose();
        Assert.Null(queue.Find(idle.Id));
        var evicts = Request();
        queue.Enqueue(evicts);
        queue.Cancel(evicts.Id);
        Assert.Null(queue.Find(original.Id));
        Assert.Equal(ExecutionAdmission.Enqueued, queue.Enqueue(original).Admission);
        using var replacement = queue.TryClaim()!;
        Assert.Equal("stale_lease", (await obsolete.CompleteAsync()).Code);
        Assert.Equal(ExecutionStatus.Leased, queue.Find(original.Id)!.Status);
        Assert.Equal(ExecutionStatus.Succeeded, (await replacement.CompleteAsync()).Status);
        Assert.Equal(1, runtime.GetSnapshot().Revision);
    }

    /// <summary>执行组与已提交状态分离，失败的事务不能直接向执行组排入工作。</summary>
    [Fact]
    public async Task RuntimeCallback_CannotBypassCommitByEnqueuingExternalWork()
    {
        RuntimeExecutionQueue? queue = null;
        var request = Request();
        await using var runtime = Runtime((_, _) => { queue!.Enqueue(request); return true; });
        using (queue = Queue(runtime, new TestClock()))
        {
            Assert.Equal(RuntimeCommandStatus.Fault, (await runtime.Bind(Sensor).ExecuteAsync(Command("result"))).Status);
            Assert.Null(queue.Find(request.Id));
            Assert.Equal(0, runtime.GetSnapshot().Revision);
        }
    }

    /// <summary>关闭后派发失败显示终态；释放执行组会撤销其未完成请求，而非伪造成功。</summary>
    [Fact]
    public async Task Shutdown_LeavesExplicitFailureAndCannotProduceNewClaims()
    {
        await using var runtime = Runtime();
        using var queue = Queue(runtime, new TestClock());
        queue.Enqueue(Request());
        using var lease = queue.TryClaim()!;
        await runtime.DisposeAsync();
        var failed = await lease.CompleteAsync();
        Assert.Equal(ExecutionStatus.Failed, failed.Status);
        Assert.Equal("runtime_closed", failed.Code);
        var pending = Request();
        queue.Enqueue(pending);
        queue.Dispose();
        Assert.Equal(ExecutionStatus.Cancelled, queue.Find(pending.Id)!.Status);
        Assert.Throws<ObjectDisposedException>(() => queue.TryClaim());
    }

    /// <summary>请求从排队起的总有效期也会撤回已领租约；故障的取消回调不锁住组，也不影响释放。</summary>
    [Fact]
    public async Task RequestLifetime_AlsoAppliesAfterClaim_AndFaultyCancellationCallbackIsIsolated()
    {
        var clock = new TestClock();
        await using var runtime = Runtime();
        using var queue = Queue(runtime, clock, new(debounce: TimeSpan.FromSeconds(2), leaseTimeout: TimeSpan.FromSeconds(20)));
        var request = new RuntimeExecutionRequest(Guid.NewGuid(), validFor: TimeSpan.FromSeconds(3));
        queue.Enqueue(request);
        clock.Advance(2);
        using var lease = queue.TryClaim()!;
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lease.CancellationToken.Register(() =>
        {
            if (queue.Find(request.Id)?.Status == ExecutionStatus.Expired)
                ran.TrySetResult();
            throw new InvalidOperationException("test cancellation callback failure");
        });
        clock.Advance(1);
        queue.Poll();
        await ran.Task.WaitAsync(Deadline);
        var released = lease.Fail("reported_after_timeout");
        Assert.Equal(ExecutionStatus.Expired, released.Status);
        Assert.Equal("request_expired", released.Code);
        Assert.False(released.RetainsSlot);
        Assert.Equal(0, runtime.GetSnapshot().Revision);
    }

    private static RuntimeCoordinator Runtime(Func<RuntimeTransaction, RuntimeCommand, bool>? handler = null) =>
        new(Origin, [new(Sensor, "result", handler ?? ((_, _) => true))]);

    private static RuntimeExecutionQueue Queue(RuntimeCoordinator runtime, TestClock clock, RuntimeExecutionOptions? options = null) =>
        new(runtime.Bind(Sensor), "result", options, clock);

    private static RuntimeExecutionRequest Request() => new(Guid.NewGuid());
    private static RuntimeCommand Command(string name) => new(Guid.NewGuid(), name);

    private sealed class TestClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal DateTimeOffset Utc { get; set; } = Origin;
        public override DateTimeOffset GetUtcNow() => Utc;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        internal void Advance(int seconds) => Interlocked.Add(ref _timestamp, seconds * TimestampFrequency);
    }
}
