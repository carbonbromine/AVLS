// ============================================================================
// 模块分层：Test - 连续生活验收（Avls.Kernel.Tests.Acceptance）
// 文件职责：核对跨参与者的座位守恒、必达失败和故障传播。
// ============================================================================

using Avls.LifeCorePrototype;
using Avls.Framework;

namespace Avls.Kernel.Tests.Acceptance;

/// <summary>必达预测不通过各自抢先写入资源状态决定胜者。</summary>
public sealed class CompetitionR41Tests
{
    private static async Task<AvlsApplication> Open(bool broken, bool reverse)
    {
        var builder = AvlsApplication.CreateBuilder().UseManualClock().StartAt(LifeScenarios.Start)
            .AddPrincipal("events").AddPrincipal("audit");
        if (reverse) builder.AddPlugin<BobPlugin>().AddPlugin(new SeatPlugin(broken)).AddPlugin<AlicePlugin>();
        else builder.AddPlugin<AlicePlugin>().AddPlugin(new SeatPlugin(broken)).AddPlugin<BobPlugin>();
        var app = builder.Build();
        await app.StartAsync();
        return app;
    }

    /// <summary>E03 有预约按预约顺序，否则按稳定标识。两个处理器均进入了时间边界。</summary>
    /// <param name="reserved">是否让第二位参与者先预约。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SeatOwnerDecidesAfterBothPredictions(bool reserved)
    {
        foreach (bool reverse in new[] { false, true })
        {
            await using var app = await Open(false, reverse);
            var events = app.Client("events");
            if (reserved)
            {
                await events.Run("seat.reserve", new { id = "bob" });
                await events.Run("seat.reserve", new { id = "alice" });
            }
            await app.Reach(1);
            await app.Reach(2);
            var book = app.Client("audit").Read<SeatBook>("seat.inspect");
            Assert.Equal(2, book.Arrivals);
            Assert.Empty(book.Claims);
            Assert.Equal(reserved ? "bob" : "alice", book.Holder);
            Assert.Equal(reserved ? 5 : 3, book.Alice);
            Assert.Equal(reserved ? 3 : 5, book.Bob);
            Assert.Equal(2, book.Income);
            Assert.Equal(10, book.Alice + book.Bob + book.Income);
        }
    }

    /// <summary>E03 进入必达处理器后拒绝，整段时间与两份申请同时撤销。</summary>
    [Fact]
    public async Task RejectInsidePredictionRollsBackBothClaims()
    {
        await using var app = await Open(true, false);
        var result = await app.AdvanceToAsync(app.Now + TimeSpan.FromMinutes(1));
        Assert.Equal(CallStatus.Faulted, result.Status);
        Assert.Equal(LifeScenarios.Start, app.Now);
        Assert.Equal(0, app.Revision);
        Assert.Empty(result.Commits);
        var book = app.Client("audit").Read<SeatBook>("seat.inspect");
        Assert.Equal(0, book.Arrivals);
        Assert.Empty(book.Claims);
        Assert.Equal(0, book.Income);
        Assert.Equal("", book.Holder);
    }

    /// <summary>手写无参入口以空对象匹配客户端的空实参。</summary>
    public sealed record Empty;

    /// <summary>隔离出一项故障指令，使协议违规和约束失败在可消费入口上发生。</summary>
    [Plugin("fault")]
    private sealed class Broken(int kind) : IAvlsPlugin
    {
        private readonly StateRef<int> _counter = StateRef.Define("counter", 0);

        public void Declare(PluginBuilder builder)
        {
            builder.RegisterState(_counter);
            builder.Transaction<Empty, VoidResult>("step", "反例", Access.Execute,
                kind != 0, true, null, (ctx, _) =>
                {
                    ctx.States.Set(_counter, 1);
                    if (kind == 0) ctx.Reject("MUST", "必达失败。");
                    if (kind == 1) ctx.States.Get<int>("fault.missing");
                    return default;
                }, false);
            builder.Query<Empty, int>("read", "故障后审计", true, null, (ctx, _) => ctx.States.Get(_counter), false);
            builder.Grant("read", "audit", Access.Query);
            builder.Grant("step", "events", Access.Execute);
            builder.ValidateTransition(ctx =>
            {
                if (kind == 2 && ctx.Current.Get(_counter) != ctx.Before.Get(_counter))
                    throw new InvalidOperationException("破坏了故障夹具不变量。");
            });
        }
    }

    /// <summary>B05 必达拒绝、越权访问和破坏不变量均阻止发布，后续驱动仍可见故障。</summary>
    /// <param name="kind">零为显式必达，一为协议违规，二为不变量破坏。</param>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MustSucceedAndFatalFailuresPropagate(int kind)
    {
        await using var app = AvlsApplication.CreateBuilder().UseManualClock()
            .AddPrincipal("events").AddPrincipal("audit").AddPlugin(new Broken(kind)).Build();
        await app.StartAsync();
        var receipt = await app.Client("events").ExecuteAsync(new("fault.step"));
        Assert.Equal(CallStatus.Faulted, receipt.Status);
        Assert.Equal(CallStatus.Faulted, (await app.AdvanceToAsync(TimeSpan.FromMinutes(1))).Status);
        Assert.Equal(TimeSpan.Zero, app.Now);
        var read = app.Client("audit").Query(new("fault.read"));
        Assert.Equal(CallStatus.Succeeded, read.Status);
        Assert.Equal(0, read.Result.GetInt32());
    }
}
