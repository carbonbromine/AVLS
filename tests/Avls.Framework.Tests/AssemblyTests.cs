// ============================================================================
// 模块分层：Test - AssemblyTests
// 文件职责：验证生成的多参数契约、真实身份、按需读权、拒绝后回滚与多运行实例隔离。
// ============================================================================

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace Avls.Framework.Tests;


/// <summary>故意含可变容器的只读值。</summary>
/// <param name="Values">按值隔离的列表。</param>
public readonly record struct Basket([property: Description("采样序列")] List<int> Values);

/// <summary>静态能力符号的输入对象。</summary>
/// <param name="Item">本次读数。</param>
public sealed record AddReading(int Item);

[Plugin("provider")]
internal sealed partial class Provider : IAvlsPlugin
{
    private static readonly StateRef<int> Hidden = StateRef.Define("secret", 99);
    private static readonly StateRef<int> Visible = StateRef.Define("shared", 3);
    private readonly StateRef<Basket> _basket;

    internal Provider(Basket initial) => _basket = StateRef.Define("basket", initial);

    /// <summary>只向消费者授予一项共享状态和嵌套权限。</summary>
    /// <param name="b">提供方清单。</param>
    public void Configure(PluginBuilder b)
    {
        b.Require("consumer");
        b.GrantRead(Visible, "consumer");
        b.Grant("add", "consumer", Access.Invoke);
        b.Grant("add", "writer", Access.Execute | Access.Schedule);
        b.Grant("read", "writer", Access.Query);
        b.Grant("bad", "writer", Access.Execute);
        b.Grant("invalid_arguments", "writer", Access.Execute);
        b.Grant("invalid_write", "writer", Access.Execute);
    }

    [Transaction("add", Modes = Access.Execute | Access.Schedule | Access.Invoke, Description = "记录读数"), Export]
    private int Add(PluginTransactionContext ctx, [Description("新读数"), Range(0, 100)] int item)
    {
        var data = ctx.States.Get(_basket);
        data.Values.Add(item);
        ctx.States.Set(_basket, data);
        data.Values.Clear();
        return ctx.States.Get(_basket).Values.Count;
    }

    [Query("read", Description = "获得记录"), Export]
    private Basket Read(PluginQueryContext ctx) => ctx.States.Get(_basket);

    [Transaction("bad", Modes = Access.Execute, Description = "返回违反数值协议的结果"), Export]
    private double Bad(PluginTransactionContext ctx)
    {
        ctx.Invoke(new("add"), new { item = 4 });
        ctx.Schedule("add", ctx.Now, new { item = 5 });
        return double.NaN;
    }

    [Transaction("invalid_arguments", Modes = Access.Execute, Description = "捕获匿名参数序列化异常"), Export]
    private void InvalidArgs(PluginTransactionContext ctx)
    {
        ctx.States.Set(Visible, 4);
        try { ctx.Invoke(new("add"), new { item = double.PositiveInfinity }, failure: FailureMode.Optional); }
        catch (Exception) { /* 验证即使吞掉异常也不发布此前的写入。 */ }
    }

    [Transaction("invalid_write", Modes = Access.Execute, Description = "捕获非法写入"), Export]
    private void InvalidWrite(PluginTransactionContext ctx)
    {
        ctx.States.Set(Visible, 4);
        try { ctx.States.Set(_basket, new Basket(Enumerable.Range(0, 129).ToList())); }
        catch (InvalidOperationException) { }
    }
}

[Plugin("consumer")]
internal sealed partial class Consumer(string version = "1.0", bool invalid = false) : IAvlsPlugin
{
    internal PluginTransactionContext? Escaped { get; private set; }

    /// <summary>依赖双向声明，不允许借此获得私有状态。</summary>
    /// <param name="b">当前消费者清单。</param>
    public void Configure(PluginBuilder b)
    {
        b.Require("provider", version);
        b.Optional("absent");
        b.Grant("inspect", "writer", Access.Query);
        b.Grant("invoke", "writer", invalid ? Access.Schedule : Access.Execute);
    }

