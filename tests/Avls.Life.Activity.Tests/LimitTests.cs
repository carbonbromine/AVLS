// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：核验 T02、T03、T05、T15、T17 和 T20 的实例隔离、有限状态和跨段负载边界。
// ============================================================================

using Avls.Framework;
using static Avls.Life.Activity.Tests.World;

namespace Avls.Life.Activity.Tests;

/// <summary>越权声明他人分配视图的反例，必须在装配时失败。</summary>
[Plugin("outsider")]
internal sealed partial class Outsider(bool feedback = false) : IAvlsPlugin
{
    /// <summary>故意声明未获授权的读取依赖。</summary>
    /// <param name="builder">只持有本消费者的声明权。</param>
    public void Configure(PluginBuilder builder)
    {
        if (feedback) builder.RequireState<FeedbackWindow>("lc.activity.feedback");
        else builder.RequireState<GrantView>("lc.activity.alloc_work");
    }
}

/// <summary>约束验证覆盖运行程序集、有限队列和终态槽复用。</summary>
public sealed class LimitTests
{
    private static Task<World> Setup() => Start([Allow("C", new Choice("register", "S19", 500))],
        [Hospital.Action], [new Hospital(false)]);
    private static StepSpec Visit(string id) => Step("register", """{"slotId":"S19"}""", id);

