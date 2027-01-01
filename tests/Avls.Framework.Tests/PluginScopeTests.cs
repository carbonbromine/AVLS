// ============================================================================
// 模块分层：Tests - Avls.Framework.Tests
// 文件职责：复用原有插件，核对多实例的真实身份、模型白名单、工作归属、回滚及全局能力。
// ============================================================================

using System.ComponentModel;

namespace Avls.Framework.Tests;

[Plugin("gate")]
internal sealed partial class CommonGate : IAvlsPlugin
{
    private readonly StateRef<string> _last = StateRef.Define("last", "");

    /// <summary>仅授权两个指定插件。</summary>
    public void Configure(PluginBuilder b)
    {
        b.Grant("visit", "east.room", Access.Invoke);
        b.Grant("visit", "west.room", Access.Invoke);
        b.Grant("record", "guard", Access.Query);
    }

    [Transaction("visit", Description = "登记真实的直接调用方"), Export]
    private void Visit(PluginTransactionContext ctx) =>
        ctx.States.Set(_last, $"{ctx.Caller}/{ctx.Origin}");

    [Query("record", Description = "核对调用者"), Export]
    private string Record(PluginQueryContext ctx) => ctx.States.Get(_last);
}

[Plugin("room")]
internal sealed partial class Room : IAvlsPlugin
{
    /// <summary>声明显式跨组边界。</summary>
    public void Configure(PluginBuilder b)
    {
        b.RequireCommand<VoidResult>("gate.visit");
        b.Grant("enter", "guest", Access.Execute);
    }

    [Transaction("enter", Modes = Access.Execute, Consumable = true, Description = "进入公共场地"), Export]
    private void Enter(PluginTransactionContext ctx, [Description("撤销草稿")] bool undo)
    {
        Assert.Equal("room", ctx.Owner);
        Assert.Equal("guest", ctx.Caller);
        Assert.Equal("guest", ctx.Origin);
        Assert.Contains(ctx.Discover(), x => x.Name == "gate.visit");
        ctx.Invoke(new("gate.visit"));
        if (undo) ctx.Reject("UNDO", "撤销进入");
    }
}

/// <summary>在单一应用内验证名字绑定不增加任何权限。</summary>
public class PluginScopeTests
{
    /// <summary>组内的状态、可选依赖、查询与排期都指向自己的真实实例。</summary>
    [Fact]
    public async Task IsolatedOwnersAndWork()
    {
        var builder = AvlsApplication.CreateBuilder().UseManualClock();
        foreach (var name in new[] { "b", "a" })
        {
            var scope = new PluginScope(name);
            builder.AddPrincipal(scope, "writer").AddPlugin(scope, new Consumer())
                .AddPlugin(scope, new Provider(new([1])));
        }
        await using var app = builder.Build();
        await app.StartAsync();
        var a = app.Client("a.writer");
        var b = app.Client("b.writer");
        Assert.Equal(3, a.Query(new("consumer.inspect")).Result.GetInt32());
        Assert.Equal(2, (await b.ExecuteAsync(new("consumer.invoke"), new { rollback = false })).Result.GetInt32());
        Assert.Equal(CallStatus.Rejected, (await a.ExecuteAsync(new("consumer.invoke"), new { rollback = true })).Status);
        var later = await a.ScheduleAsync("provider.add", TimeSpan.FromMinutes(2), new AddReading(7));
        Assert.Equal(WorkState.Pending, a.Inspect(later.Work!));
        Assert.Equal(WorkState.Unauthorized, b.Inspect(later.Work!));
        Assert.Equal(CallStatus.Unauthorized, (await b.CancelAsync(later.Work!)).Status);
        await app.AdvanceToAsync(TimeSpan.FromMinutes(3));
        Assert.Equal([1, 7], a.Query(new("provider.read")).Result.ReadAs<Basket>().Values);
        Assert.Equal([1, 6], b.Query(new("provider.read")).Result.ReadAs<Basket>().Values);
    }