    [Query("inspect", Description = "读取共享值"), Export]
    private int Inspect(PluginQueryContext ctx)
    {
        Assert.Equal("provider.shared", Assert.Single(ctx.States.Discover()).Name);
        return ctx.States.Get<int>("provider.shared");
    }

    [Transaction("invoke", Modes = Access.Execute, Consumable = true, Description = "跨插件写入"), Export]
    private int Run(PluginTransactionContext ctx, [Description("是否回滚")] bool rollback)
    {
        Escaped = ctx;
        Assert.Equal("writer", ctx.Origin);
        Assert.Equal(CallStatus.NotAvailable, ctx.Invoke(new("absent.unknown"), failure: FailureMode.Optional).Status);
        var count = ctx.Invoke(new CapabilityRef("provider.add"), new AddReading(6)).Result.GetInt32();
        if (rollback) ctx.Reject("ROLLBACK", "事务主动撤回。");
        return count;
    }
}

/// <summary>F01–F04、V03 和 C01–C06 的完整生成与宿主路径。</summary>
public sealed class AssemblyTests
{
    private static AvlsApplicationBuilder Base() => AvlsApplication.CreateBuilder().UseManualClock()
        .AddPrincipal("writer").AddPrincipal("reader");

    private static AvlsApplication Create(Basket value, Consumer consumer) =>
        Base().AddPlugin(consumer).AddPlugin(new Provider(value)).Build();

    /// <summary>覆盖缺依赖、重复安装、版本冲突、无效授权和冻结后装配。</summary>
    [Fact]
    public async Task InvalidDeclarationsCannotEscapeBuild()
    {
        Assert.Throws<InvalidOperationException>(() => Base().AddPlugin(new Consumer()).Build());
        Assert.Throws<InvalidOperationException>(() => Base().AddPlugin(new Consumer()).AddPlugin(new Consumer()).Build());
        Assert.Throws<InvalidOperationException>(() => Create(new([]), new("2.0")));
        Assert.Throws<InvalidOperationException>(() => Create(new([]), new(invalid: true)));
        var builder = Base().AddPlugin(new Provider(new([]))).AddPlugin(new Consumer());
        await using var app = builder.Build();
        Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Throws<InvalidOperationException>(() => builder.AddPrincipal("late"));
    }

    /// <summary>两个目录独立。注册、读取、显式写入和嵌套回滚都无法泄漏对象引用。</summary>
    [Fact]
    public async Task SharedSymbolsAndListsDoNotShareAuthority()
    {
        Basket source = new([1]);
        var plugin = new Consumer();
        await using var app = Create(source, plugin);
        await using var other = Create(source, new());
        source.Values.Clear();
        await Task.WhenAll(app.StartAsync(), other.StartAsync());
        var writer = app.Client("writer");
        var denied = app.Client("reader");
        Assert.Empty(denied.Discover());
        Assert.Throws<UnauthorizedAccessException>(() => app.Client("provider"));
        Assert.Equal(denied.Query(new("unknown")).Status, denied.Query(new("provider.read")).Status);
        Assert.Equal((await denied.ExecuteAsync(new("unknown"), new JsonArguments("{}"))).Status,
            (await denied.ExecuteAsync(new("provider.add"), new JsonArguments("{\"item\":3}"))).Status);
        Assert.Equal(3, writer.Query(new("consumer.inspect")).Result.GetInt32());
        Assert.Equal(CallStatus.Rejected, (await writer.ExecuteAsync(new("consumer.invoke"), new { rollback = true })).Status);
        Assert.Equal([1], writer.Query(new("provider.read")).Result.ReadAs<Basket>().Values);
        Assert.Equal(2, (await writer.ExecuteAsync(new("consumer.invoke"), new { rollback = false })).Result.GetInt32());
        var detached = writer.Query(new("provider.read")).Result.ReadAs<Basket>();
        detached.Values.Add(999);
        Assert.Equal([1, 6], writer.Query(new("provider.read")).Result.ReadAs<Basket>().Values);
        Assert.Throws<InvalidOperationException>(() => plugin.Escaped!.States.Discover());
        var symbol = new CapabilityRef("provider.add");
        Assert.Equal(3, (await writer.ExecuteAsync(symbol, new AddReading(8))).Result.GetInt32());
        Assert.Equal(CallStatus.Rejected, (await writer.ExecuteAsync(symbol with { Version = "2" }, new AddReading(9))).Status);
        Assert.Equal(CallStatus.Accepted, (await writer.ScheduleAsync("provider.add", TimeSpan.FromSeconds(1), new { item = 10 })).Status);
        await app.AdvanceToAsync(TimeSpan.FromSeconds(2));
        Assert.Equal([1, 6, 8, 10], writer.Query(new("provider.read")).Result.ReadAs<Basket>().Values);
        Assert.Equal([1], other.Client("writer").Query(new("provider.read")).Result.ReadAs<Basket>().Values);
        Assert.Equal(TimeSpan.Zero, other.Now);
        Assert.Equal(0, other.Revision);
    }

