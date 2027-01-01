// ============================================================================
// 模块分层：Test - Framework（Avls.Framework.Tests）
// 文件职责：用受控脉冲和有限工作验证 A01–A06 的预算、恢复代次、关停、权限及历史截断。
// ============================================================================

using System.Text.Json;
using System.ComponentModel;
using Avls.Hosting;
using Avls.Kernel.Runtime.Execution;

namespace Avls.Framework.Tests;

[Plugin("meter")]
internal sealed partial class BudgetMeter : IAvlsPlugin
{
    private static readonly StateRef<int> Count = StateRef.Define("count", 0);

    /// <summary>单一接纳主体。读写都从受限客户端发起。</summary>
    /// <param name="b">本实例装配表。</param>
    public void Configure(PluginBuilder b)
    {
        b.Grant("hit", "owner", Access.Execute | Access.Schedule);
        b.Grant("decline", "owner", Access.Execute);
        b.Grant("loop", "owner", Access.Schedule);
        b.Grant("count", "owner", Access.Query);
    }

    [Transaction("hit", Modes = Access.Execute | Access.Schedule, Description = "顺序计数"), Export]
    private void Hit(PluginTransactionContext ctx, [Description("预期序号")] int number)
    {
        if (ctx.States.Get(Count) != number) throw new InvalidOperationException("重复或乱序");
        ctx.States.Set(Count, number + 1);
    }

    [Transaction("decline", Modes = Access.Execute, Consumable = true, Description = "拒绝"), Export]
    private void Decline(PluginTransactionContext ctx) => ctx.Reject("STALE", "已失效");

    [Transaction("loop", Modes = Access.Schedule, Description = "同刻自排"), Export]
    private void Loop(PluginTransactionContext ctx) => ctx.Schedule("loop", ctx.Now);

    [Query("count", Description = "已结算数"), Export]
    private int Read(PluginQueryContext ctx) => ctx.States.Get(Count);
}

/// <summary>验证预算边界、主动恢复与等待释放。测试超时只用于发现死锁，不改变逻辑时间。</summary>
public sealed class RecoveryTests
{
    private static AvlsApplicationBuilder Setup() => AvlsApplication.CreateBuilder().UseManualClock()
        .AddPlugin<BudgetMeter>().AddPrincipal("owner").AddPrincipal("other");

    /// <summary>查询后已经提交了输入时，旧版本条件不能推动逻辑时间，重新查询后恢复。</summary>
    /// <returns>检查拒用旧预测时没有占用提交和步骤。</returns>
    [Fact]
    public async Task AdvanceOneHonorsObservationRevision()
    {
        await using var app = Setup().Build();
        await app.StartAsync();
        var owner = app.Client("owner");
        var basis = owner.Query(new("meter.count"));
        var input = await owner.ExecuteAsync(new("meter.hit"), new { number = 0 });
        var target = TimeSpan.FromDays(2);
        var stale = await app.AdvanceOneAsync(target, basis.Revision);
        Assert.Equal(CallStatus.NotAvailable, stale.Status);
        Assert.False(stale.CanContinue);
        Assert.Empty(stale.Commits);
        Assert.Equal(0, stale.Steps);
        Assert.Equal(input.Revision, app.Revision);
        Assert.Equal(TimeSpan.Zero, app.Now);
        var fresh = owner.Query(new("meter.count"));
        Assert.Equal(CallStatus.Succeeded, (await app.AdvanceOneAsync(target, fresh.Revision)).Status);
        Assert.Equal(target, app.Now);
    }