    /// <summary>全局所有者区分两方。任一上层根拒绝都不发布这一次访问。</summary>
    [Fact]
    public async Task GlobalOwnerSeesRealNames()
    {
        var builder = AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("guard").AddPlugin<CommonGate>();
        foreach (var name in new[] { "west", "east" })
        {
            var scope = new PluginScope(name, "gate");
            builder.AddPrincipal(scope, "guest").AddPlugin(scope, new Room());
        }
        await using var app = builder.Build();
        await app.StartAsync();
        string Last() => app.Client("guard").Query(new("gate.record")).Result.GetString()!;
        var west = app.Client("west.guest");
        var east = app.Client("east.guest");
        Assert.Equal(CallStatus.Committed, (await west.ExecuteAsync(new("room.enter"), new { undo = false })).Status);
        Assert.Equal("west.room/west.guest", Last());
        Assert.Equal(CallStatus.Rejected, (await east.ExecuteAsync(new("room.enter"), new { undo = true })).Status);
        Assert.Equal("west.room/west.guest", Last());
        Assert.Equal(CallStatus.Committed, (await east.ExecuteAsync(new("room.enter"), new { undo = false })).Status);
        Assert.Equal("east.room/east.guest", Last());
    }

    private static AvlsApplicationBuilder Pair(string? invalid = null)
    {
        var builder = AvlsApplication.CreateBuilder().UseManualClock();
        foreach (var name in new[] { "a", "b" })
        {
            var scope = new PluginScope(name);
            builder.AddPrincipal(scope, "events").AddModelPrincipal(scope, "pilot", "gateway.observe", "gateway.intent")
                .AddPlugin(scope, new PolicyGateway(name == "b" ? invalid : null));
        }
        return builder;
    }

    /// <summary>同名模型各有两个入口，限定另一个名字也不能调用。全局排期不随组内转译改变身份。</summary>
    [Fact]
    public async Task ModelCannotUseAnotherIdentity()
    {
        await using var app = Pair().Build();
        await app.StartAsync();
        var a = app.Client("a.pilot");
        var b = app.Client("b.pilot");
        Assert.Equal(["gateway.intent", "gateway.observe"], a.Discover().Select(x => x.Name).Order());
        Assert.Equal(CallStatus.Unauthorized, a.Query(new("b.gateway.observe")).Status);
        Assert.Equal(CallStatus.Rejected, (await a.ExecuteAsync(new("b.gateway.intent"))).Status);
        Assert.Equal(CallStatus.Committed, (await b.ExecuteAsync(new("gateway.intent"))).Status);
        Assert.Equal(1, b.Query(new("gateway.observe")).Result.GetInt32());
        Assert.Equal(0, a.Query(new("gateway.observe")).Result.GetInt32());
        Assert.Equal(CallStatus.Rejected, (await a.ScheduleAsync("gateway.intent", TimeSpan.FromMinutes(2))).Status);
    }

    /// <summary>多授与漏授都在构建前失败。</summary>
    [Theory]
    [InlineData("read")]
    [InlineData("extra")]
    [InlineData("schedule")]
    [InlineData("no_observation")]
    [InlineData("no_input")]
    public void EveryModelIsChecked(string kind) =>
        Assert.Throws<InvalidOperationException>(() => Pair(kind).Build());

    /// <summary>外部显式前缀、重复组或隐式跨组导入都不能伪装成本组。</summary>
    [Fact]
    public void NoAmbiguousBindings()
    {
        Assert.Throws<ArgumentException>(() => new PluginScope("a.b"));
        Assert.Throws<ArgumentException>(() => new PluginScope("a", "x", "x"));
        Assert.Throws<ArgumentException>(() => new PluginScope("a", "x").Member("x.read"));
        Assert.Throws<InvalidOperationException>(() => Pair().AddPrincipal("a.impostor").Build());
        Assert.Throws<ArgumentException>(() => Pair().AddPrincipal(new PluginScope("a"), "guest"));
        Assert.Throws<InvalidOperationException>(() => Pair().AddPrincipal(new PluginScope("c", "a"), "guest").Build());
    }
}
