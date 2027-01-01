// ============================================================================
// 模块分层：Test - 宿主基础设施（Avls.Kernel.Tests.Runtime.Execution）
// 文件职责：验证推进接替的安全点、宿主异常时各位置请求的结算与关闭资源所有权。
// ============================================================================

using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using static Avls.Kernel.Tests.Runtime.Execution.TestPayload;

namespace Avls.Kernel.Tests.Runtime.Execution;

/// <summary>通过可控回调确定认领与提交顺序，不依赖线程调度速度。</summary>
public sealed class HostInfrastructureTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    /// <summary>带版本的单步在安全点核对，旧步已认领但仍未发布时不能抢先按旧判断登记。</summary>
    /// <param name="cancel">是否在旧步持有切片门时取消后继。</param>
    /// <returns>等待旧步发布和后继拒用旧版本，之后按新版本正常推进。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConditionalStepRechecksAtSafePoint(bool cancel)
    {
        using var release = new ManualResetEventSlim();
        using var stop = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = new KernelRuntimeBuilder();
        var owner = builder.RegisterOwner(new("single"), new("owner"));
        builder.RegisterEvolution(owner, (_, _) =>
        {
            entered.TrySetResult();
            if (!release.Wait(Guard)) throw new TimeoutException("未放行前一步。");
        });
        using var runtime = builder.Build();
        using var host = new BoundedKernelHost(runtime);
        var first = host.AdvanceToAsync(new(100));
        Task<AdvanceReceipt?> next;
        try
        {
            await entered.Task.WaitAsync(Guard);
            next = host.TryAdvanceOneAsync(new(999), Revision.Zero, stop.Token);
            Assert.False(next.IsCompleted);
            if (cancel)
            {
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(Guard));
            }
        }
        finally { release.Set(); }
        Assert.Equal(ExecutionStopReason.Completed, (await first.WaitAsync(Guard)).StopReason);
        if (!cancel) Assert.Null(await next.WaitAsync(Guard));
        Assert.Equal(new LogicalInstant(100), runtime.Now);
        var accepted = await host.TryAdvanceOneAsync(new(999), runtime.Revision).WaitAsync(Guard);
        Assert.Equal(ExecutionStopReason.Completed, accepted!.StopReason);
        Assert.Equal(new LogicalInstant(999), runtime.Now);
    }

    /// <summary>版本检查后入队的输入占用本次唯一提交，不能再按外部查到的旧判断走正时间。</summary>
    /// <returns>验证先接纳、再观察、重新选择边界和关闭后响应。</returns>
    [Fact]
    public async Task ConditionalStepYieldsToConcurrentAdmission()
    {
        using var world = new Fixture();
        var host = world.Host;
        var step = host.TryAdvanceOneAsync(new(999), Revision.Zero);
        var scheduled = world.Schedule();
        host.PumpOnce();
        Assert.Equal(AdmissionStatus.Accepted, (await scheduled.WaitAsync(Guard)).Status);
        var result = Assert.IsType<AdvanceReceipt>(await step.WaitAsync(Guard));
        Assert.Equal(ExecutionStopReason.BudgetExhausted, result.StopReason);
        Assert.Equal(BudgetLimit.Commits, result.Limit);
        Assert.Equal(LogicalInstant.Zero, result.EndNow);
        Assert.Equal(0, result.StepsExecuted);
        Assert.Single(result.Commits);
        Assert.Null(await host.TryAdvanceOneAsync(new(999), Revision.Zero).WaitAsync(Guard));
        var renewed = host.TryAdvanceOneAsync(new(999), result.EndRevision);
        host.PumpOnce();
        Assert.Equal(new LogicalInstant(100), (await renewed.WaitAsync(Guard))!.EndNow);
        await host.CloseAsync().WaitAsync(Guard);
        Assert.Equal(ExecutionStopReason.Closed,
            (await host.TryAdvanceOneAsync(new(999), Revision.Zero).WaitAsync(Guard))!.StopReason);
    }

    /// <summary>H-T01～04：旧单步可以提交，新请求从取得处理权的时刻开始统计，过期只影响本次任务。</summary>
    /// <param name="automatic">是否运行后台驱动。</param>
    /// <param name="target">接替请求的目标，分别覆盖过去、同刻与未来。</param>
    /// <param name="cancelFirst">在放行旧步之前让接替取消先获得完成权。</param>
    /// <returns>在本组交错顺序的所有断言结束后完成。</returns>
    [Theory]
    [InlineData(true, 50, false)]
    [InlineData(false, 50, false)]
    [InlineData(false, 100, false)]
    [InlineData(false, 150, false)]
    [InlineData(false, 50, true)]
    public async Task AdvanceHandoffUsesPublishedTimeAtClaim(bool automatic, int target, bool cancelFirst)
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = new KernelRuntimeBuilder();
        var owner = builder.RegisterOwner(new("handoff"), new("owner"));
        var command = builder.RegisterTransaction(owner, new("handoff"), new("work"),
            FunctionOf<int, int>((_, number) => number), TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));
        builder.RegisterEvolution(owner, (_, _) =>
        {
            entered.TrySetResult();
            if (!release.Wait(Guard)) throw new TimeoutException("未放行旧推进。");
        });
        using var runtime = builder.Build();
        using var host = new BoundedKernelHost(runtime, autoDrive: automatic);
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();
        if (target == 100)
        {
            var due = host.SubmitScheduleAsync(runtime.CreateClient(owner), command, Pack(1), new(100));
            host.PumpOnce();
            Assert.Equal(AdmissionStatus.Accepted, (await due.WaitAsync(Guard)).Status);
        }

        var first = host.AdvanceToAsync(new(100), firstCancellation.Token);
        var pump = automatic ? Task.CompletedTask : Task.Run(host.PumpOnce);
        Task<AdvanceReceipt> second;
        try
        {
            await entered.Task.WaitAsync(Guard);
            await firstCancellation.CancelAsync().WaitAsync(Guard);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Guard));
            Assert.Equal(LogicalInstant.Zero, host.GetSnapshot().Now);
            second = host.AdvanceToAsync(new(target), secondCancellation.Token);
            if (cancelFirst)
            {
                await secondCancellation.CancelAsync().WaitAsync(Guard);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Guard));
            }
        }
        finally
        {
            release.Set();
        }
        await pump.WaitAsync(Guard);

        if (target == 50)
        {
            if (cancelFirst) Assert.True(second.IsCanceled);
            else await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => second.WaitAsync(Guard));
            Assert.Equal(new LogicalInstant(100), host.GetSnapshot().Now);
            Assert.Equal(new Revision(1), host.GetSnapshot().Revision);
            Assert.Throws<ArgumentOutOfRangeException>(() => { _ = host.AdvanceToAsync(new(50)); });
        }
        else
        {
            var result = await second.WaitAsync(Guard);
            Assert.Equal(ExecutionStopReason.Completed, result.StopReason);
            Assert.Equal(new LogicalInstant(100), result.StartNow);
            Assert.Equal(new LogicalInstant(target), result.EndNow);
            Assert.Equal(new Revision(target == 100 ? 2 : 1), result.StartRevision);
            var commit = Assert.Single(result.Commits);
            Assert.Equal(result.EndRevision, commit.Revision);
            Assert.Equal(1, result.StepsExecuted);
            if (target == 100) Assert.Equal(CommitSource.ScheduledWork, commit.Source);
            Assert.Empty(host.GetPendingWorkSnapshot());
        }

        // 过期判定已胜出后再取消旧令牌，不能摘掉后继槽位或改变已有终态。
        Assert.Equal(RuntimeStatus.Running, host.Status);
        var next = host.AdvanceToAsync(new(200));
        await secondCancellation.CancelAsync().WaitAsync(Guard);
        if (!automatic) host.PumpOnce();
        Assert.Equal(new LogicalInstant(200), (await next.WaitAsync(Guard)).EndNow);
        if (target == 50 && !cancelFirst) Assert.True(second.IsFaulted);
    }
    // 明确持有租约用于断言资源归还；故障宿主不能用 using 重复抛出关闭异常遮盖断言。
    private sealed class Fixture : IDisposable
    {
        private readonly KernelRuntime _runtime;
        private readonly RuntimeClient _client;
        private readonly TransactionHandle _command;
        internal readonly KernelDriverLease Lease;
        internal readonly BoundedKernelHost Host;

        internal Fixture(bool automatic = false, int maxWork = 256)
        {
            var builder = new KernelRuntimeBuilder(new() { MaxSameInstantWork = maxWork });
            var owner = builder.RegisterOwner(new("infra"), new("owner"));
            _command = builder.RegisterTransaction(owner, new("infra"), new("run"),
                FunctionOf<int, int>((_, number) => number),
                TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable,
                new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));
            _runtime = builder.Build();
            _client = _runtime.CreateClient(owner);
            Lease = _runtime.AcquireDriverLease();
            Host = new BoundedKernelHost(Lease, new() { MaxIngressAdmissionsPerBatch = 3 }, automatic);
        }

        internal Task<ExecuteReceipt> Execute(CancellationToken ct = default) =>
            Host.SubmitExecuteAsync(_client, _command, Pack(42), ct);

        internal Task<AdmissionReceipt> Schedule() =>
            Host.SubmitScheduleAsync(_client, _command, Pack(1), new(100));

        internal async Task AssertReleased()
        {
            Assert.True(Lease.IsDisposed);
            Assert.Equal(RuntimeStatus.Closed, _runtime.Status);
            Assert.Equal(0, Host.PendingIngressCount);
            Assert.Equal(ExecuteStatus.Closed, (await Execute().WaitAsync(Guard)).Status);
        }

        /// <summary>即使旧实现泄漏租约，也在断言完成后回收测试资源。</summary>
        public void Dispose()
        {
            Lease.Dispose();
            _runtime.Dispose();
        }
    }

    private static async Task AssertFailed(Task task, Exception expected)
    {
        Assert.Same(expected, await Record.ExceptionAsync(() => task.WaitAsync(Guard)));
        Assert.True(task.IsFaulted);
    }

    /// <summary>H-T05：第一个真实接纳、第二个等待者、批尾、队尾与推进槽同时存在，禁止伪造关闭回执。</summary>
    /// <returns>在所有请求和资源终态均已验证后完成。</returns>
    [Fact]
    public async Task AdmissionFailureSettlesEveryOwnershipPosition()
    {
        using var world = new Fixture();
        var host = world.Host;
        var error = new ArgumentOutOfRangeException("sentinel");
        var admissions = 0;
        host.TestHook = point =>
        {
            if (point == HostTestPoint.AfterAdmission && ++admissions == 2) throw error;
        };
        var known = world.Schedule();
        var waiter = world.Execute();
        var claimed = host.SubmitCancelAsAdminAsync(default);
        var queued = world.Schedule();
        var advance = host.AdvanceToAsync(new(100));
        Assert.Same(error, Assert.Throws<ArgumentOutOfRangeException>(() => host.PumpOnce()));
        Assert.Equal(AdmissionStatus.Accepted, (await known.WaitAsync(Guard)).Status);
        Assert.Equal(ExecuteStatus.Closed, (await world.Execute().WaitAsync(Guard)).Status);
        await AssertFailed(host.CloseAsync(), error);
        foreach (var task in new Task[] { claimed, queued, waiter, advance })
            await AssertFailed(task, error);
        await world.AssertReleased();
    }

    /// <summary>H-T06：已准备的真实执行及推进回执即使尚未发布，也必须保留同一个提交版本。</summary>
    /// <returns>在所有请求和资源终态均已验证后完成。</returns>
    [Fact]
    public async Task CommittedStepSurvivesFailureBeforeDelivery()
    {
        using var world = new Fixture();
        var host = world.Host;
        var error = new InvalidOperationException("提交后故障");
        host.TestHook = point => { if (point == HostTestPoint.AfterStep) throw error; };
        var execute = world.Execute();
        var advance = host.AdvanceToAsync(new(0), maxSteps: 1);
        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => host.PumpOnce()));
        var receipt = await execute.WaitAsync(Guard);
        Assert.Equal(ExecuteStatus.Committed, receipt.Status);
        Assert.Equal(42, receipt.Result.Unpack<int>());
        var window = await advance.WaitAsync(Guard);
        Assert.Equal(ExecutionStopReason.Completed, window.StopReason);
        Assert.Equal(receipt.SettlementRevision, window.EndRevision);
        await AssertFailed(host.CloseAsync(), error);
        await world.AssertReleased();
    }

    /// <summary>H-T07：中间一项发布故障只能使本项任务失败，后续真实回执仍然发布。</summary>
    /// <returns>在所有请求和资源终态均已验证后完成。</returns>
    [Fact]
    public async Task FailedDeliveryDoesNotSkipRemainingReceipts()
    {
        using var world = new Fixture();
        var host = world.Host;
        var error = new InvalidOperationException("第二项发布失败");
        var index = 0;
        host.TestHook = point => { if (point == HostTestPoint.Deliver && ++index == 2) throw error; };
        var first = world.Schedule();
        var second = world.Schedule();
        var third = world.Schedule();
        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => host.PumpOnce()));
        Assert.Equal(3, index);
        Assert.Equal(AdmissionStatus.Accepted, (await first.WaitAsync(Guard)).Status);
        await AssertFailed(second, error);
        Assert.Equal(AdmissionStatus.Accepted, (await third.WaitAsync(Guard)).Status);
        await AssertFailed(host.CloseAsync(), error);
        await world.AssertReleased();
    }

    /// <summary>H-T08：关闭先到或驱动故障先到，都只能由同一关闭任务回收；额外清理失败按身份聚合。</summary>
    /// <param name="closeFirst">在驱动仍持有切片门时建立关闭任务。</param>
    /// <param name="cleanupFault">在实例已关闭、租约尚未归还时模拟独立清理故障。</param>
    /// <returns>在本组交错顺序的所有断言结束后完成。</returns>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task DriverFaultAndConcurrentCloseShareOneCleanup(bool closeFirst, bool cleanupFault)
    {
        using var world = new Fixture(automatic: true);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = world.Host;
        var error = new InvalidOperationException("驱动故障");
        var cleanup = new ApplicationException("关闭故障");
        var closes = 0;
        host.TestHook = point =>
        {
            if (point == HostTestPoint.AfterAdmission)
            {
                entered.TrySetResult();
                if (!release.Wait(Guard)) throw new TimeoutException("未放行驱动。");
                throw error;
            }
            if (point == HostTestPoint.AfterLeaseClose)
            {
                closes++;
                if (cleanupFault) throw cleanup;
            }
        };
        var execute = world.Execute();
        Task? close = null;
        try
        {
            await entered.Task.WaitAsync(Guard);
            if (closeFirst)
            {
                close = host.CloseAsync();
                Assert.Same(close, host.CloseAsync());
                Assert.False(close.IsCompleted);
            }
        }
        finally
        {
            release.Set();
        }

        // 不主动关闭的路径必须由驱动自行启动清理，否则等待者不能结束。
        await AssertFailed(execute, error);
        close ??= host.CloseAsync();
        if (cleanupFault)
        {
            var aggregate = await Assert.ThrowsAsync<AggregateException>(() => close.WaitAsync(Guard));
            Assert.Equal(new Exception[] { error, cleanup }, aggregate.InnerExceptions);
        }
        else await AssertFailed(close, error);
        Assert.Same(close, host.CloseAsync());
        Assert.Equal(1, closes);
        await world.AssertReleased();
    }

    /// <summary>H-T09：已认领的请求等待真实结算，尚未认领的请求由先摘除者唯一完成。</summary>
    /// <param name="cancelFirst">先取消排队请求或先关闭接纳。</param>
    /// <returns>在本组交错顺序的所有断言结束后完成。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CloseAndCancellationSettleEachRequestOnce(bool cancelFirst)
    {
        using var world = new Fixture(automatic: true);
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = world.Host;
        host.TestHook = point =>
        {
            if (point != HostTestPoint.AfterAdmission) return;
            entered.TrySetResult();
            if (!release.Wait(Guard)) throw new TimeoutException("未放行已接纳工作。");
        };
        var waiter = world.Execute(cancellation.Token);
        Task close;
        try
        {
            await entered.Task.WaitAsync(Guard);
            var queued = world.Execute(cancellation.Token);
            if (cancelFirst) await cancellation.CancelAsync().WaitAsync(Guard);
            close = host.CloseAsync();
            if (!cancelFirst) await cancellation.CancelAsync().WaitAsync(Guard);
            Assert.Equal(cancelFirst ? ExecuteStatus.Cancelled : ExecuteStatus.Closed, (await queued.WaitAsync(Guard)).Status);
            Assert.False(close.IsCompleted);
        }
        finally
        {
            release.Set();
        }
        await close.WaitAsync(Guard);
        Assert.Equal(ExecuteStatus.Closed, (await waiter.WaitAsync(Guard)).Status);
        await world.AssertReleased();
    }

    /// <summary>H-T08：关闭本身报告故障时，同刻预算阻塞等待者仍被唤醒，驱动租约仍被释放。</summary>
    /// <returns>在受阻凭据已释放且资源终态得到验证后完成。</returns>
    [Fact]
    public async Task LeaseCloseFailureStillWakesBlockAndDisposesLease()
    {
        using var world = new Fixture(maxWork: 1);
        var first = world.Execute();
        var second = world.Execute();
        world.Host.PumpOnce();
        Assert.Equal(ExecuteStatus.Committed, (await first.WaitAsync(Guard)).Status);
        Assert.Equal(ExecuteStatus.BudgetExhausted, (await second.WaitAsync(Guard)).Status);
        var block = Assert.IsType<WorkBlock>(world.Host.Blocked);
        Assert.False(block.Released.IsCompleted);
        var error = new InvalidOperationException("关闭后故障");
        world.Host.TestHook = point => { if (point == HostTestPoint.AfterLeaseClose) throw error; };
        await AssertFailed(world.Host.CloseAsync(), error);
        await block.Released.WaitAsync(Guard);
        Assert.Null(world.Host.Blocked);
        await world.AssertReleased();
    }
}
