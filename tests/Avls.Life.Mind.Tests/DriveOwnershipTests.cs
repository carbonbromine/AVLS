// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：验证自主运行的单驱动约束、取消与关闭、迟到回答、时钟装配和参数边界。
// ============================================================================

using Avls.Framework;
using Avls.Life.Conductor;
using Avls.Life.Mind;

namespace Avls.Life.Mind.Tests;

/// <summary>用可控的外部服务验证驱动交还和角色决策的边界。</summary>
public sealed class DriveOwnershipTests
{
    private sealed class Gate : ICharacter
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<string> Late { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>故意忽略取消，检验已经离开运行段的回答不能补提交。</summary>
        /// <param name="experience">调用时的角色视野。</param>
        /// <param name="cancellation">模拟忽略的服务信号。</param>
        /// <returns>测试放行的回答。</returns>
        public Task<string> DecideAsync(string experience, CancellationToken cancellation)
        {
            Entered.TrySetResult();
            return Late.Task;
        }
    }

    /// <summary>同应用第二会话与手动入口都不能抢走驱动。取消或关闭不会提交迟到回复。</summary>
    /// <param name="dispose">是否以释放会话中断服务。</param>
    /// <returns>等待服务安全退出，重新取得原观察。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyOneDriverAndNoLateSubmission(bool dispose)
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal());
        using var stop = new CancellationTokenSource();
        var gate = new Gate();
        await using var s = new MindSession(r.App, gate);
        await using var other = new MindSession(r.App, new Responses());
        var running = s.RunUntilAsync(TimeSpan.FromDays(1), cancellation: stop.Token);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.RunUntilAsync(TimeSpan.FromDays(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.RunUntilAsync(TimeSpan.Zero));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.ThinkAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.ReconcileAsync());
        Assert.Equal(TimeSpan.Zero, r.App.Now);
        if (dispose) await s.DisposeAsync();
        else stop.Cancel();
        var run = await running.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(LifeStop.Cancelled, run.Stop);
        Assert.Equal("Idle", r.Review.Stage);
        var busy = await other.RunUntilAsync(TimeSpan.Zero);
        Assert.Equal(LifeStop.Incomplete, busy.Stop);
        Assert.Equal("Limited", busy.Detail);
        gate.Late.SetResult("碰一下");
        var resumed = await other.RunUntilAsync(TimeSpan.FromSeconds(1));
        Assert.Equal("Window", Assert.Single(resumed.Events).Cause);
        Assert.Equal("Wait", r.Review.Stage);
        Assert.Equal(0, r.Count);
    }

    /// <summary>同一原窗口重试、同刻连续开窗和一分钟内多次表态不能通过重建会话突破服务额度。</summary>
    /// <param name="limit">分别触及窗口、逻辑时刻或服务分钟上限。</param>
    /// <returns>交替调用单轮与分段入口。超过额度时不再请求角色，另一应用仍可用。</returns>
    [Theory]
    [InlineData(2)]
    [InlineData(8)]
    [InlineData(24)]
    public async Task ReconnectingPreservesServiceLimits(int limit)
    {
        await using var r = await Rig.Start();
        var service = new ServiceClock();
        var role = limit == 2 ? new Responses("", "") : new Responses();
        for (int i = 0; i <= limit; i++)
        {
            await using var current = new MindSession(r.App, role, serviceClock: i == 0 ? service : null);
            if (limit == 24)
            {
                // 相邻决定跨逻辑时刻，实际服务请求仍处于同一分钟。
                var at = TimeSpan.FromSeconds(2 * i);
                await AwakeningTests.Schedule(r, at, Rig.Signal(version: i + 1));
                var run = await current.RunUntilAsync(at);
                Assert.Equal(i < limit ? LifeStop.Horizon : LifeStop.Incomplete, run.Stop);
                if (i == limit) Assert.Equal("Limited", run.Detail);
                continue;
            }
            if (i == 0 || limit == 8) Assert.True(await r.Send(Rig.Signal(version: i + 1)));
            if (limit == 2 && i == limit)
                Assert.Equal("Limited", (await current.RunUntilAsync(TimeSpan.Zero)).Detail);
            else
                Assert.Equal(i == limit ? "Limited" : limit == 2 ? "InvalidReply" : "Committed",
                    (await current.ThinkAsync()).Status);
        }
        Assert.Equal(limit, role.Heard.Count);
        Assert.Equal(0, r.Count);
        if (limit == 24)
        {
            // 计量不能被后创建的会话重置。服务时间经过一分钟不会自行改变角色的逻辑时间。
            Assert.Throws<InvalidOperationException>(() => new MindSession(r.App, role, serviceClock: new ServiceClock()));
            await using var resumed = new MindSession(r.App, role, serviceClock: service);
            service.Elapsed = TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(1);
            Assert.Equal("Limited", (await resumed.ThinkAsync()).Status);
            service.Elapsed += TimeSpan.FromTicks(1);
            Assert.Equal("Committed", (await resumed.ThinkAsync()).Status);
            Assert.Equal(TimeSpan.FromSeconds(48), r.App.Now);
            Assert.Equal(limit + 1, role.Heard.Count);
        }
        int before = role.Heard.Count;
        await using var other = await Rig.Start();
        await other.Send(Rig.Signal());
        await using var independent = new MindSession(other.App, role);
        Assert.Equal("Committed", (await independent.ThinkAsync()).Status);
        Assert.Equal(before + 1, role.Heard.Count);
    }

    /// <summary>角色思考期间并发新刺激可撤销窗口。失败后不能把旧决定绑定到新证据。</summary>
    /// <returns>等待真实投递以及迟到的原窗口提交。</returns>
    [Fact]
    public async Task ExternalInputInvalidatesWithoutBlocking()
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal());
        var gate = new Gate();
        await using var s = new MindSession(r.App, gate);
        var task = s.RunUntilAsync(TimeSpan.FromMinutes(1));
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(await r.Send(Rig.Signal("新的危险。", "c", score: 100, actionable: false)));
        gate.Late.SetResult("碰一下");
        var run = await task;
        Assert.Equal(LifeStop.Incomplete, run.Stop);
        Assert.Equal("Rejected", run.Detail);
        Assert.Equal(TimeSpan.Zero, run.Now);
        Assert.Equal(0, r.Count);
        await using var next = new MindSession(r.App, new Responses());
        var rest = await next.RunUntilAsync(run.Target);
        var attention = Assert.Single(rest.Events);
        Assert.Equal("Urgent", attention.Cause);
        Assert.Contains("新的危险", attention.Decision!.Experience);
        Assert.Equal(0, r.Count);
    }

    /// <summary>取消、手动驱动占用、会话关闭和自动时钟各自有明确结果。</summary>
    /// <returns>核对不能接管已经运行的时钟或使用已释放会话。</returns>
    [Fact]
    public async Task NoClockTakeover()
    {
        await using var r = await Rig.Start();
        var gate = new Gate();
        await using var s = new MindSession(r.App, gate);
        await r.Send(Rig.Signal());
        var cancelled = await s.RunUntilAsync(TimeSpan.Zero, cancellation: new CancellationToken(true));
        Assert.Equal(LifeStop.Cancelled, cancelled.Stop);
        Assert.False(gate.Entered.Task.IsCompleted);
        var manual = s.ThinkAsync();
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.RunUntilAsync(TimeSpan.Zero));
        gate.Late.SetResult("等等");
        Assert.Equal("Committed", (await manual).Status);
        await s.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => s.RunUntilAsync(TimeSpan.Zero));
        await using var automatic = await Rig.Start(automatic: true);
        await using var second = new MindSession(automatic.App, new Responses());
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.RunUntilAsync(TimeSpan.FromHours(1)));
    }

    /// <summary>负时间、无限预算和零间隔在进入驱动前拒绝，最大逻辑时刻不会回绕。</summary>
    /// <returns>核对非法配置和饱和边界。</returns>
    [Fact]
    public async Task BoundsAndSaturation()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MindPlugin(
            [new("source", "a", 5, [])], "source", "一个人。", rhythm: new(TimeSpan.Zero, TimeSpan.FromTicks(1))));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MindPlugin(
            [new("source", "a", 5, [])], "source", "一个人。", rhythm: new(TimeSpan.FromTicks(1), TimeSpan.Zero)));
        await using var r = await Rig.Start();
        await using var s = new MindSession(r.App, new Responses());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => s.RunUntilAsync(TimeSpan.FromTicks(-1)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => s.RunUntilAsync(TimeSpan.Zero, -1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => s.RunUntilAsync(TimeSpan.Zero, 257));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => s.RunUntilAsync(TimeSpan.Zero, maxSteps: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => s.RunUntilAsync(TimeSpan.Zero, maxSteps: 4097));
        await AwakeningTests.Schedule(r, TimeSpan.MaxValue - TimeSpan.FromTicks(1), Rig.Signal());
        var run = await s.RunUntilAsync(TimeSpan.MaxValue);
        Assert.Equal(LifeStop.Horizon, run.Stop);
        Assert.Single(run.Events);
        Assert.Equal("EndOfTime", run.Next!.Cause);
        Assert.Null(run.Next.At);
    }
}
