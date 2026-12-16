// ============================================================================
// 模块分层：Test - 连续生活验收（Avls.Kernel.Tests.Acceptance）
// 文件职责：验证模型最小授权、可消费拒绝、非泄露投影、防重和网络超时。
// ============================================================================

using System.Text.Json;
using Avls.LifeCorePrototype;
using Avls.Framework;

namespace Avls.Kernel.Tests.Acceptance;

/// <summary>所有世界变化经受信的公开能力进入，模型只收到隔离投影。</summary>
public sealed class WriterR41Tests
{
    private static readonly object Write = new { turn = 1L, action = "write", target = "desk", key = "k" };
    private static readonly LifeIntent Draft = new(1, "k", "write", "desk");

    /// <summary>B01 模型不可排期。现有合法排期和即时请求在执行时过期都能正常拒绝。</summary>
    [Fact]
    public async Task StaleImmediateAndAuthorizedScheduleAreConsumed()
    {
        await using var life = await ContinuousLife.CreateAsync();
        var app = life.Runtime;
        var writer = app.Client("writer");
        var events = app.Client("events");
        var at = LifeScenarios.Start + TimeSpan.FromMinutes(5);
        Assert.Contains(writer.Discover(), c => c.Name == "mind.submit");
        var denied = await writer.ScheduleAsync("mind.submit", at, Write);
        Assert.Equal(CallStatus.Rejected, denied.Status);
        Assert.Null(denied.Work);
        var queued = await events.ScheduleAsync("mind.submit", at, Write);
        Assert.Equal(CallStatus.Accepted, queued.Status);
        var work = Assert.IsType<WorkRef>(queued.Work);
        Assert.Equal(CallStatus.Unauthorized, (await writer.CancelAsync(work)).Status);
        Assert.Equal(WorkState.Pending, events.Inspect(work));
        await app.Reach(5);
        Assert.Equal(WorkState.Rejected, events.Inspect(work));
        Assert.DoesNotContain(writer.Discover(), c => c.Name == "mind.submit");
        var stale = await writer.ExecuteAsync(new("mind.submit"), Write);
        Assert.Equal(CallStatus.Rejected, stale.Status);
        Assert.Equal(0, app.Client("audit").Read<DecisionLog>("mind.inspect").Charges);
        await app.Reach(6);
        var view = Assert.IsType<SubjectiveView>(life.Model.Observe());
        var response = new { turn = view.Turn, key = "r", target = "clinic", action = "move" };
        Assert.Equal(CallStatus.Rejected, (await writer.ExecuteAsync(new("mind.submit"), response)).Status);
        await app.Reach(7);
        await writer.Run("mind.submit", response);
        Assert.Equal("walking", app.Client("audit").Read<PlaceState>("place.inspect").Location);
    }

    /// <summary>B02 允许的意图能力不能代理任意指令，模型也不能直接取得审计。</summary>
    [Fact]
    public async Task NoForwarderOrAuthorityEscalation()
    {
        await using var life = await ContinuousLife.CreateAsync();
        var app = life.Runtime;
        var writer = app.Client("writer");
        Assert.Equal(["mind.observe", "mind.submit"], writer.Discover().Select(c => c.Name).Order());
        Assert.Equal(CallStatus.Unauthorized, writer.Query(new("mind.inspect")).Status);
        foreach (var route in new[] { "routine.restock", "place.replace", "agenda.limit", "mind.notice" })
        {
            Assert.Equal(CallStatus.Rejected, (await writer.ExecuteAsync(new(route))).Status);
            var attack = new { turn = 1L, key = "i", target = "desk", action = route };
            Assert.Equal(CallStatus.Rejected, (await writer.ExecuteAsync(new("mind.submit"), attack)).Status);
        }
        var forged = new { turn = 1L, key = "i", target = "clinic", action = "move" };
        Assert.Equal(CallStatus.Rejected, (await writer.ExecuteAsync(new("mind.submit"), forged)).Status);
        Assert.Equal(0, app.Client("audit").Read<DecisionLog>("mind.inspect").Charges);
        Assert.Equal(30, app.Client("audit").Read<RoutineState>("routine.inspect").Food);
    }

