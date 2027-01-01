// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：独立检验自愿中断的控制权、原键幂等和业务会话的唯一终态。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using static Avls.Life.Activity.Tests.World;

namespace Avls.Life.Activity.Tests;

internal sealed partial class Dm
{
    // 本人表态可被拒绝，与正式 lc.dm.intend 相同。原 dm.control 仍保留必要工作的语义。
    [Transaction("try_control", Modes = Access.Execute, Consumable = true, Description = "提交可被拒绝的控制"), Export]
    private Receipt TryControl(PluginTransactionContext ctx, [Description("版本控制")] ControlRequest request) =>
        ctx.ControlActivity(request);
}

/// <summary>只向活动插件报告会话。故意返回互相冲突的结束证据，用真实事务核验回滚。</summary>
[Plugin("sustain")]
internal sealed partial class Sustained(string fault, long? finishBy, EffortReading? reading) : IAvlsPlugin
{
    private readonly StateRef<Evidence> _evidence = StateRef.Define<Evidence>("evidence", new([], []));
    private readonly StateRef<int> _stops = StateRef.Define("stops", 0);

    internal static ActionBinding Action(bool allow) => ActionBinding.For<StartInput, Started>(
        new ActionSpec("hold", "sustain.start", [new("fixed", 5, 5, Interruptible: allow)],
            [new("Started", Effect.Running)], IdPath: "sessionId") { InterruptCommand = "leave" });

    /// <summary>测试主体只查累计次数，两个写入口仅限活动插件。</summary>
    public void Configure(PluginBuilder builder)
    {
        builder.GrantRead(_evidence, "lc.activity");
        builder.Grant("start", "lc.activity", Access.Invoke);
        builder.Grant("leave", "lc.activity", Access.Invoke);
        builder.Grant("count", "tester", Access.Query);
    }

    [Transaction("start", Description = "建立尚未完成的会话"), Export]
    private Started Start(PluginTransactionContext ctx, [Description("本次尝试")] long operationKey)
    {
        ctx.States.Set(_evidence, new([], [new("original", operationKey, 7, true)
            { Effort = reading, FinishBy = finishBy }]));
        return new("Started", "original");
    }

    [Transaction("leave", Description = "确认结束原会话"), Export]
    private bool Leave(PluginTransactionContext ctx, [Description("本地会话")] string sessionId,
        [Description("原尝试")] long operationKey)
    {
        var original = ctx.States.Get(_evidence).Sessions.Single();
        if (original.Id != sessionId || original.OperationKey != operationKey) return false;
        ctx.States.Set(_stops, ctx.States.Get(_stops) + 1);
        var terminal = original with { Eligible = false, Completed = false, Version = 8 };
        Session[] sessions = fault switch
        {
            "missing" => [],
            "session" => [terminal with { Id = "different" }],
            "key" => [terminal with { OperationKey = operationKey + 1 }],
            "old" => [terminal with { Version = original.Version }],
            "eligible" => [terminal with { Eligible = true }],
            "success" => [terminal with { Completed = true }],
            "duplicate" => [terminal, terminal with { Completed = true }],
            _ => [terminal]
        };
        ctx.States.Set(_evidence, new([], sessions));
        return fault != "reject";
    }

    [Query("count", Description = "已提交的提前结束次数"), Export]
    private int Count(PluginQueryContext ctx) => ctx.States.Get(_stops);
}

/// <summary>直接经控制者检验活动语义，不依赖角色是否决定中断。</summary>
public sealed partial class InterruptionTests
{
    private static async Task<World> Begin(string fault = "", bool allow = true,
        long? by = null, EffortReading? reading = null, long expires = long.MaxValue)
    {
        var w = await World.Start([Allow("first", new Choice("hold")) with { Remaining = 1, ExpiresAtTicks = expires }],
            [Sustained.Action(allow)], [new Sustained(fault, by, reading)]);
        Assert.True((await w.Submit(Create(1, "first", Step("hold")))).Accepted);
        await w.At();
        Assert.Equal(Phase.Running, w.Status(1).Phase);
        Assert.Equal(1, w.Read<int>("auth.count"));
        return w;
    }

