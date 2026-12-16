// ============================================================================
// 模块分层：Test - ModelPolicyTests
// 文件职责：在真实生成清单、完整装配和有界宿主上验证模型授权、过期拒绝与必达故障。
// ============================================================================

using System.ComponentModel;

namespace Avls.Framework.Tests;

[Plugin("gateway")]
internal sealed partial class PolicyGateway(string? invalid = null) : IAvlsPlugin
{
    private static readonly StateRef<bool> Open = StateRef.Define("open", true);
    private static readonly StateRef<int> Count = StateRef.Define("count", 0);

    /// <summary>模型只可观察和提交，可信世界事件独立获得排期、调整条件与故障夹具的权限。</summary>
    /// <param name="b">本提供者的声明作用域。</param>
    public void Configure(PluginBuilder b)
    {
        if (invalid != "no_input")
            b.Grant("intent", "pilot", invalid == "combined" ? Access.Execute | Access.Schedule : Access.Execute);
        if (invalid != "no_observation") b.Grant("observe", "pilot", Access.Query);
        switch (invalid)
        {
            case "read": b.GrantRead(Count, "pilot"); break;
            case "schedule": b.Grant("intent", "pilot", Access.Schedule); break;
            case "extra": b.Grant("change", "pilot", Access.Execute); break;
            case "invoke": b.Grant("intent", "pilot", Access.Invoke); break;
            case "audit": b.Grant("audit", "pilot", Access.Query); break;
        }
        b.Grant("intent", "events", Access.Schedule);
        foreach (string name in new[] { "change", "required", "illegal", "corrupt" })
            b.Grant(name, "events", Access.Execute);
        b.Constraint(snapshot =>
        {
            if (snapshot.States.Get(Count) < 0) throw new InvalidOperationException("计数不变量被破坏。");
        });
    }

    private bool Allowed(PluginReadContext ctx) => ctx.States.Get(Open);

    [Query("observe", Description = "观察计数"), Export]
    private int Observe(PluginQueryContext ctx) => ctx.States.Get(Count);

    [Query("audit", Description = "检查内部条件"), Export]
    private bool Audit(PluginQueryContext ctx) => ctx.States.Get(Open);

    [Transaction("intent", Description = "递交申请", Modes = Access.Execute | Access.Schedule, Consumable = true),
        Export, AvailableWhen(nameof(Allowed))]
    private void Apply(PluginTransactionContext ctx) => ctx.States.Set(Count, ctx.States.Get(Count) + 1);

    [Transaction("change", Description = "切换开放条件", Modes = Access.Execute), Export]
    private void Set(PluginTransactionContext ctx, [Description("是否开放")] bool open) => ctx.States.Set(Open, open);

    [Transaction("required", Description = "必达拒绝", Modes = Access.Execute, Consumable = false),
        Export, AvailableWhen(nameof(Allowed))]
    private void Required(PluginTransactionContext ctx)
    {
        ctx.States.Set(Count, 7);
        ctx.Reject("STOP", "必达命令不允许此类拒绝。");
    }

    [Transaction("illegal", Description = "非法结果", Modes = Access.Execute, Consumable = true), Export]
    private double Illegal(PluginTransactionContext ctx)
    {
        ctx.States.Set(Count, 8);
        return double.NaN;
    }

    [Transaction("corrupt", Description = "破坏不变量", Modes = Access.Execute, Consumable = true), Export]
    private void Corrupt(PluginTransactionContext ctx) => ctx.States.Set(Count, -1);
}

[Plugin("side")]
internal sealed partial class PolicySide : IAvlsPlugin
{
    /// <summary>另一个提供者误把可直接发布成果的操作授予模型。</summary>
    /// <param name="b">与网关独立声明的作用域。</param>
    public void Configure(PluginBuilder b) => b.Grant("publish", "pilot", Access.Execute);

    [Transaction("publish", Description = "发布成果", Modes = Access.Execute, Consumable = true), Export]
    private void Publish(PluginTransactionContext ctx) { }
}

[Plugin("manual")]
internal sealed partial class ManualPolicy(bool? consumable, bool exported = true) : IAvlsPlugin
{
    private sealed record Empty;

