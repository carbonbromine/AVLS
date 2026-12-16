// ============================================================================
// 模块分层：Test - ClockTests
// 文件职责：通过可控单调时间和执行屏障复现交叉、重预测、双预算、停止与启动失败。
// ============================================================================

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace Avls.Framework.Tests;


internal sealed class PulseClock : TimeProvider
{
    private long _stamp;
    private Action? _pulse;
    internal TimeSpan Interval { get; private set; }

    /// <summary>每秒包含标准逻辑刻度数。</summary>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>返回可控计数。</summary>
    /// <returns>已注入的相对时间戳。</returns>
    public override long GetTimestamp() => Interlocked.Read(ref _stamp);

    /// <summary>截取定时器回调。真正的系统定时器永不自行发出信号。</summary>
    /// <param name="callback">时钟循环回调。</param>
    /// <param name="state">回调状态。</param>
    /// <param name="dueTime">首次唤醒间隔。</param>
    /// <param name="period">后续唤醒间隔。</param>
    /// <returns>可释放的计时器。</returns>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Assert.Null(_pulse);
        Assert.Equal(dueTime, period);
        Interval = period;
        _pulse = () => callback(state);
        return System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal void Elapse(int seconds, bool signal = true)
    {
        Interlocked.Add(ref _stamp, TimeSpan.FromSeconds(seconds).Ticks);
        if (signal) _pulse?.Invoke();
    }
}

[Plugin("clock")]
internal sealed partial class ClockProbe : IAvlsPlugin
{
    private static readonly StateRef<double> Progress = StateRef.Define("value", 0d);
    private static readonly StateRef<string> History = StateRef.Define("history", "");
    internal readonly System.Threading.Channels.Channel<TimeSpan> Observed =
        System.Threading.Channels.Channel.CreateUnbounded<TimeSpan>();

    /// <summary>声明十个上穿动作、同刻顺序及计划动作。</summary>
    /// <param name="builder">当前装配器。</param>
    public void Configure(PluginBuilder builder)
    {
        var model = builder.Linear(Progress, _ => 1);
        model.OnCrossAbove(0, "wrong").OnCrossBelow(0, "wrong");
        for (int i = 1; i <= 10; i++) model.OnCrossAbove(i * 5, "a");
        model.OnCrossAbove(5, "b").OnCrossAbove(5.00000001, "c");
        builder.Grant("history", "observer", Access.Query);
        builder.Grant("planned", "observer", Access.Schedule | Access.Execute);
        builder.Coordinate((ctx, _) => Observed.Writer.TryWrite(ctx.Now));
    }

    [Transaction("a", Modes = Access.Predict)]
    private void A(PluginTransactionContext ctx) => Append(ctx, "a");

    [Transaction("b", Modes = Access.Predict)]
    private void B(PluginTransactionContext ctx) => Append(ctx, "b");

    [Transaction("c", Modes = Access.Predict)]
    private void C(PluginTransactionContext ctx) => Append(ctx, "c");

    [Transaction("wrong", Modes = Access.Predict)]
    private void Wrong(PluginTransactionContext ctx) => throw new InvalidOperationException("初值相等不应触发。");

    [Transaction("planned", Modes = Access.Execute | Access.Schedule, Description = "计划标记"), Export]
    private void Event(PluginTransactionContext ctx) => Append(ctx, "p");

    [Query("history", Description = "读取边界顺序"), Export]
    private string Read(PluginQueryContext ctx) => ctx.States.Get(History);

    private static void Append(PluginTransactionContext ctx, string item) =>
        ctx.States.Set(History, ctx.States.Get(History) + item);
}

[Plugin("cycle.one")]
internal sealed partial class LifetimeOne(List<string> order) : IAvlsPlugin, IPluginLifetime
{
    /// <summary>记录首次成功的启动。</summary>
    /// <param name="stopping">应用停止信号。</param>
    /// <returns>已完成任务。</returns>
    public ValueTask StartAsync(CancellationToken stopping)
    {
        order.Add("one");
        return ValueTask.CompletedTask;
    }

    /// <summary>记录资源清理。</summary>
    /// <returns>已完成任务。</returns>
    public ValueTask StopAsync()
    {
        order.Add("stop-one");
        return ValueTask.CompletedTask;
    }
}

[Plugin("cycle.two")]
internal sealed partial class LifetimeTwo(List<string> order) : IAvlsPlugin, IPluginLifetime
{
    /// <summary>模拟资源准备失败。</summary>
    /// <param name="stopping">停止信号。</param>
    /// <returns>失败任务。</returns>
    public ValueTask StartAsync(CancellationToken stopping)
    {
        order.Add("two");
        throw new InvalidOperationException("启动中断");
    }

    /// <summary>未启动成功时不应接到清理请求。</summary>
    /// <returns>异常任务。</returns>
    public ValueTask StopAsync() => throw new InvalidOperationException("不应运行。");
}

[Plugin("broken")]
internal sealed partial class InvalidSolverPlugin : IAvlsPlugin
{
    private static readonly StateRef<double> Level = StateRef.Define("level", 0d);

    /// <summary>求解器故意跳过第一个到达阈值的 tick。</summary>
    /// <param name="builder">本例的受限装配器。</param>
    public void Configure(PluginBuilder builder) =>
        builder.Model(Level, (_, _) => new Solver()).OnCrossAbove(1, "cross");

    [Transaction("cross", Modes = Access.Predict)]
    private void Cross(PluginTransactionContext ctx) => ctx.States.Set(Level, 0d);

    private sealed class Solver : IIntervalModel
    {
        /// <summary>每秒上升一单位。</summary>
        /// <param name="elapsed">正向区间长度。</param>
        /// <returns>当前水平。</returns>
        public double At(TimeSpan elapsed) => elapsed.TotalSeconds;