    /// <summary>结构错误不得签发工作号，公开说明与实际校验共享范围和嵌套描述。</summary>
    [Fact]
    public async Task InvalidJsonNeverReachesHandler()
    {
        await using var app = Create(new([]), new());
        await app.StartAsync();
        var client = app.Client("writer");
        var contract = Assert.Single(client.Discover(Access.Execute), c => c.Name == "provider.add");
        using var document = System.Text.Json.JsonDocument.Parse(contract.InputSchema);
        var item = document.RootElement.GetProperty("properties").GetProperty("item");
        Assert.Equal("新读数", item.GetProperty("description").GetString());
        Assert.Equal(100, item.GetProperty("maximum").GetInt32());
        var invalid = new[] { "{", "{}", "null", "{\"Item\":2}", "{\"item\":null}", "{\"item\":1,\"item\":2}",
            "{\"item\":1,\"extra\":false}", "{\"item\":2147483648}", "{\"item\":-1}", "{\"item\":1e400}",
            "{\"item\":1,\"$type\":\"System.String\"}", new string('[', 20) + new string(']', 20), new string(' ', 65537) };
        foreach (var json in invalid)
        {
            var receipt = await client.ExecuteAsync(new(contract.Name), new JsonArguments(json));
            Assert.True(receipt.Status is CallStatus.InvalidInput or CallStatus.Rejected);
            Assert.False(receipt.HasResult);
            Assert.Null(receipt.WorkId);
        }
        Assert.Equal(0, app.Revision);
        Assert.Equal(1, (await client.ExecuteAsync(new(contract.Name), new JsonArguments("{\"item\":0}"))).Result.GetInt32());
    }

    /// <summary>捕获非法状态写入或返回非法结果时，嵌套修改和衍生工作均不得发布。</summary>
    /// <param name="operation">攻击路径。</param>
    [Theory]
    [InlineData("bad")]
    [InlineData("invalid_write")]
    [InlineData("invalid_arguments")]
    public async Task ProtocolErrorsPoisonBeforeCommit(string operation)
    {
        await using var app = Create(new([1]), new());
        await app.StartAsync();
        var client = app.Client("writer");
        var failed = await client.ExecuteAsync(new("provider." + operation), new JsonArguments("{}"));
        Assert.Equal(CallStatus.Faulted, failed.Status);
        Assert.False(failed.HasResult);
        Assert.Equal(1, app.Revision);
        Assert.Equal(1, app.PendingWorkCount);
        Assert.Equal([1], client.Query(new("provider.read")).Result.ReadAs<Basket>().Values);
        Assert.Equal(3, client.Query(new("consumer.inspect")).Result.GetInt32());
    }
}
