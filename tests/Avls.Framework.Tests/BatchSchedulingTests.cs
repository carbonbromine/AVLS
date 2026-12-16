// ============================================================================
// 模块分层：Test - Framework 状态适配（Avls.Framework.Tests）
// 文件职责：以独立应用实例验证 R4.1 C01–C03 的预约隔离和 E02 的可选查询、子事务语义。
// ============================================================================

using System.Text.Json;
using System.ComponentModel;

namespace Avls.Framework.Tests;

/// <summary>测试用的稳定预约代次与本运行实例凭据。真实业务还应校验请求身份和预约归属。</summary>
/// <param name="Generation">业务代次，只在成功预约时递增。</param>
/// <param name="Credential">只在当前实例有效的私有绑定。</param>
public sealed record BatchBooking(int Generation, string Credential);

[Plugin("batch")]
internal sealed partial class BatchProbe : IAvlsPlugin
{
    private static readonly StateRef<BatchBooking> Booking = StateRef.Define("booking", new BatchBooking(0, ""));
    private static readonly StateRef<int> Cost = StateRef.Define("cost", 0);

    // 仅供反例故意复制旧凭据、过期上下文和跨实例引用，不在插件可变字段维护任何工作索引。
    internal string Captured { get; private set; } = "";
    internal string Replay { get; set; } = "";
    internal WorkRef? Escaped { get; set; }
    internal PluginQueryContext? QueryFrame { get; private set; }

    /// <summary>只向测试驱动开放必要操作，模拟一个未安装的可选提供方。</summary>
    /// <param name="b">当前装配中的声明器。</param>
    public void Configure(PluginBuilder b)
    {
        b.Optional("missing");
        foreach (string name in new[] { "book", "cancel", "replay", "foreign", "attempt", "invalid" })
            b.Grant(name, "tester", Access.Execute);
        b.Grant("observe", "tester", Access.Query);
        b.Grant("optional", "tester", Access.Query);
    }

    [Transaction("finish", Modes = Access.Schedule)]
    private void Finish(PluginTransactionContext ctx) => ctx.States.Set(Cost, ctx.States.Get(Cost) + 1);

    [Transaction("book", Modes = Access.Execute, Consumable = true, Description = "创建预约"), Export]
    private string Book(PluginTransactionContext ctx)
    {
        var at = ctx.Now + TimeSpan.FromSeconds(1);
        var batch = ctx.TryScheduleBatch(new("finish", at), new("finish", at));
        if (batch.Status != BatchStatus.Accepted)
            return batch.Work.Count == 0 ? batch.Status.ToString() : "partial";

        // 同一批中的第二项在根内撤销，第一项在私有状态中按业务代次绑定，后续操作只使用已提交状态。
        if (!ctx.Cancel(batch.Work[1]) || ctx.Cancel(batch.Work[1])) ctx.Reject("cancel", "撤销失败");
        Escaped = batch.Work[0];
        Captured = ctx.BindReservation(Escaped);
        var previous = ctx.States.Get(Booking);
        ctx.States.Set(Booking, new(previous.Generation + 1, Captured));
        return batch.Status.ToString();
    }

    [Transaction("cancel", Modes = Access.Execute, Consumable = true, Description = "撤销指定代次的预约"), Export]
    private bool Cancel(PluginTransactionContext ctx, [Description("业务代次")] int generation,
        [Description("模拟根拒绝")] bool rollback)
    {
        var booking = ctx.States.Get(Booking);
        if (booking.Generation != generation) return false;
        bool removed = ctx.CancelReservation(booking.Credential);
        if (rollback) ctx.Reject("undo", "撤回取消");
        return removed;
    }

    [Transaction("replay", Modes = Access.Execute, Consumable = true, Description = "验证旧凭据"), Export]
    private bool ReplayBinding(PluginTransactionContext ctx) => ctx.CancelReservation(Replay);

    [Transaction("foreign", Modes = Access.Execute, Consumable = true, Description = "验证跨实例引用"), Export]
    private bool Foreign(PluginTransactionContext ctx)
    {
        try { return ctx.Cancel(Escaped!); }
        catch (ArgumentException) { return false; }
    }

    private bool Closed(PluginReadContext ctx) => ctx.States.Get(Cost) < 0;

    [Query("hidden", Description = "动态不可用的查询"), AvailableWhen(nameof(Closed)), Export]
    private int ReadClosed(PluginQueryContext ctx) => throw new InvalidOperationException("不应进入。");

    [Query("observe", Description = "读取已提交成本"), Export]
    private int Read(PluginQueryContext ctx) => ctx.States.Get(Cost);