        /// <summary>错误地返回第二秒，第一个阈值实际在第一秒达到。</summary>
        /// <param name="threshold">阈值。</param>
        /// <param name="above">是否为上穿。</param>
        /// <param name="limit">区间上限。</param>
        /// <returns>错误的交叉位置。</returns>
        public TimeSpan? FirstCrossing(double threshold, bool above, TimeSpan limit) => TimeSpan.FromSeconds(2);
    }
}

/// <summary>P01、P02、P05、F07 和 F08 的可复现验证。</summary>
public sealed class ClockTests
{
    /// <summary>自动模式暴露错误求解器，失败区间没有提交，停止清理仍能完成。</summary>
    [Fact]
    public async Task InvalidFirstCrossingStopsAutomaticClockAndPreservesRoot()
    {
        var clock = new PulseClock();
        await using var app = AvlsApplication.CreateBuilder().UseAcceleratedClock(60, source: clock)
            .AddPlugin(new InvalidSolverPlugin()).Build();
        await app.StartAsync();
        clock.Elapse(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.ClockCompletion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, app.Revision);
        Assert.Equal(TimeSpan.Zero, app.Now);
        var failure = await Assert.ThrowsAsync<AggregateException>(() => app.StopAsync());
        Assert.IsType<InvalidOperationException>(Assert.Single(failure.InnerExceptions));
        Assert.True(app.Stopping.IsCancellationRequested);
        await app.StopAsync();
    }

    private static TimeSpan S(int seconds) => TimeSpan.FromSeconds(seconds);

    private static async Task Barrier(ClockProbe probe, AvlsApplication app, int seconds)
    {
        // 到达协调回调不能证明已经提交。获得相同目标的下一次推进权并确认执行零步。
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (await probe.Observed.Reader.ReadAsync(timeout.Token) is var observed && observed < S(seconds)) { }
        var settled = await app.AdvanceToAsync(S(seconds), timeout.Token);
        Assert.Equal(0, settled.Steps);
        Assert.Equal(CallStatus.Succeeded, settled.Status);
        Assert.Equal(S(seconds), app.Now);
    }

    /// <summary>初值相等不触发。同一 tick 按声明序，离散最小刻度向后取整一次。</summary>
    [Fact]
    public async Task TenThresholdsUseOnlyEarliestAndPreserveCoincidentOrder()
    {
        var probe = new ClockProbe();
        await using var app = AvlsApplication.CreateBuilder().AddPlugin(probe).AddPrincipal("observer").UseManualClock().Build();
        await app.StartAsync();
        var client = app.Client("observer");
        Assert.Equal(CallStatus.Accepted, (await client.ScheduleAsync("clock.planned", S(3))).Status);
        var result = await app.AdvanceToAsync(S(60));
        var boundaries = result.Commits.Where(c => c.Source == "TimeBoundary").Select(c => c.Now).ToArray();
        Assert.Equal(new[] { S(3), S(5), S(5) + TimeSpan.FromTicks(1) }
            .Concat(Enumerable.Range(2, 9).Select(i => S(i * 5))).Append(S(60)), boundaries);
        Assert.Equal("pabc" + new string('a', 9), client.Query(new("clock.history")).Result.GetString()!);
        Assert.Equal(0, (await app.AdvanceToAsync(S(60))).Steps);
    }

    /// <summary>单次一分钟信号跨过多次切片，暂停期间不积累债务，倍速改变不丢弃先前累计时间。</summary>
    [Fact]
    public async Task FakeClockResumesBudgetAndPreservesElapsedTime()
    {
        var clock = new PulseClock();
        var probe = new ClockProbe();
        await using var app = AvlsApplication.CreateBuilder().AddPlugin(probe).AddPrincipal("observer")
            .UseRealTimeClock(source: clock).WithBudgets(2, 2).Build();
        await Task.WhenAll(app.StartAsync(), app.StartAsync());
        Assert.Equal(S(60), clock.Interval);
        clock.Elapse(60);
        await Barrier(probe, app, 60);
        Assert.Equal(5, app.AutomaticBudgetExhaustions);
        var client = app.Client("observer");
        Assert.Equal("abc" + new string('a', 9), client.Query(new("clock.history")).Result.GetString()!);
        app.Pause();
        clock.Elapse(600, false);
        Assert.Equal(CallStatus.Committed, (await client.ExecuteAsync(new("clock.planned"))).Status);
        Assert.Equal(S(60), app.Now);
        app.Resume();
        clock.Elapse(10, false);
        app.SetSpeed(2);
        clock.Elapse(60);
        await Barrier(probe, app, 190);
        Assert.Throws<ArgumentOutOfRangeException>(() => app.SetSpeed(double.PositiveInfinity));
        await Task.WhenAll(app.StopAsync(), app.StopAsync());
        Assert.True(app.ClockCompletion.IsCompletedSuccessfully);
        Assert.Equal(CallStatus.Closed, (await client.ExecuteAsync(new("clock.planned"))).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync());
    }

    /// <summary>启动失败不暴露半装配宿主，生命周期逆序回收并且重复关闭不重入。</summary>
    [Fact]
    public async Task FailedStartUnwindsOnlyCompletedPlugins()
    {
        List<string> order = [];
        await using var app = AvlsApplication.CreateBuilder().AddPlugin(new LifetimeOne(order))
            .AddPlugin(new LifetimeTwo(order)).AddPrincipal("observer").Build();
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync());
        await app.StopAsync();
        Assert.Equal(["one", "two", "stop-one"], order);
        Assert.Throws<InvalidOperationException>(() => app.Client("observer"));
    }
}
