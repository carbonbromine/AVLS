// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：用同形异型参数和结果验证当前 Framework 的装配边界，覆盖 T01 的版本差异。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.Life.Activity.Tests;

/// <summary>只向 Activity 授权，提供者不会把自己的结果类型公开给编排方。</summary>
[Plugin("wire")]
internal sealed partial class Wire : IAvlsPlugin
{
    private sealed record PrivateResult(string Code, long Serial);

    /// <summary>只有声明的消费者可以调用该命令。</summary>
    /// <param name="builder">当前实例的提供端授权表。</param>
    public void Configure(PluginBuilder builder) => builder.Grant("run", "lc.activity", Access.Invoke);

    [Transaction("run", Description = "回送尝试键"), Export]
    private PrivateResult Run(PluginTransactionContext ctx, [Description("测试序号")] long number) => new("Ok", number);
}

/// <summary>验证命令依赖的结构绑定，以及装配期对真实数值宽度的核对。</summary>
public sealed class BindingTests
{
    private sealed record Input(long Number);
    private sealed record Mirror(long Serial, string Code);
    private sealed record Narrow(int Serial, string Code);
    private static ActionBinding Bind<T>() => ActionBinding.For<Input, T>(new("echo", "wire.run",
        [new("echo", 0, 0)], [new("Ok", Effect.Done)], KeyField: "number", StatusPath: "code"));

    /// <summary>同构结果的字段顺序和 CLR 类型均不同，真实命令仍能执行，状态保持类型隔离。</summary>
    /// <returns>等待独立业务事务和结果读取完成。</returns>
    [Fact]
    public async Task T01_StructuralInputAndPrivateResult()
    {
        await using var world = await World.Start([World.Allow("D", new Choice("echo"))],
            [Bind<Mirror>()], [new Wire()]);
        Assert.True((await world.Submit(World.Create(1, "D", World.Step("echo")))).Accepted);
        await world.At();
        Assert.True(world.Status(1) is { Phase: Phase.Closed, ResultCode: "Ok", OperationKey: 1 });
    }

    /// <summary>仅将结果序号缩窄为 int 时，装配必须指出具体结果字段。</summary>
    [Fact]
    public void T01_ResultWidthMismatchFailsAssembly()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            World.Builder([], [Bind<Narrow>()], [new Wire()]).Build());
        Assert.Contains("结果.properties.serial", error.Message);
    }
}