    /// <summary>B03 直接绕过适配器时，权威根仍复核规范化语义、回合、角色和响应键。</summary>
    [Fact]
    public async Task RoleTurnKeyContentCheckedAtCommit()
    {
        await using var life = await ContinuousLife.CreateAsync();
        var app = life.Runtime;
        var writer = app.Client("writer");
        var at = LifeScenarios.Start + TimeSpan.FromMinutes(1);
        var loan = await app.Client("events").ScheduleAsync("mind.submit", at, Write);
        await writer.Run("mind.submit", Write);
        await writer.Run("mind.submit", new { turn = 1L, action = " WRITE ", target = "Desk", key = " k " });
        var change = new { turn = 1L, action = "pack", target = "desk", key = "k" };
        Assert.Equal("CONFLICT", (await writer.ExecuteAsync(new("mind.submit"), change)).Code);
        for (int i = 0; i < 100; i++)
            Assert.Equal("CONFLICT", (await writer.ExecuteAsync(new("mind.submit"),
                new { turn = 1L, action = "write", target = "desk", key = $"q{i}" })).Code);
        await app.Reach(1);
        Assert.Equal(WorkState.Rejected, app.Client("events").Inspect(Assert.IsType<WorkRef>(loan.Work)));
        await app.Reach(7);
        Assert.Equal("STALE", (await writer.ExecuteAsync(new("mind.submit"), Write)).Code);
        var log = app.Client("audit").Read<DecisionLog>("mind.inspect");
        Assert.Equal(1, log.Charges);
        Assert.Equal(new Decision("writer", Draft), Assert.Single(log.Decisions));
    }

    private sealed class ManualServiceClock : TimeProvider
    {
        internal long Ticks { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    /// <summary>B03 同键洪峰、拒绝后不断换键及伪造回合均有界，计时与逻辑世界分离。</summary>
    [Fact]
    public async Task CacheAndRateBoundedBeforeHost()
    {
        var clock = new ManualServiceClock();
        await using var life = await ContinuousLife.CreateAsync(serviceClock: clock);
        var model = life.Model;
        for (int i = 0; i < 256; i++) Assert.Equal("已接收", await model.SubmitAsync(Draft));
        Assert.Equal("已接收", await model.SubmitAsync(Draft with { Action = " WRITE " }));
        Assert.Equal(1, life.Forwarded);
        for (int i = 0; i < 1000; i++)
        {
            Assert.Equal(i < 3 ? "已接收" : "限流", await model.SubmitAsync(Draft with { Key = $"change{i}" }));
            if (i == 99) Assert.Equal(4, life.Forwarded);
        }
        Assert.Equal(4, life.Forwarded);
        for (int i = 2; i < 90; i++) await model.SubmitAsync(Draft with { Turn = i });
        Assert.Equal(24, life.Forwarded);
        for (int j = 0; j < 3; j++)
        {
            clock.Ticks += TimeSpan.TicksPerSecond;
            for (int i = 100; i < 124; i++) await model.SubmitAsync(Draft with { Turn = 100 * j + i });
        }
        Assert.Equal(32, life.Forwarded);
        for (int i = 0; i < 5; i++)
        {
            clock.Ticks += TimeSpan.FromMinutes(2).Ticks;
            Assert.Equal("限流", await model.SubmitAsync(Draft with { Turn = 400 + i }));
        }
        Assert.Equal(32, life.Forwarded);
        await life.Runtime.Reach(1);
        Assert.Equal("已接收", await model.SubmitAsync(Draft));
        Assert.Equal(33, life.Forwarded);
        Assert.Equal(1, life.Runtime.Client("audit").Read<DecisionLog>("mind.inspect").Charges);
        await life.Runtime.Reach(1);
    }

    /// <summary>B03/B04 服务调用超时之后合并在途重试。暂停模拟不会使网络延迟变成逻辑时间。</summary>
    [Fact]
    public async Task NetworkDeadlineDoesNotReadmitOrConsumeSimulationTime()
    {
        var issued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new ManualServiceClock();
        await using var life = await ContinuousLife.CreateAsync(delivery: () =>
        {
            issued.TrySetResult();
            return release.Task;
        }, serviceClock: clock);
        var app = life.Runtime;
        var model = life.Model;
        using var deadline = new CancellationTokenSource();
        var first = model.SubmitAsync(Draft, deadline.Token);
        await issued.Task;
        app.Pause();
        clock.Ticks += TimeSpan.FromMinutes(3).Ticks;
        deadline.Cancel();
        Assert.Equal("服务超时", await first);
        var all = Enumerable.Range(0, 256).Select(_ => model.SubmitAsync(Draft)).ToList();
        Assert.All(all, t => Assert.False(t.IsCompleted));
        Assert.Equal(1, life.Forwarded);
        Assert.Equal(LifeScenarios.Start, app.Now);
        app.Resume();
        for (int i = 2; i <= 4; i++) all.Add(model.SubmitAsync(Draft with { Turn = i }));
        Assert.Equal("限流", await model.SubmitAsync(Draft with { Turn = 5 }));
        release.SetResult();
        Assert.All(await Task.WhenAll(all), ack => Assert.Equal("已接收", ack));
        Assert.Equal(4, life.Forwarded);
        Assert.Equal(1, app.Client("audit").Read<DecisionLog>("mind.inspect").Charges);
        await app.Reach(5);
        Assert.False(app.Client("audit").Read<DecisionLog>("mind.inspect").Active);
    }

    /// <summary>B03 关停唤醒等待网络交付的所有合并请求，已提交的世界无需重新执行。</summary>
    [Fact]
    public async Task ShutdownWakesMergedServiceWaits()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var network = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var day = await ContinuousLife.CreateAsync(delivery: () =>
        {
            reached.TrySetResult();
            return network.Task;
        });
        var request = day.Model.SubmitAsync(Draft);
        await reached.Task;
        var duplicate = day.Model.SubmitAsync(Draft);
        await day.Runtime.StopAsync();
        Assert.Equal("服务不可用", await request);
        Assert.Equal("服务不可用", await duplicate);
        Assert.False(network.Task.IsCompleted);
        Assert.Equal(1, day.Forwarded);
    }