    /// <summary>已占用最后一次许可仍可放弃原尝试。同号回放、同号异参和旧版本均不重入业务。</summary>
    [Fact]
    public async Task OnlyOneStopCanBeCommitted()
    {
        await using var w = await Begin();
        var running = w.Status(1);
        Assert.True(running.Participation!.CanInterrupt);
        Task<Receipt> Send(ControlRequest request) => w.Execute<Receipt>("dm.control", new { request });
        var stop = new ControlRequest(2, 1, running.Revision, Control.Interrupt);
        Assert.Equal("Stale", (await Send(stop with { ExpectedRevision = 0 })).Code);
        var result = await Send(stop);
        Assert.True(result.Accepted);
        Assert.Equal(result, await Send(stop));
        Assert.Equal("Conflict", (await Send(stop with { Operation = Control.Withdraw })).Code);
        Assert.Equal("Stale", (await Send(stop with { RequestNo = 3 })).Code);
        Assert.Equal("Stage", (await w.Command(3, 1, Control.Interrupt)).Code);
        Assert.Null(w.Status(1).Participation);
        Assert.Equal(Phase.Closed, w.Status(1).Phase);
        var last = w.Handoff(1).Last!;
        Assert.Equal(running.OperationKey, last.OperationKey);
        Assert.Equal("Voluntary", last.Code);
        Assert.Equal("Interrupted", last.Stage);
        Assert.Equal(1, w.Read<int>("sustain.count"));
        Assert.Equal(1, w.Read<int>("auth.count"));
    }

    /// <summary>授权失效、显式暂停和不可中断模式均不能调用业务终止入口。</summary>
    [Theory]
    [InlineData("revoke")]
    [InlineData("pause")]
    [InlineData("protected")]
    public async Task CannotReuseOldEligibility(string cause)
    {
        await using var w = await Begin(allow: cause != "protected");
        if (cause == "revoke") await w.Run("auth.revoke", new { id = "first" });
        if (cause == "pause") Assert.True((await w.Command(2, 1, Control.Pause)).Accepted);
        var before = w.Status(1);
        Assert.False(before.Participation?.CanInterrupt == true);
        Assert.Equal("Stage", (await w.Command(3, 1, Control.Interrupt)).Code);
        Assert.Equal(before, w.Status(1));
        Assert.Equal(0, w.Read<int>("sustain.count"));
    }

    /// <summary>错误业务结果不能部分提交。包含同版本、异键以及先失败后成功的冲突终态。</summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("session")]
    [InlineData("key")]
    [InlineData("old")]
    [InlineData("eligible")]
    [InlineData("success")]
    [InlineData("duplicate")]
    [InlineData("reject")]
    public async Task InconsistentClosureCannotReleaseResources(string fault)
    {
        await using var w = await Begin(fault);
        var before = w.Status(1);
        var request = new ControlRequest(2, 1, before.Revision, Control.Interrupt);
        var attempt = await w.Client.ExecuteAsync(new("dm.try_control"), new { request });
        Assert.Equal(CallStatus.Rejected, attempt.Status);
        Assert.Equal(before, w.Status(1));
        Assert.True(w.Status(1).Participation!.Engaged);
        Assert.Equal(0, w.Read<int>("sustain.count"));
        Assert.True((await w.Command(2, 1, Control.Pause)).Accepted);
    }

    /// <summary>相同的业务拒绝交给必要工作时仍然阻止推进，活动插件不能替控制者选择顶层策略。</summary>
    [Fact]
    public async Task TheControllerOwnsItsRejectionPolicy()
    {
        await using var w = await Begin("reject");
        var before = w.Status(1);
        var request = new ControlRequest(2, 1, before.Revision, Control.Interrupt);
        Assert.Equal(CallStatus.Faulted, (await w.Client.ExecuteAsync(new("dm.control"), new { request })).Status);
        Assert.Equal(before, w.Status(1));
        Assert.Equal(0, w.Read<int>("sustain.count"));
    }
}