    [Query("optional", Description = "查看可选查询的受限状态"), Export]
    private bool Optional(PluginQueryContext ctx)
    {
        QueryFrame = ctx;
        return ctx.Query(new("missing.value"), failure: FailureMode.Optional).Status == CallStatus.NotAvailable &&
            ctx.Query(new("hidden"), failure: FailureMode.Optional).Status == CallStatus.NotAvailable &&
            ctx.Query(new("unknown"), failure: FailureMode.Optional).Status == CallStatus.Unauthorized &&
            ctx.Query(new("private.secret"), failure: FailureMode.Optional).Status == CallStatus.Unauthorized &&
            ctx.Query(new("observe"), failure: FailureMode.Optional).HasResult;
    }

    [Transaction("closed", Modes = Access.Invoke, Description = "动态不可用的子操作"), AvailableWhen(nameof(Closed)), Export]
    private bool ClosedAction(PluginTransactionContext ctx) => throw new InvalidOperationException("不应进入。");

    [Transaction("child")]
    private bool AttemptChild(PluginTransactionContext ctx, [Description("是否拒绝整根")] bool reject)
    {
        ctx.States.Set(Cost, ctx.States.Get(Cost) + 1);
        if (reject) ctx.Reject("lost", "撤回根");
        return false;
    }

    [Transaction("attempt", Modes = Access.Execute, Consumable = true, Description = "观察可选调用与子事务拒绝"), Export]
    private bool Attempt(PluginTransactionContext ctx, [Description("是否拒绝整根")] bool reject)
    {
        if (ctx.Query(new("missing.value"), failure: FailureMode.Optional).Status != CallStatus.NotAvailable ||
            ctx.Query(new("hidden"), failure: FailureMode.Optional).Status != CallStatus.NotAvailable ||
            ctx.Invoke(new("closed"), failure: FailureMode.Optional).Status != CallStatus.NotAvailable)
            ctx.Reject("unexpected", "未预期的分支");
        ctx.States.Set(Cost, ctx.States.Get(Cost) + 2);
        return ctx.Invoke(new("child"), new { reject }, failure: FailureMode.Optional).Result.GetBoolean();
    }

    [Query("bad")]
    private double InvalidOutput(PluginQueryContext ctx) => double.NaN;

    [Transaction("invalid", Modes = Access.Execute, Consumable = true, Description = "故意捕获查询协议异常"), Export]
    private void Invalid(PluginTransactionContext ctx, [Description("模拟输入编码失败")] bool input)
    {
        ctx.States.Set(Cost, 500);
        try
        {
            if (input) ctx.Query(new("observe"), new { value = double.NaN }, failure: FailureMode.Optional);
            else ctx.Query(new("bad"), failure: FailureMode.Optional);
        }
        catch (InvalidOperationException) { /* 即使插件主动吞掉异常，根也不得发布。 */ }
    }
}

[Plugin("private")]
internal sealed partial class PrivateQueryProbe : IAvlsPlugin
{
    [Query("secret")]
    private int Read(PluginQueryContext ctx) => 99;
}

/// <summary>通过生成器、框架、真实宿主和驱动验证批量排期、预约和可选查询。</summary>
public sealed class BatchSchedulingTests
{
    private static AvlsApplication Create(BatchProbe probe, int capacity = 16) =>
        AvlsApplication.CreateBuilder().UseManualClock().WithRuntimeLimits(maxPendingWork: capacity)
            .AddPrincipal("tester").AddPlugin(probe).AddPlugin(new PrivateQueryProbe()).Build();

    /// <summary>容量只允许一条时两项申请返回可处理的失败，不遗留任何工作。</summary>
    [Fact]
    public async Task C01_SdkReportsCapacityWithoutPartialAdmission()
    {
        await using var app = Create(new(), 1);
        await app.StartAsync();
        var result = await app.Client("tester").ExecuteAsync(new("batch.book"));
        Assert.Equal(CallStatus.Committed, result.Status);
        Assert.Equal(nameof(BatchStatus.CapacityExceeded), result.Result.GetString());
        Assert.Equal(0, app.PendingWorkCount);
    }