    /// <summary>B04 审计结算确实不同，但所有公开响应完全相同，直到获得下一份证据。</summary>
    [Fact]
    public async Task HiddenRevisionAndStaleOutcomeDoNotLeak()
    {
        await using var first = await ContinuousLife.CreateAsync();
        await using var second = await ContinuousLife.CreateAsync();
        static string Visible(IWriterSession m, string ack) =>
            JsonSerializer.Serialize(new { view = m.Observe(), m.Tools, ack });
        foreach (var life in new[] { first, second })
        {
            await life.Runtime.Reach(10);
            var image = Assert.IsType<SubjectiveView>(life.Model.Observe());
            await life.Model.SubmitAsync(new(image.Turn, "move", "move", "clinic"));
            await life.Runtime.Reach(27);
        }
        await first.Runtime.Client("events").Run("routine.restock");
        await second.Runtime.Client("events").Run("place.replace");
        await second.Runtime.Client("events").Run("routine.restock");
        Assert.NotEqual(first.Runtime.Revision, second.Runtime.Revision);
        Assert.Equal(Visible(first.Model, ""), Visible(second.Model, ""));
        var view = Assert.IsType<SubjectiveView>(first.Model.Observe());
        Assert.Equal("report", view.Target);
        var forged = new { turn = view.Turn, key = "guess", action = "read", target = "report", version = 2 };
        Assert.Equal(CallStatus.Rejected, (await second.Runtime.Client("writer").ExecuteAsync(new("mind.submit"), forged)).Status);
        var read = new LifeIntent(view.Turn, "same", "read", "report");
        var a = await first.Model.SubmitAsync(read);
        var b = await second.Model.SubmitAsync(read);
        Assert.Equal("已接收", a);
        Assert.Equal(Visible(first.Model, a), Visible(second.Model, b));
        Assert.Equal(2, first.Runtime.Client("audit").Read<DecisionLog>("mind.inspect").Charges);
        Assert.Equal(1, second.Runtime.Client("audit").Read<DecisionLog>("mind.inspect").Charges);
        Assert.Equal("read", first.Runtime.Client("audit").Read<Agenda>("agenda.inspect").Focus);
        Assert.Equal("", second.Runtime.Client("audit").Read<Agenda>("agenda.inspect").Focus);
        await second.Runtime.Client("events").Run("place.look");
        var refreshed = Assert.IsType<SubjectiveView>(second.Model.Observe());
        Assert.True(refreshed.Turn > view.Turn);
        await second.Runtime.Reach(28);
        await second.Model.SubmitAsync(read with { Turn = refreshed.Turn });
        await second.Runtime.Reach(30);
        Assert.Equal("延长观察", second.Model.Observe()?.Evidence);
    }
}
