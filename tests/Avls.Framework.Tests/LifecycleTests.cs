// ============================================================================
// 模块分层：Test - Avls.Framework.Tests
// 文件职责：以插件交付、取消回调和真实宿主队列为屏障，验证 F-T01 至 F-T12 的生命周期契约。
// ============================================================================

namespace Avls.Framework.Tests;

/// <summary>控制资源交付和释放时序，失败项不得收到停止调用。</summary>
/// <param name="start">启动行为，正常返回即完成资源交付。</param>
/// <param name="stop">已交付资源的释放行为。</param>
[Plugin("cycle.probe")]
internal sealed partial class LifecycleProbe(Func<CancellationToken, ValueTask> start, Func<ValueTask> stop)
    : IAvlsPlugin, IPluginLifetime
{
    /// <summary>把成功交付与启动失败的分界交给测试控制。</summary>
    /// <param name="stopping">应用发布的原始停止令牌。</param>
    /// <returns>本次受控启动任务。</returns>
    public ValueTask StartAsync(CancellationToken stopping) => start(stopping);

    /// <summary>由测试记录逆序释放、挂起清理或注入错误。</summary>
    /// <returns>已交付资源的释放任务。</returns>
    public ValueTask StopAsync() => stop();
}

/// <summary>通过真实的内核演化回调人工控制宿主切片进度。</summary>
/// <param name="entered">驱动进入单步后发布的信号。</param>
/// <param name="release">允许当前单步提交的门闩。</param>
[Plugin("cycle.barrier")]
internal sealed partial class ShutdownBarrier(TaskCompletionSource entered, ManualResetEventSlim release) : IAvlsPlugin
{
    /// <summary>阻塞已经开始的单步，使后续 Execute 确定停留在接纳队列。</summary>
    /// <param name="builder">只允许观察者排入标记命令。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("note", "observer", Access.Execute);
        builder.EvolveFromBefore(_ =>
        {
            entered.TrySetResult();
            release.Wait();
        });
    }

    [Transaction("note", Modes = Access.Execute, Description = "验证关闭时队列请求未被执行"), Export]
    private void Note(PluginTransactionContext ctx) => throw new InvalidOperationException("排队命令不得进入处理器。");
}