    private static async Task<WorkRef> Schedule(CapabilityClient client, int count)
    {
        WorkRef? last = null;
        for (int number = 0; number < count; number++)
        {
            var r = await client.ScheduleAsync("meter.hit", TimeSpan.FromSeconds(1), new { number });
            Assert.Equal(CallStatus.Accepted, r.Status);
            last = r.Work;
        }
        return Assert.IsType<WorkRef>(last);
    }

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            timeout.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    /// <summary>手动单步保留原上界，每次只交付一个真实边界或一条同刻工作，空查询不增加提交。</summary>
    /// <returns>核对时间步、同刻步、剩余预算和常规批量推进。</returns>
    [Fact]
    public async Task AdvanceOneReturnsAtTheFirstBoundaryAndPreservesFifo()
    {
        await using var app = Setup().Build();
        await app.StartAsync();
        Assert.True(app.IsManualClock);
        var owner = app.Client("owner");
        await Schedule(owner, 2);
        var target = TimeSpan.FromDays(5);
        var boundary = await app.AdvanceOneAsync(target);
        Assert.True(boundary.CanContinue);
        Assert.Equal(TimeSpan.FromSeconds(1), boundary.Now);
        Assert.Equal(target, boundary.Target);
        Assert.Single(boundary.Commits);
        Assert.Equal(0, owner.Query(new("meter.count")).Result.GetInt32());
        var first = await app.AdvanceOneAsync(app.Now);
        Assert.True(first.CanContinue);
        Assert.Single(first.Commits);
        Assert.Equal(1, owner.Query(new("meter.count")).Result.GetInt32());
        var second = await app.AdvanceOneAsync(app.Now);
        Assert.Equal(CallStatus.Succeeded, second.Status);
        Assert.False(second.CanContinue);
        Assert.Equal(2, owner.Query(new("meter.count")).Result.GetInt32());
        Assert.Empty((await app.AdvanceOneAsync(app.Now)).Commits);
        Assert.Equal(second.Revision, app.Revision);
        Assert.Equal(CallStatus.Succeeded, (await app.AdvanceToAsync(target)).Status);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => app.AdvanceOneAsync(TimeSpan.Zero));
    }

    /// <summary>同刻额度和单步预算同时耗尽时必须停下，恢复凭据仍由原宿主管理。</summary>
    /// <returns>核对受阻位置与唯一一次恢复。</returns>
    [Fact]
    public async Task AdvanceOneCannotMaskHardLimit()
    {
        await using var app = Setup().WithRuntimeLimits(maxSameInstantWork: 1).Build();
        await app.StartAsync();
        await Schedule(app.Client("owner"), 2);
        var target = TimeSpan.FromSeconds(2);
        Assert.True((await app.AdvanceOneAsync(target)).CanContinue);
        var blocked = await app.AdvanceOneAsync(app.Now);
        Assert.Equal(CallStatus.BudgetExhausted, blocked.Status);
        Assert.True(blocked.Limit.HasFlag(BudgetLimit.SameInstant));
        Assert.False(blocked.CanContinue);
        Assert.Equal(1, blocked.RemainingDue);
        var block = Assert.IsType<WorkBlock>(app.Blocked);
        Assert.Equal(CallStatus.Succeeded, (await app.RecoverAsync(block, 1))?.Status);
        Assert.Equal(TimeSpan.FromSeconds(1), app.Now);
        Assert.Equal(CallStatus.Succeeded, (await app.AdvanceOneAsync(target)).Status);
    }

    /// <summary>自动时钟不能与外部单步混用。预取消的手动调用没有逻辑效果。</summary>
    /// <returns>分别验证两种装配政策。</returns>
    [Fact]
    public async Task SingleStepRequiresManualClockAndHonorsCancellation()
    {
        await using var scheduled = Setup().UseRealTimeClock(TimeSpan.FromDays(1)).Build();
        await scheduled.StartAsync();
        Assert.False(scheduled.IsManualClock);
        await Assert.ThrowsAsync<InvalidOperationException>(() => scheduled.AdvanceOneAsync(TimeSpan.Zero));
        await using var manual = Setup().Build();
        await manual.StartAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manual.AdvanceOneAsync(TimeSpan.FromDays(2), ct: new CancellationToken(true)));
        Assert.Equal(TimeSpan.Zero, manual.Now);
    }

    /// <summary>A01、A02 同刻有限工作完成一次，恰好耗完时还能走正时间边界。</summary>
    /// <param name="count">同刻工作总量。</param>
    [Theory]
    [InlineData(256)]
    [InlineData(257)]
    public async Task FifoAtDefaultLimit(int count)
    {
        await using var app = Setup().Build();
        await app.StartAsync();
        var client = app.Client("owner");
        var last = await Schedule(client, count);
        var target = TimeSpan.FromSeconds(2);
        var result = await app.AdvanceToAsync(target);
        if (count == 257)
        {
            Assert.Equal(BudgetLimit.SameInstant, result.Limit);
            Assert.Equal(1, result.RemainingDue);
            Assert.Equal(target, result.Target);
            Assert.Equal(256, client.Query(new("meter.count")).Result.GetInt32());
            Assert.Equal(WorkState.Pending, client.Inspect(last));
            var block = Assert.IsType<WorkBlock>(app.Blocked);
            Assert.Equal(TimeSpan.FromSeconds(1), block.Instant);
            result = Assert.IsType<AdvanceResult>(await app.RecoverAsync(block, 1));
            Assert.Null(await app.RecoverAsync(block, 1));
        }
        Assert.Equal(CallStatus.Succeeded, result.Status);
        Assert.Equal(target, app.Now);
        Assert.Equal(count, client.Query(new("meter.count")).Result.GetInt32());
        Assert.Equal(WorkState.Committed, client.Inspect(last));
        Assert.Equal(0, app.PendingWorkCount);
        Assert.Null(app.Blocked);
    }

    /// <summary>A03 只有一次外部脉冲。挂起后授额或取消最后一个工作，暂停期间不能推进。</summary>
    /// <param name="cancel">是否改由授权取消最后一项。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnePulseWaitsWithoutHoldingAdvanceGate(bool cancel)
    {
        var clock = new PulseClock();
        await using var app = Setup().UseRealTimeClock(source: clock).Build();
        await app.StartAsync();
        var client = app.Client("owner");
        var last = await Schedule(client, 257);
        clock.Elapse(60);
        await Until(() => app.Blocked != null && app.AutomaticBudgetExhaustions == 1);
        var block = Assert.IsType<WorkBlock>(app.Blocked);
        Assert.Equal(TimeSpan.FromSeconds(60), block.Target);
        app.Pause();
        if (cancel) Assert.True((await app.CancelAsAdminAsync(last)).Result);
        else Assert.Equal(CallStatus.Accepted, (await app.RecoverAsync(block, 1))?.Status);
        await block.Released.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(1), app.Now);
        app.Resume();
        await Until(() => app.Now == block.Target);
        Assert.Equal(cancel ? WorkState.Cancelled : WorkState.Committed, client.Inspect(last));
        Assert.Equal(cancel ? 256 : 257, client.Query(new("meter.count")).Result.GetInt32());
        await app.StopAsync();
        Assert.True(app.ClockCompletion.IsCompletedSuccessfully);
    }

    /// <summary>A04 即时成功和拒绝都消耗额度。旧 Task 和工作身份不可重写。</summary>
    /// <param name="decline">是否走可消费拒绝。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdmittedExecutionKeepsItsReference(bool decline)
    {
        await using var app = Setup().Build();
        await app.StartAsync();
        var client = app.Client("owner");
        Task<CallResult<JsonElement>> Run(int number) => decline
            ? client.ExecuteAsync(new("meter.decline"))
            : client.ExecuteAsync(new("meter.hit"), new { number });
        for (int i = 0; i < 256; i++)
            Assert.Equal(decline ? CallStatus.Rejected : CallStatus.Committed, (await Run(i)).Status);
        var task = Run(256);
        var pending = await task;
        Assert.Equal(BudgetLimit.SameInstant, pending.Limit);
        var work = Assert.IsType<WorkRef>(pending.Work);
        Assert.Equal(WorkState.Pending, client.Inspect(work));
        Assert.Equal(WorkState.Unauthorized, app.Client("other").Inspect(work));
        Assert.Equal(CallStatus.Unauthorized, (await app.Client("other").CancelAsync(work)).Status);
        Assert.Equal(CallStatus.Succeeded, (await app.RecoverAsync(app.Blocked!, 1))?.Status);
        Assert.Same(pending, await task);
        Assert.Equal(decline ? WorkState.Rejected : WorkState.Committed, client.Inspect(work));
        Assert.Equal(TimeSpan.Zero, app.Now);
        Assert.Equal(0, app.PendingWorkCount);
    }

    /// <summary>A05 代次只用一次，额度按时刻累计。无限派生能在等待时并发关闭。</summary>
    [Fact]
    public async Task SameTickRequiresFreshAuthorityAndStopsAtCap()
    {
        var clock = new PulseClock();
        await using var app = Setup().WithRuntimeLimits(1, 4, 2, 2).UseRealTimeClock(source: clock).Build();
        await using var foreign = Setup().Build();
        await app.StartAsync();
        await foreign.StartAsync();
        await app.Client("owner").ScheduleAsync("meter.loop", TimeSpan.Zero);
        clock.Elapse(60);
        await Until(() => app.Blocked != null);
        var first = app.Blocked!;
        Assert.Null(await foreign.RecoverAsync(first, 1));
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => app.RecoverAsync(first, 1))));
        Assert.Single(results, x => x is not null);
        await Until(() => app.Blocked is { Recoveries: 1 });
        var second = app.Blocked!;
        Assert.NotSame(first, second);
        Assert.Equal(first.Instant, second.Instant);
        Assert.Null(await app.RecoverAsync(first, 1));
        Assert.Null(await app.RecoverAsync(second, 2));
        Assert.NotNull(await app.RecoverAsync(second, 1));
        await Until(() => app.Blocked is { Recoveries: 2 });
        var third = app.Blocked!;
        Assert.Null(await app.RecoverAsync(third, 1));
        Assert.Equal(TimeSpan.Zero, app.Now);
        await Task.WhenAll(app.StopAsync(), app.StopAsync(), app.RecoverAsync(third, 1)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(app.ClockCompletion.IsCompletedSuccessfully);
    }

    /// <summary>A06 队列表满与推进短预算独立，历史裁剪后不能从消失推断结算。</summary>
    /// <param name="history">关闭历史或只保留最新一次。</param>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task CapacityAndExpiredEvidence(int history)
    {
        await using var app = Setup().WithRuntimeLimits(maxPendingWork: 1, historyCapacity: history)
            .WithBudgets(1, 1).Build();
        await app.StartAsync();
        var c = app.Client("owner");
        var work = await Schedule(c, 1);
        var full = await c.ExecuteAsync(new("meter.decline"));
        Assert.Null(full.Work);
        Assert.Equal(BudgetLimit.Pending, full.Limit);
        var result = await app.AdvanceToAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(BudgetLimit.Steps | BudgetLimit.Commits, result.Limit);
        Assert.Equal(WorkState.Pending, c.Inspect(work));
        Assert.True((await c.CancelAsync(work)).Result);
        Assert.False((await c.CancelAsync(work)).Result);
        Assert.Equal(history == 1 ? WorkState.Cancelled : WorkState.UnknownExpired, c.Inspect(work));
        Assert.Equal(CallStatus.Succeeded, (await app.AdvanceToAsync(result.Target)).Status);
        Assert.Equal(WorkState.UnknownExpired, c.Inspect(work));
    }
    /// <summary>短预算来源独立，同时触及硬限制时不能用一次普通让出掩盖。</summary>
    /// <param name="steps">单请求步数。</param>
    /// <param name="commits">单请求提交数。</param>
    /// <param name="limit">首个正边界命中的预算。</param>
    [Theory]
    [InlineData(1, 2, BudgetLimit.Steps)]
    [InlineData(2, 1, BudgetLimit.Commits)]
    public async Task ShortLimitsPreserveTargetAndReportHardLimit(int steps, int commits, BudgetLimit limit)
    {
        await using var app = Setup().WithRuntimeLimits(1).WithBudgets(steps, commits).Build();
        await app.StartAsync();
        var c = app.Client("owner");
        await Schedule(c, 2);
        var target = TimeSpan.FromSeconds(2);
        var boundary = await app.AdvanceToAsync(target);
        Assert.Equal(limit, boundary.Limit);
        Assert.Null(app.Blocked);
        var hard = await app.AdvanceToAsync(target);
        Assert.Equal(limit | BudgetLimit.SameInstant, hard.Limit);
        Assert.Equal(1, hard.RemainingDue);
        var recovered = await app.RecoverAsync(app.Blocked!, 1);
        Assert.Equal(limit, recovered?.Limit);
        Assert.Equal(CallStatus.Succeeded, (await app.AdvanceToAsync(target)).Status);
        Assert.Equal(2, c.Query(new("meter.count")).Result.GetInt32());
        Assert.Equal(0, app.AutomaticBudgetExhaustions);
    }

    /// <summary>保留位置构造、解构和枚举值。工作引用不参与外部 JSON 传输。</summary>
    [Fact]
    public async Task ExistingPositionalCallersAndSerializationStayUsable()
    {
        var legacy = new CallResult<int>(CallStatus.Succeeded, 7, TimeSpan.Zero);
        var (status, revision, _, _, _, _, _, _) = legacy;
        Assert.Equal(7, revision);
        Assert.Equal(CallStatus.Succeeded, status);
        Assert.Equal(10, (int)CallStatus.BudgetExhausted);
        Assert.Equal(5, (int)CancelStatus.Closed);
        Assert.Equal(legacy, legacy with { Limit = BudgetLimit.None });
        Assert.NotEqual(legacy, legacy with { Limit = BudgetLimit.Pending });
        Assert.DoesNotContain("\"Limit\"", System.Text.Json.JsonSerializer.Serialize(legacy));
        await using var first = Setup().Build();
        await using var second = Setup().Build();
        await Task.WhenAll(first.StartAsync(), second.StartAsync());
        var scheduled = await first.Client("owner").ScheduleAsync("meter.hit", TimeSpan.Zero, new { number = 0 });
        var json = System.Text.Json.JsonSerializer.Serialize(scheduled);
        Assert.DoesNotContain("\"Work\"", json);
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize<CallResult<VoidResult>>(json)!.Work);
        var other = second.Client("owner");
        Assert.Equal(WorkState.Unauthorized, other.Inspect(scheduled.Work!));
        Assert.Equal(CallStatus.Unauthorized, (await other.CancelAsync(scheduled.Work!)).Status);
        Assert.Equal(CallStatus.Unauthorized, (await second.CancelAsAdminAsync(scheduled.Work!)).Status);
        Assert.Equal(1, first.PendingWorkCount);
    }

}