    /// <summary>预约绑定经私有状态往返，撤销拒绝时恢复，旧代次、旧号和已完成工作均不能重复撤销。</summary>
    [Fact]
    public async Task C02_ReservationIsResolvedAgainstCurrentDraftAndGeneration()
    {
        var plugin = new BatchProbe();
        await using var app = Create(plugin);
        await app.StartAsync();
        var client = app.Client("tester");
        Assert.Equal(nameof(BatchStatus.Accepted), (await client.ExecuteAsync(new("batch.book"))).Result.GetString()!);
        Assert.Equal(1, app.PendingWorkCount);
        plugin.Replay = plugin.Captured;
        async Task<CallResult<JsonElement>> Cancel(int generation, bool rollback = false) =>
            await client.ExecuteAsync(new("batch.cancel"), new { generation, rollback });
        Assert.Equal(CallStatus.Rejected, (await Cancel(1, true)).Status);
        Assert.Equal(1, app.PendingWorkCount);
        Assert.True((await Cancel(1)).Result.GetBoolean());
        Assert.False((await Cancel(1)).Result.GetBoolean());
        Assert.Equal(0, app.PendingWorkCount);

        Assert.Equal(nameof(BatchStatus.Accepted), (await client.ExecuteAsync(new("batch.book"))).Result.GetString()!);
        Assert.False((await Cancel(1)).Result.GetBoolean());
        Assert.False((await client.ExecuteAsync(new("batch.replay"))).Result.GetBoolean());
        Assert.Equal(1, app.PendingWorkCount);
        Assert.Equal(CallStatus.Succeeded, (await app.AdvanceToAsync(TimeSpan.FromSeconds(1))).Status);
        Assert.Equal(1, client.Query(new("batch.observe")).Result.GetInt32());
        Assert.False((await Cancel(2)).Result.GetBoolean());
        Assert.Equal(0, app.PendingWorkCount);
    }

    /// <summary>同名双实例拥有相同裸序号，旧凭据、伪造凭据、裸序号均无法定位；跨实例引用为协议错误。</summary>
    [Fact]
    public async Task C03_EqualSerialInTwoApplicationsCannotAuthorizeCancellation()
    {
        var first = new BatchProbe();
        var second = new BatchProbe();
        await using var a = Create(first);
        await using var b = Create(second);
        await Task.WhenAll(a.StartAsync(), b.StartAsync());
        Assert.Equal(nameof(BatchStatus.Accepted), (await a.Client("tester").ExecuteAsync(new("batch.book"))).Result.GetString()!);
        var client = b.Client("tester");
        Assert.Equal(nameof(BatchStatus.Accepted), (await client.ExecuteAsync(new("batch.book"))).Result.GetString()!);
        Assert.Equal(first.Escaped!.Serial, second.Escaped!.Serial);
        Assert.NotEqual(first.Captured, second.Captured);
        string altered = (second.Captured[0] == '0' ? "1" : "0") + second.Captured[1..];
        foreach (var invalid in new[] { first.Captured, altered, second.Escaped.Serial.ToString(), "" })
        {
            second.Replay = invalid;
            var replay = await client.ExecuteAsync(new("batch.replay"));
            Assert.Equal(CallStatus.Committed, replay.Status);
            Assert.False(replay.Result.GetBoolean());
            Assert.Equal(1, b.PendingWorkCount);
        }
        second.Escaped = first.Escaped;
        Assert.Equal(CallStatus.Faulted, (await client.ExecuteAsync(new("batch.foreign"))).Status);
        Assert.Equal(1, a.PendingWorkCount);
        Assert.Equal(2, b.PendingWorkCount);
    }

    /// <summary>可选查询缺失和动态不可用允许继续，必要子拒绝整根回滚，正常失败保留父子实际成本。</summary>
    [Fact]
    public async Task E02_OptionalQueriesDoNotWeakenNestedRejection()
    {
        var probe = new BatchProbe();
        await using var app = Create(probe);
        await app.StartAsync();
        var client = app.Client("tester");
        Assert.True(client.Query(new("batch.optional")).Result.GetBoolean());
        Assert.Throws<InvalidOperationException>(() => probe.QueryFrame!.Query(new("missing.value"), failure: FailureMode.Optional));
        var rejected = await client.ExecuteAsync(new("batch.attempt"), new { reject = true });
        Assert.Equal(CallStatus.Rejected, rejected.Status);
        Assert.Equal(0, client.Query(new("batch.observe")).Result.GetInt32());
        var failed = await client.ExecuteAsync(new("batch.attempt"), new { reject = false });
        Assert.Equal(CallStatus.Committed, failed.Status);
        Assert.True(failed.HasResult);
        Assert.False(failed.Result.GetBoolean());
        Assert.Equal(3, client.Query(new("batch.observe")).Result.GetInt32());
    }

    /// <summary>查询序列化异常不能被当作可选依赖缺失，外层吞异常后事务仍回滚。</summary>
    /// <param name="input">分别触发入参编码故障和查询输出编码故障。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task E02_CaughtQueryProtocolViolationIsStillFaulted(bool input)
    {
        await using var app = Create(new());
        await app.StartAsync();
        var client = app.Client("tester");
        var result = await client.ExecuteAsync(new("batch.invalid"), new { input });
        Assert.Equal(CallStatus.Faulted, result.Status);
        Assert.Equal(0, client.Query(new("batch.observe")).Result.GetInt32());
    }
}