/// <summary>覆盖启动期停止、成功前缀、清理结果共享及宿主关闭顺序。</summary>
/// <remarks>只用显式事件安排先后次序，超时仅在缺陷导致无法前进时终止测试。</remarks>
public sealed class LifecycleTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    // 事件发布只改变任务状态，避免在停止回调或宿主驱动栈上执行断言。
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>F-T01、F-T02。两种停止入口都应直接通知未交付资源的第二个插件。</summary>
    /// <param name="run">通过 Run 的外部令牌取消，或直接停止启动中的应用。</param>
    /// <returns>等待启动和关闭双方收尾。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopReachesPendingStart(bool run)
    {
        List<string> order = [];
        var entered = Signal();
        var release = Signal();
        using var external = new CancellationTokenSource();
        await using var app = AvlsApplication.CreateBuilder().AddPlugin(new LifetimeOne(order))
            .AddPlugin(new LifecycleProbe(async token =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(token);
            }, () => { order.Add("stop-probe"); return ValueTask.CompletedTask; })).Build();
        var startup = run ? app.RunAsync(external.Token) : app.StartAsync();
        try
        {
            await entered.Task.WaitAsync(Guard);
            if (run) external.Cancel();
            var close = run ? startup : app.StopAsync();
            Assert.True(app.Stopping.IsCancellationRequested);
            if (!run)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup.WaitAsync(Guard));
            await close.WaitAsync(Guard);
            Assert.Equal(["one", "stop-one"], order);
        }
        finally { release.TrySetResult(); }
    }

    /// <summary>插件提前报告取消不能因后续清理置位 Stopping 而被 Run 当作正常退出。</summary>
    /// <param name="attachToken">是否附带尚未取消的应用令牌。</param>
    /// <returns>验证启动错误的原始身份以及清理后的停止状态。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PluginCancellationBeforeStopIsNotSuccessfulRun(bool attachToken)
    {
        OperationCanceledException? failure = null;
        await using var app = AvlsApplication.CreateBuilder().AddPlugin(new LifecycleProbe(token =>
        {
            failure = new OperationCanceledException(attachToken ? token : default);
            throw failure;
        }, () => throw new InvalidOperationException("未交付的插件不应被停止。"))).Build();

        var observed = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => app.RunAsync().WaitAsync(Guard));
        Assert.Same(failure, observed);
        Assert.True(app.Stopping.IsCancellationRequested);
    }

    /// <summary>插件以不携带令牌的任务响应已发布的停止请求时，Run 仍正常结束。</summary>
    /// <returns>等待插件启动任务取消和应用清理完成。</returns>
    [Fact]
    public async Task RunAcceptsTokenlessCancellationFromStoppingCallback()
    {
        var entered = Signal();
        var pending = Signal();
        using var external = new CancellationTokenSource();
        await using var app = AvlsApplication.CreateBuilder().AddPlugin(new LifecycleProbe(async token =>
        {
            using var registration = token.Register(() => pending.TrySetCanceled());
            entered.TrySetResult();
            await pending.Task;
        }, () => throw new InvalidOperationException("未交付的插件不应被停止。"))).Build();
        var run = app.RunAsync(external.Token);
        try
        {
            await entered.Task.WaitAsync(Guard);
            external.Cancel();
            await run.WaitAsync(Guard);
            Assert.True(pending.Task.IsCanceled);
        }
        finally { pending.TrySetResult(); }
    }

    /// <summary>F-T03。预取消使未启动应用直接关闭，不创建定时器。</summary>
    /// <returns>等待运行入口完成并核实不能重启。</returns>
    [Fact]
    public async Task PreCancelledRunSkipsAllPluginsAndClock()
    {
        var clock = new PulseClock();
        List<string> order = [];
        await using var app = AvlsApplication.CreateBuilder().UseRealTimeClock(source: clock)
            .AddPlugin(new LifetimeOne(order)).Build();
        await app.RunAsync(new CancellationToken(true)).WaitAsync(Guard);
        Assert.Empty(order);
        Assert.Equal(TimeSpan.Zero, clock.Interval);
        await Assert.ThrowsAsync<InvalidOperationException>(app.StartAsync);
    }

    /// <summary>F-T04、F-T05、F-T06、F-T12。等待不合作插件实际交还资源，不允许排队启动或发布时钟。</summary>
    /// <param name="last">本插件是否已经是最后一项，覆盖进入运行阶段和继续启动两处检查。</param>
    /// <returns>等待两次启动和唯一一次清理。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopWaitsForResourceHandoffAndPreventsRestart(bool last)
    {
        var clock = new PulseClock();
        List<string> order = [];
        var entered = Signal();
        var release = Signal();
        var builder = AvlsApplication.CreateBuilder().UseRealTimeClock(source: clock)
            .AddPlugin(new LifecycleProbe(async _ =>
            {
                order.Add("start");
                entered.SetResult();
                await release.Task;
                order.Add("handoff");
            }, () => { order.Add("stop"); return ValueTask.CompletedTask; }));
        if (!last) builder.AddPlugin(new LifetimeOne(order));
        await using var app = builder.Build();
        var first = app.StartAsync();
        Task second, close;
        try
        {
            await entered.Task.WaitAsync(Guard);
            second = app.StartAsync();
            close = app.StopAsync();
            Assert.True(app.Stopping.IsCancellationRequested);
            Assert.False(first.IsCompleted);
            Assert.False(close.IsCompleted);
            Assert.Equal(["start"], order);
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Guard));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Guard));
        await close.WaitAsync(Guard);
        Assert.Equal(["start", "handoff", "stop"], order);
        Assert.Equal(TimeSpan.Zero, clock.Interval);
        await Assert.ThrowsAsync<InvalidOperationException>(app.StartAsync);
    }

    /// <summary>F-T07、F-T08。清理中途抛错仍继续逆序释放，运行入口与并发停止看到同一次失败。</summary>
    /// <returns>等待所有加入者并验证事后重复关闭成功。</returns>
    [Fact]
    public async Task ConcurrentStopsAndRunObserveFailureOnlyOnce()
    {
        List<string> order = [];
        var entered = Signal();
        var release = Signal();
        var error = new InvalidOperationException("释放失败");
        await using var app = AvlsApplication.CreateBuilder().UseManualClock()
            .AddPlugin(new LifetimeOne(order)).AddPlugin(new LifecycleProbe(_ => ValueTask.CompletedTask, async () =>
            {
                order.Add("stop-probe");
                entered.SetResult();
                await release.Task;
                throw error;
            })).Build();
        await app.StartAsync();
        var run = app.RunAsync();
        var first = app.StopAsync();
        Task second;
        try
        {
            await entered.Task.WaitAsync(Guard);
            second = app.StopAsync();
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Assert.False(run.IsCompleted);
        }
        finally { release.TrySetResult(); }
        foreach (var observer in new[] { first, second, run })
        {
            var failure = await Assert.ThrowsAsync<AggregateException>(() => observer.WaitAsync(Guard));
            Assert.Same(error, Assert.Single(failure.InnerExceptions));
        }
        await app.StopAsync();
        Assert.Equal(["one", "stop-probe", "stop-one"], order);
    }

    /// <summary>F-T09。保留真实启动异常、取消回调错误和前缀释放错误。未交付的插件不得收到停止。</summary>
    /// <returns>等待逆序收尾并逐项核实错误。</returns>
    [Fact]
    public async Task StartupFailurePreservesEveryIndependentCleanupError()
    {
        List<string> order = [];
        var release = new InvalidOperationException("释放失败");
        var callback = new InvalidOperationException("回调失败");
        await using var app = AvlsApplication.CreateBuilder()
            .AddPlugin(new LifecycleProbe(_ => ValueTask.CompletedTask, () => throw release))
            .AddPlugin(new LifetimeTwo(order)).Build();
        using var registration = app.Stopping.Register(() => throw callback);
        var failure = await Assert.ThrowsAsync<AggregateException>(() => app.RunAsync().WaitAsync(Guard));
        var errors = failure.Flatten().InnerExceptions;
        Assert.Equal(3, errors.Count);
        Assert.Contains(callback, errors);
        Assert.Contains(release, errors);
        Assert.Contains(errors, error => error.Message == "启动中断");
        Assert.Equal(["two"], order);
        await app.StopAsync();
    }

    /// <summary>F-T09。外部取消不能吞掉同时发生的普通启动错误。</summary>
    /// <returns>等待运行入口原样传播插件错误。</returns>
    [Fact]
    public async Task ExternalCancellationDoesNotMaskInvalidOperation()
    {
        using var external = new CancellationTokenSource();
        var failure = new InvalidOperationException("资源交付失败");
        await using var app = AvlsApplication.CreateBuilder().AddPlugin(new LifecycleProbe(_ =>
        {
            external.Cancel();
            throw failure;
        }, () => throw new InvalidOperationException("失败项不能收到停止。"))).Build();
        var observed = await Assert.ThrowsAsync<InvalidOperationException>(() => app.RunAsync(external.Token).WaitAsync(Guard));
        Assert.Same(failure, observed);
    }

    /// <summary>F-T10。停止回调等待真实排队请求。宿主须先关闭接纳，即使当前单步还不能返回。</summary>
    /// <returns>等待排队回执、回调退出和在途单步依次收尾。</returns>
    [Fact]
    public async Task HostClosesQueuedExecuteBeforeWaitingForCancellationCallback()
    {
        var entered = Signal();
        var exited = Signal();
        using var release = new ManualResetEventSlim();
        using var settled = new ManualResetEventSlim();
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("observer")
            .AddPlugin(new ShutdownBarrier(entered, release)).Build();
        await app.StartAsync();
        var client = app.Client("observer");
        var advance = app.AdvanceToAsync(TimeSpan.FromSeconds(1));
        // 注册必须存活到 finally 放行屏障之后，避免失败路径先释放注册而反向等待回调。
        using var registration = app.Stopping.Register(() =>
        {
            settled.Wait();
            exited.TrySetResult();
        });
        Task close;
        try
        {
            await entered.Task.WaitAsync(Guard);
            var queued = client.ExecuteAsync(new("cycle.barrier.note"));
            Assert.Equal(1, app.PendingIngressCount);
            close = app.StopAsync();
            Assert.Equal(CallStatus.Closed, (await queued.WaitAsync(Guard)).Status);
            settled.Set();
            await exited.Task.WaitAsync(Guard);
            Assert.False(close.IsCompleted);
        }
        finally
        {
            settled.Set();
            release.Set();
        }
        await advance.WaitAsync(Guard);
        await close.WaitAsync(Guard);
    }

    /// <summary>F-T11。首次取消发布后的回调尚未返回时，后来加入的停止也不能提前完成。</summary>
    /// <returns>等待两个停止调用都观察到回调退出。</returns>
    [Fact]
    public async Task SecondStopWaitsForFirstCancellationCallbacks()
    {
        var entered = Signal();
        using var release = new ManualResetEventSlim();
        List<string> order = [];
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().AddPlugin(new LifetimeOne(order)).Build();
        await app.StartAsync();
        using var registration = app.Stopping.Register(() =>
        {
            entered.TrySetResult();
            release.Wait();
        });
        var first = app.StopAsync();
        Task second;
        try
        {
            await entered.Task.WaitAsync(Guard);
            second = app.StopAsync();
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Assert.Equal(["one"], order);
        }
        finally { release.Set(); }
        await Task.WhenAll(first, second).WaitAsync(Guard);
        Assert.Equal(["one", "stop-one"], order);
    }

    /// <summary>F-T05。让停止在运行阶段认领前或认领后发生，验证计时器未创建或已经退出。</summary>
    /// <param name="before">在首次时间采样中停止，否则在创建计时器时停止。</param>
    /// <returns>等待时钟和关闭完成。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopRacingWithClockPublicationCannotLeaveAnOrphan(bool before)
    {
        var entered = Signal();
        using var release = new ManualResetEventSlim();
        var source = new PublicationClock(before, entered, release);
        await using var app = AvlsApplication.CreateBuilder().UseRealTimeClock(source: source)
            .AddPlugin(new LifetimeOne([])).Build();
        // 两个时间源接口都是同步的，独立线程阻塞时，停止仍须能取得短锁并发布令牌。
        var start = Task.Run(app.StartAsync);
        Task stop;
        try
        {
            await entered.Task.WaitAsync(Guard);
            var notified = Signal();
            using var registration = app.Stopping.Register(() => notified.TrySetResult());
            stop = Task.Run(app.StopAsync);
            await notified.Task.WaitAsync(Guard);
            Assert.False(stop.IsCompleted);
        }
        finally { release.Set(); }
        if (before) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(Guard));
        else await start.WaitAsync(Guard);
        await stop.WaitAsync(Guard);
        Assert.Equal(!before, source.Created);
        Assert.True(app.ClockCompletion.IsCompletedSuccessfully);
    }

    // 仅在指定的同步调用中挂起。真实计时器永不触发，测试时序完全由门闩决定。
    private sealed class PublicationClock(bool before, TaskCompletionSource entered, ManualResetEventSlim release) : TimeProvider
    {
        internal bool Created { get; private set; }

        /// <summary>第一次取样发生在运行阶段认领前。</summary>
        /// <returns>固定单调原点。</returns>
        public override long GetTimestamp()
        {
            if (before) Pause();
            return 0;
        }

        /// <summary>计时器由已经认领运行阶段的启动者创建。</summary>
        /// <param name="callback">自动驱动唤醒回调。</param>
        /// <param name="state">框架传入的回调状态。</param>
        /// <param name="dueTime">真实时间不触发首次唤醒。</param>
        /// <param name="period">真实时间不触发周期唤醒。</param>
        /// <returns>需要由时钟退出路径释放的定时器。</returns>
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Created = true;
            if (!before) Pause();
            return System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        private void Pause()
        {
            entered.TrySetResult();
            release.Wait();
        }
    }
}