    /// <summary>手写注册与生成器声明走同一个静态检查，旧布尔入口本身要求显式传入策略。</summary>
    /// <param name="b">本插件的装配器。</param>
    public void Configure(PluginBuilder b)
    {
        if (consumable is { } explicitValue)
            b.Transaction<Empty, VoidResult>("submit", "手写意图", Access.Execute, explicitValue,
                exported, null, (_, _) => default, false);
        else
            b.DeclareTransaction<Empty, VoidResult>("submit", "手写意图", Access.Execute, null,
                exported, _ => true, (_, _) => default, false);
        b.Grant("submit", "pilot", Access.Execute);
        b.Grant("observe", "pilot", Access.Query);
    }

    [Query("observe", Description = "观察"), Export]
    private bool Observe(PluginQueryContext ctx) => true;
}

/// <summary>B01、B02、B05 的宿主回归。使用与身份名称无关的显式模型装配。</summary>
public sealed class ModelPolicyTests
{
    private static AvlsApplicationBuilder Strict(string? invalid = null) =>
        AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("events")
            .AddModelPrincipal("pilot", "gateway.observe", "gateway.intent").AddPlugin(new PolicyGateway(invalid));

    /// <summary>直接排期不得接纳。已失效的立即意图与获准排期分别消费拒绝，后续仍可合法提交。</summary>
    /// <returns>等待所有接纳、到期与结算完成。</returns>
    [Fact]
    public async Task StaleIntent_RejectsWithoutChangingStateOrBlockingLaterWork()
    {
        await using var app = Strict().Build();
        await app.StartAsync();
        var pilot = app.Client("pilot");
        var events = app.Client("events");
        var due = TimeSpan.FromTicks(7);

        // 1. 保留先前发现的调用名，到执行时故意使用已经失效的发现结果。
        var tools = pilot.Discover();
        Assert.Equal(2, tools.Count);
        var intent = Assert.Single(tools, x => x.Modes == Access.Execute).Name;
        Assert.Equal("gateway.intent", intent);
        Assert.Equal("gateway.observe", Assert.Single(tools, x => x.Modes == Access.Query).Name);
        var denied = await pilot.ScheduleAsync(intent, due);
        Assert.Equal(CallStatus.Rejected, denied.Status);
        Assert.Null(denied.WorkId);
        Assert.Null(denied.Work);
        Assert.Equal(0, app.Revision);
        Assert.Equal(0, app.PendingWorkCount);

        // 2. 另一个主体在可用时完成接纳。改变世界之后，旧模型请求必须走正常的拒绝结算。
        var trusted = await events.ScheduleAsync(intent, due);
        Assert.Equal(CallStatus.Accepted, trusted.Status);
        var scheduled = Assert.IsType<WorkRef>(trusted.Work);
        Assert.Equal(WorkState.Unauthorized, pilot.Inspect(scheduled));
        Assert.Equal(CallStatus.Committed, (await events.ExecuteAsync(new("gateway.change"), new { open = false })).Status);
        Assert.DoesNotContain(pilot.Discover(), x => x.Name == intent);
        var stale = await pilot.ExecuteAsync(new(intent));
        Assert.Equal(CallStatus.Rejected, stale.Status);
        Assert.False(stale.HasResult);
        var original = Assert.IsType<WorkRef>(stale.Work);
        Assert.Equal(WorkState.Rejected, pilot.Inspect(original));
        Assert.Equal(CallStatus.Unauthorized, (await pilot.CancelAsync(original)).Status);
        Assert.Equal(1, app.PendingWorkCount);

        // 3. 到期条件重新计算。不应再次尝试、吞下必达故障或在拒绝根中发布处理器草稿。
        var advanced = await app.AdvanceToAsync(due);
        Assert.Equal(CallStatus.Succeeded, advanced.Status);
        Assert.Single(advanced.Commits, c => c.WorkId == trusted.WorkId && c.Source == "RejectionSettlement");
        Assert.Equal(WorkState.Rejected, events.Inspect(scheduled));
        Assert.Equal(0, app.PendingWorkCount);
        Assert.Equal(0, pilot.Query(new("gateway.observe")).Result.GetInt32());
        Assert.Equal(CallStatus.Committed, (await events.ExecuteAsync(new("gateway.change"), new { open = true })).Status);
        Assert.Equal(CallStatus.Committed, (await pilot.ExecuteAsync(new(intent))).Status);
        Assert.Equal(1, pilot.Query(new("gateway.observe")).Result.GetInt32());
    }

