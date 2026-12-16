// ============================================================================
// 模块分层：Test - Framework（Avls.Framework.Tests）
// 文件职责：验证跨插件结构契约、动态 JSON、结果生命周期与必要调用失败回滚。
// ============================================================================

using System.ComponentModel;
using System.Text.Json;

namespace Avls.Framework.Tests;

[Plugin("tickets", Version = "2")]
internal sealed partial class TicketProvider : IAvlsPlugin
{
    private sealed record PrivateReceipt(int Number, string[] Notes);
    private static readonly StateRef<int> Count = StateRef.Define("count", 0);

    /// <summary>仅允许代理调用出票和查询，不授权外部直接调用。</summary>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("issue", "desk", Access.Invoke);
        builder.Grant("current", "desk", Access.Query);
    }

    [Transaction("issue", Description = "登记号码"), Export]
    private PrivateReceipt Issue(PluginTransactionContext ctx, [Description("号码")] int number)
    {
        ctx.States.Set(Count, number);
        return new(number, ["ok"]);
    }

    [Query("current", Description = "读取号码"), Export]
    private PrivateReceipt Current(PluginQueryContext ctx) => new(ctx.States.Get(Count), ["ok"]);
}

[Plugin("desk")]
internal sealed partial class TicketDesk : IAvlsPlugin
{
    private sealed record Input(int Number);
    private sealed record LocalReceipt(string[] Notes, int Number);

    /// <summary>本地结构的类型和字段顺序均不同于提供方。</summary>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireCommand<Input, LocalReceipt>("tickets.issue", version: "2");
        builder.RequireQuery<LocalReceipt>("tickets.current", "2");
        builder.RequireCommand("tickets.issue", version: "2");
        builder.RequireQuery("tickets.current", "2");
        builder.Grant("run", "operator", Access.Execute);
        builder.Grant("view", "operator", Access.Query);
    }

    [Query("view", Description = "读取本地映射"), Export]
    private LocalReceipt View(PluginQueryContext ctx) =>
        ctx.Query(new("tickets.current", "2")).Result.ReadAs<LocalReceipt>();

    [Transaction("run", Description = "验证同根调用", Modes = Access.Execute, Consumable = true), Export]
    private int Run(PluginTransactionContext ctx, [Description("是否允许前置失败")] bool optional)
    {
        var op = ctx.Discover(Access.Invoke).Single(x => x.Name == "tickets.issue");
        var target = new CapabilityRef(op.Name, op.Version);
        using var args = JsonDocument.Parse("""{"number":42}""");
        var receipt = ctx.Invoke(target, args.RootElement);
        var invalid = ctx.Invoke(target, new JsonArguments("""{"number":1,"number":2}"""),
            optional ? FailureMode.Optional : FailureMode.Required);
        Assert.Equal(CallStatus.InvalidInput, invalid.Status);
        Assert.False(invalid.HasResult);
        return receipt.Result.GetProperty("number").GetInt32();
    }
}

/// <summary>验证一次调用入口跨越私有类型边界。</summary>
public sealed class ContractDispatchTests
{
    /// <summary>公开前置失败默认为必要调用，选择可选策略后允许保留先前写入。</summary>
    [Theory]
    [InlineData(false, CallStatus.Rejected, 0)]
    [InlineData(true, CallStatus.Committed, 42)]
    public async Task IndependentContractsAndAtomicity(bool optional, CallStatus expected, int count)
    {
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("operator")
            .AddPlugin<TicketDesk>().AddPlugin<TicketProvider>().Build();
        await app.StartAsync();
        var client = app.Client("operator");
        var before = client.Query(new("desk.view"));
        var result = await client.ExecuteAsync(new("desk.run"), new { optional });
        Assert.Equal(expected, result.Status);
        Assert.Equal(optional, result.HasResult);
        Assert.Equal(0, before.Result.GetProperty("number").GetInt32());
        Assert.Equal(count, client.Query(new("desk.view")).Result.GetProperty("number").GetInt32());
        Assert.Equal(CallStatus.Unauthorized, client.Query(new("tickets.current", "2")).Status);
    }
}