    /// <summary>已安装的工作投影也不允许第三方声明读取。</summary>
    [Fact]
    public void T02_ForeignProjectionFailsBuild()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            Builder([], [Work.Action()], [new Work(), new Outsider()]).Build());
        Assert.Contains("状态读授权", error.Message);
    }

    /// <summary>活动槽满时不驱逐任何进行中的活动，回收终态槽仍使用全新编号。</summary>
    /// <returns>等待有限槽占满、撤回和回收。</returns>
    [Fact]
    public async Task T03_CapacityAndSlotReuse()
    {
        await using var w = await Setup();
        for (int i = 1; i <= 16; i++)
            Assert.Equal(i, (await w.Submit(Create(i, "C", Visit("s")) with { Stop = new(StopKind.NeedDM) })).ActivityId);
        await w.At();
        Assert.Equal("Capacity", (await w.Submit(Create(17, "C", Visit("s")))).Code);
        Assert.True((await w.Command(17, 1, Control.Withdraw)).Accepted);
        Assert.Equal(17, (await w.Submit(Create(18, "C", Visit("s")))).ActivityId);
        await w.At();
        Assert.Equal("Hidden", w.Status(1).Reason);
        Assert.Equal("Completed", w.Status(17).Reason);
        Assert.Equal(17, w.Read<long[]>("hospital.orders").Distinct().Count());
    }

    /// <summary>限制步骤总数，授权单次使用。对象空白差异不会让同号重放变成二次操作。</summary>
    /// <returns>等待真实授权消费根。</returns>
    [Fact]
    public async Task T05_BoundsAndSingleUse()
    {
        await using var w = await Start([Allow("C", new Choice("register", "S19", 500)) with { Remaining = 1 }],
            [Hospital.Action], [new Hospital(false)]);
        var many = Enumerable.Range(0, 9).Select(i => Visit($"s{i}")).ToArray();
        Assert.Equal("Capacity", (await w.Submit(Create(1, "C", many))).Code);
        var first = await w.Submit(Create(1, "C", Visit("s")));
        Assert.Equal(first, await w.Submit(Create(1, "C", Visit("s") with { ArgsJson = """{ "slotId" : "S19" }""" })));
        await w.At();
        Assert.Equal("DecisionDenied", (await w.Submit(Create(2, "C", Visit("s")))).Code);
        Assert.Single(w.Read<long[]>("hospital.orders"));
    }

    /// <summary>替换饮水之后的步骤不丢进行中的会话。五秒到期后才执行新安排。</summary>
    /// <returns>等待旧会话收尾和新后继执行。</returns>
    [Fact]
    public async Task T15_ReplaceKeepsCurrentSession()
    {
        await using var w = await Start([Allow("start", new Choice("sip")),
            Allow("later", new Choice("register", "S19", 500))], [Drink.Action, Hospital.Action],
            [new Drink(), new Hospital(false)]);
        Assert.True((await w.Submit(Create(1, "start", Step("sip"), Step("sip", id: "discard")))).Accepted);
        await w.At(0, 2);
        var p = w.Status(1);
        Assert.True((await w.Submit(new(2, 1, p.Revision, Change.ReplacePending, "later",
            [Visit("next")], new(StopKind.Complete)))).Accepted);
        Assert.Equal(p.OperationKey, w.Status(1).OperationKey);
        Assert.Single(w.Read<Grant[]>("drink.grants"));
        Assert.Empty(w.Read<long[]>("hospital.orders"));
        await w.At(0, 5);
        Assert.True(w.Status(1) is { Phase: Phase.Closed, Cursor: 2 });
        Assert.True(w.Read<Water>("drink.stats") is { Cups: 1, Starts: 1 });
        Assert.Single(w.Read<long[]>("hospital.orders"));
    }

    /// <summary>第九步顺延一刻度。刚到期的工作仍会被正常执行，不能误判遗失。</summary>
    /// <returns>等待第一时刻与下一个逻辑刻度。</returns>
    [Fact]
    public async Task T17_JustDueIsNotLost()
    {
        await using var w = await Setup();
        var steps = Enumerable.Range(0, 8).Select(i => Visit($"s{i}")).ToArray();
        Assert.True((await w.Submit(Create(1, "C", steps) with { Stop = new(StopKind.NeedDM) })).Accepted);
        await w.At();
        Assert.True((await w.Submit(new(2, 1, w.Status(1).Revision, Change.Append, "C",
            [Visit("next")], new(StopKind.Complete)))).Accepted);
        await w.At();
        Assert.True(w.Status(1) is { Cursor: 8, Scheduling: "Armed" });
        Assert.Equal(CallStatus.Succeeded, (await w.App.AdvanceToAsync(Nine + TimeSpan.FromTicks(1))).Status);
        Assert.True(w.Status(1) is { Cursor: 9, Reason: "Completed" });
        Assert.Equal(9, w.Read<long[]>("hospital.orders").Length);
    }

    /// <summary>三段完成后，第二十五步必须原子拒收，不能回收旧步骤或改变最后回执。</summary>
    /// <returns>核对接续上限与真实挂号次数。</returns>
    [Fact]
    public async Task T15_KeepBoundedHistory()
    {
        await using var w = await Setup();
        for (int i = 0; i < 3; i++)
        {
            var steps = Enumerable.Range(i * 8 + 1, 8).Select(n => Visit($"s{n}")).ToArray();
            Assert.True((await w.Submit(new(i + 1, i == 0 ? null : 1, i == 0 ? 0 : w.Status(1).Revision,
                i == 0 ? Change.Create : Change.Append, "C", steps, new(StopKind.NeedDM)))).Accepted);
            await w.At(i + 1);
        }
        var before = w.Handoff(1);
        Assert.Equal("s24", before.Last!.StepId);
        Assert.Equal("Capacity", (await w.Submit(new(4, 1, before.Revision, Change.Append, "C",
            [Visit("s25")], new(StopKind.Complete)))).Code);
        Assert.Equal(before, w.Handoff(1));
        Assert.Equal(24, w.Read<long[]>("hospital.orders").Distinct().Count());
        Assert.Equal(24, w.Read<int>("auth.count"));
    }

    /// <summary>编译后的产品运行引用中只有 Framework 属于 AVLS，生成器也不得成为运行依赖。</summary>
    [Fact]
    public void T20_AssemblyIsolation()
    {
        var references = typeof(ActivityPlugin).Assembly.GetReferencedAssemblies()
            .Select(x => x.Name).Where(n => n?.StartsWith("Avls.", StringComparison.Ordinal) == true);
        Assert.Equal(["Avls.Framework"], references);
    }
}
