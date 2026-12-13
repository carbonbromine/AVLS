// ============================================================================
// 模块分层：Test - Hosting 与 Framework 联合关闭（Avls.Kernel.Tests.Runtime.Execution）
// 文件职责：验证真实驱动故障、取消回调和插件释放出错时的错误归属与关闭幂等性。
// ============================================================================

using System.Reflection;
using Avls.Framework;
using Avls.Hosting;

namespace Avls.Kernel.Tests.Runtime.Execution;

/// <summary>仅在宿主边界注入异常，用公开的关闭结果验证跨层收尾。</summary>
public sealed class HostLifecycleIntegrationTests
{
    /// <summary>插件在交还资源时报告独立错误，借此确认框架没有因宿主故障跳过插件。</summary>
    /// <param name="onStop">测试持有的释放动作，每个成功启动的实例只允许执行一次。</param>
    [Plugin("shutdown.probe")]
    private sealed class ShutdownProbe(Action onStop) : IAvlsPlugin, IPluginLifetime
    {
        // 在启动前安装可控演化动作，回调内仅探测重入防线，不等待关闭任务。
        internal Action? Evolve { get; init; }

        /// <summary>接入可选的演化回调，供外部线程与回调线程安排关闭顺序。</summary>
        /// <param name="builder">本插件的声明作用域。</param>
        public void Configure(PluginBuilder builder)
        {
            if (Evolve is { } evolve) builder.EvolveFromBefore(_ => evolve());
        }

        /// <summary>无需注册业务能力，避免将业务处理失败混入宿主故障。</summary>
        /// <param name="builder">本插件的装配作用域。</param>
        public void Declare(PluginBuilder builder) { }

        /// <summary>正常交付资源，进入成功前缀。</summary>
        /// <param name="stopping">本轮应用生命周期的停止令牌。</param>
        /// <returns>同步完成的启动任务。</returns>
        public ValueTask StartAsync(CancellationToken stopping) => ValueTask.CompletedTask;

        /// <summary>调用释放动作，原样传播测试注入的异常。</summary>
        /// <returns>未抛出异常时返回已完成任务。</returns>
        public ValueTask StopAsync()
        {
            onStop();
            return ValueTask.CompletedTask;
        }
    }

    // 反射只用于定位框架创建的宿主，避免向生产 API 暴露驱动。行为断言只依赖公开结果。
    private static BoundedKernelHost FindHost(AvlsApplication app) =>
        Assert.IsType<BoundedKernelHost>(typeof(AvlsApplication)
            .GetField("_host", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app));

    /// <summary>外部关闭已登记时，演化回调重入 Close 仍被同步拒绝，原单步回滚。</summary>
    /// <returns>等待该单步、共享的宿主关闭任务和框架清理完成。</returns>
    [Fact]
    public async Task CachedCloseStillRejectsCallbackReentry()
    {
        var guard = TimeSpan.FromSeconds(10);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BoundedKernelHost? host = null;
        Exception? rejected = null;
        var plugin = new ShutdownProbe(() => { })
        {
            Evolve = () =>
            {
                entered.TrySetResult();
                if (!release.Wait(guard)) throw new TimeoutException("未放行演化回调。");
                rejected = Record.Exception(() => { _ = host!.CloseAsync(); });
            }
        };
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().AddPlugin(plugin).Build();
        await app.StartAsync().WaitAsync(guard);
        host = FindHost(app);
        var advance = app.AdvanceToAsync(TimeSpan.FromTicks(1));
        Task closing;
        try
        {
            await entered.Task.WaitAsync(guard);
            closing = host.CloseAsync();
            Assert.Same(closing, host.CloseAsync());
            Assert.False(closing.IsCompleted);
        }
        finally { release.Set(); }

        Assert.Equal(CallStatus.Faulted, (await advance.WaitAsync(guard)).Status);
        Assert.IsType<InvalidOperationException>(rejected);
        Assert.Equal(TimeSpan.Zero, app.Now);
        await closing.WaitAsync(guard);
        await app.StopAsync().WaitAsync(guard);
    }

    /// <summary>驱动与外部关闭竞争时，框架仍等待取消回调并调用插件，三个原始错误各报告一次。</summary>
    /// <returns>等待真实宿主和应用关闭完成的验证任务。</returns>
    [Fact]
    public async Task DriverFailureDoesNotSkipCallbacksOrPluginCleanup()
    {
        var guard = TimeSpan.FromSeconds(10);
        var driver = new InvalidOperationException("宿主在单步后出错");
        var callback = new InvalidOperationException("外部资源取消失败");
        var plugin = new InvalidOperationException("插件释放失败");
        var stops = 0;
        await using var app = AvlsApplication.CreateBuilder().UseManualClock()
            .AddPlugin(new ShutdownProbe(() => { stops++; throw plugin; })).Build();
        await app.StartAsync().WaitAsync(guard);

        var host = FindHost(app);
        using var registration = app.Stopping.Register(() => throw callback);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        host.TestHook = point =>
        {
            if (point != HostTestPoint.AfterStep) return;
            entered.TrySetResult();
            if (!release.Wait(guard)) throw new TimeoutException("未放行驱动。");
            throw driver;
        };

        var advance = app.AdvanceToAsync(TimeSpan.FromTicks(1));
        Task stop;
        try
        {
            await entered.Task.WaitAsync(guard);
            stop = app.StopAsync();
            Assert.False(stop.IsCompleted);
        }
        finally { release.Set(); }

        var report = await Assert.ThrowsAsync<AggregateException>(() => stop.WaitAsync(guard));
        var errors = report.Flatten().InnerExceptions;
        Assert.Equal(3, errors.Count);
        Assert.Contains(driver, errors);
        Assert.Contains(callback, errors);
        Assert.Contains(plugin, errors);
        Assert.Same(driver, await Assert.ThrowsAsync<InvalidOperationException>(() => host.CloseAsync().WaitAsync(guard)));
        Assert.Equal(TimeSpan.FromTicks(1), app.Now);
        // 已经提交的变化必须可见，即使本次推进的最终回执尚未生成。
        Assert.Same(driver, await Assert.ThrowsAsync<InvalidOperationException>(() => advance.WaitAsync(guard)));
        await app.StopAsync().WaitAsync(guard);
        await app.DisposeAsync();
        Assert.Equal(1, stops);
    }
}