    /// <summary>核查全部提供者的最终授权。额外权限、位组合及指定入口不全均不得交付。</summary>
    /// <param name="invalid">要注入的错误声明。</param>
    [Theory]
    [InlineData("no_input")]
    [InlineData("no_observation")]
    [InlineData("read")]
    [InlineData("combined")]
    [InlineData("schedule")]
    [InlineData("extra")]
    [InlineData("invoke")]
    [InlineData("audit")]
    [InlineData("side")]
    public void ModelGrantViolations_FailDuringBuild(string invalid)
    {
        var builder = Strict(invalid);
        if (invalid == "side") builder.AddPlugin(new PolicySide());
        var error = Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Contains("pilot", error.Message);
        if (invalid == "side") Assert.Contains("side.publish", error.Message);
        Assert.Throws<InvalidOperationException>(() => builder.Build());
    }

    /// <summary>非法模型路由不得部分登记主体，成功登记后也不能覆盖成普通身份。</summary>
    [Fact]
    public void ModelIdentity_CannotBeShadowedOrPartiallyRegistered()
    {
        var builder = AvlsApplication.CreateBuilder();
        Assert.Throws<ArgumentException>(() => builder.AddModelPrincipal("pilot", "observe", "gateway.intent"));
        builder.AddModelPrincipal("pilot", "gateway.observe", "gateway.intent");
        Assert.Throws<ArgumentException>(() => builder.AddPrincipal("pilot"));
        Assert.Throws<ArgumentException>(() => builder.AddModelPrincipal("pilot", "side.observe", "side.publish"));
        Assert.Throws<InvalidOperationException>(() => builder.AddModelPrincipal("gateway", "gateway.observe", "gateway.intent")
            .AddPlugin(new PolicyGateway()).Build());
    }

    /// <summary>生成查询和手写事务可以组合，但手写路径只允许公开且显式可消费的模型入口。</summary>
    /// <param name="consumable">缺省、显式假或显式真。</param>
    /// <param name="exported">是否准许模型访问此命令。</param>
    /// <param name="expected">预期静态错误片段，空表示应可实际提交。</param>
    /// <returns>等待合法配置的手写命令执行。</returns>
    [Theory]
    [InlineData(null, true, "缺少显式")]
    [InlineData(false, true, "Consumable = true")]
    [InlineData(true, false, "非法操作")]
    [InlineData(true, true, null)]
    public async Task ManualRegistrations_ShareStrictPolicy(bool? consumable, bool exported, string? expected)
    {
        var builder = AvlsApplication.CreateBuilder().UseManualClock()
            .AddModelPrincipal("pilot", "manual.observe", "manual.submit").AddPlugin(new ManualPolicy(consumable, exported));
        if (expected is not null)
        {
            var error = Assert.Throws<InvalidOperationException>(() => builder.Build());
            Assert.Contains("manual.submit", error.Message);
            Assert.Contains(expected, error.Message);
            return;
        }
        await using var app = builder.Build();
        await app.StartAsync();
        Assert.Equal(CallStatus.Committed, (await app.Client("pilot").ExecuteAsync(new("manual.submit"))).Status);
    }

    /// <summary>必达失败、协议错误或不变量破坏都保留接纳根，故障不允许被可消费策略吞下。</summary>
    /// <param name="operation">用于破坏规则的命令。</param>
    /// <returns>等待故障传播并核对最后一个已发布的快照。</returns>
    [Theory]
    [InlineData("required")]
    [InlineData("illegal")]
    [InlineData("corrupt")]
    public async Task MandatoryOrPoisonedWork_FaultsAndRollsBackRoot(string operation)
    {
        await using var app = Strict().Build();
        await app.StartAsync();
        var failed = await app.Client("events").ExecuteAsync(new("gateway." + operation), new JsonArguments("{}"));
        Assert.Equal(CallStatus.Faulted, failed.Status);
        Assert.False(failed.HasResult);
        Assert.Equal(1, app.Revision);
        Assert.Equal(1, app.PendingWorkCount);
        var snapshot = app.Client("pilot").Query(new("gateway.observe"));
        Assert.Equal(CallStatus.Succeeded, snapshot.Status);
        Assert.Equal(0, snapshot.Result.GetInt32());
        Assert.Equal(CallStatus.Faulted, (await app.AdvanceToAsync(TimeSpan.FromTicks(1))).Status);
        Assert.Equal(1, app.Revision);
    }
}
