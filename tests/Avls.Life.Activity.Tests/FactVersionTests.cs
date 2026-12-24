// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：用独立事实发布者测试 A03 的版本下限、信号匹配、预约撤销和请求重放。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using static Avls.Life.Activity.Tests.World;

namespace Avls.Life.Activity.Tests;

/// <summary>测试发布者分别控制证据与提示，允许构造早到、迟到和错误提示。</summary>
[Plugin("facts")]
internal sealed partial class PublishedFacts : IAvlsPlugin
{
    private readonly StateRef<Evidence> _evidence = StateRef.Define<Evidence>("evidence", new([], []));

    /// <summary>只给 Activity 证据读权。</summary>
    /// <param name="builder">测试装配声明。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.GrantRead(_evidence, "lc.activity");
        builder.Grant("publish", "tester", Access.Execute);
    }

    [Transaction("publish", Modes = Access.Execute, Description = "写真实事实再发独立版本通知"), Export]
    private void Publish(PluginTransactionContext ctx, [Description("对象")] string subject,
        [Description("实际版本")] long actual, [Description("通知版本")] long sent)
    {
        var facts = ctx.States.Get(_evidence).Facts;
        ctx.States.Set(_evidence, new([.. facts.Where(f => f.Subject != subject), new("ReplySeen", subject, actual)], []));
        ctx.Invoke(new("lc.activity.signal"), new { fact = "ReplySeen", subject, version = sent });
    }
}

/// <summary>旧提交按存在性判断，新入口显式约束已知事实的版本。</summary>
public sealed class FactVersionTests
{
    private static Task<World> Setup() => Start([Allow("plan", new Choice("register", "S19", 500))],
        [Hospital.Action], [new Hospital(false), new PublishedFacts(), new Notice()],
        [new("facts", ["ReplySeen"]), new("notice", ["ReplySeen"])]);
    private static SubmitRequest Request(long no, string subject = "R17") => Create(no, "plan",
        Step("register", """{"slotId":"S19"}""", $"step{no}")) with
        { Stop = new(StopKind.WaitFact, "facts", "ReplySeen", subject, Nine.Ticks + TimeSpan.TicksPerMinute) };
    private static Task Publish(World w, long actual, long? sent = null, string subject = "R17") =>
        w.Run("facts.publish", new { subject, actual, sent = sent ?? actual });

    /// <summary>F01–F04 只接受相符的源、对象与证据，重放区分路由、下限并规范化静态对象。</summary>
    /// <returns>对比早到、迟到、跳版与错误提示的不同效果。</returns>
    [Fact]
    public async Task VersionsAndReplay()
    {
        await using var w = await Setup();
        await Publish(w, 1);
        Assert.True((await w.Submit(Request(1))).Accepted);
        var next = Request(2);
        var accepted = await w.Since(next, 2);
        Assert.True(accepted.Accepted);
        await w.At();
        Assert.Equal("NeedDM", w.Status(1).Reason);
        Assert.Equal(accepted, await w.Since(next with
            { Steps = [next.Steps[0] with { ArgsJson = """{ "slotId" : "S19" }""" }] }, 2));
        Assert.Equal("Conflict", (await w.Since(next, 1)).Code);
        Assert.Equal("Conflict", (await w.Submit(next)).Code);
        Assert.Equal("Conflict", (await w.Since(Request(1), 1)).Code);
        await w.Run("notice.imitate");
        await Publish(w, 2, subject: "other");
        await Publish(w, 1, 2);
        await Publish(w, 3, 2);
        Assert.Equal("WaitFact", w.Status(2).Reason);
        await Publish(w, 3);
        await Publish(w, 3);
        Assert.Equal("NeedDM", w.Status(2).Reason);
        Assert.True((await w.Since(Request(3), 2)).Accepted);
        await w.At();
        Assert.Equal("NeedDM", w.Status(3).Reason);
        Assert.Equal(3, w.Read<int>("auth.count"));
    }

    /// <summary>F05 预接下一段时两个门槛必须独立，当前提醒不属于未来步骤。</summary>
    /// <param name="early">第二个条件是否早到。</param>
    /// <returns>核对逐次发布后的游标、真实执行次数与提醒。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IndependentGates(bool early)
    {
        await using var w = await Setup();
        Assert.True((await w.Since(Request(1, "A"), 2)).Accepted);
        await w.At();
        var append = Request(2, "B") with { ActivityId = 1, ExpectedRevision = w.Status(1).Revision, Change = Change.Append };
        Assert.True((await w.Since(append, 4)).Accepted);
        if (early) await Publish(w, 4, subject: "B");
        await Publish(w, 1, subject: "A");
        await w.At(1);
        Assert.True(w.Status(1) is { Cursor: 1, Reason: "WaitFact", Reminded: true });
        await Publish(w, 2, subject: "A");
        await Publish(w, 2, subject: "A");
        await w.At(1);
        Assert.Equal(2, w.Status(1).Cursor);
        if (!early)
        {
            await Publish(w, 3, subject: "B");
            Assert.Equal("WaitFact", w.Status(1).Reason);
            await Publish(w, 4, subject: "B");
        }
        Assert.True(w.Status(1) is { Reason: "NeedDM", Scheduling: "None", Reminded: false });
        Assert.Equal(2, w.Read<long[]>("hospital.orders").Length);
    }

    /// <summary>F06、F08 新入口拒收必须先于撤约，撤回或替换后旧版事实也不得复活活动。</summary>
    /// <param name="withdraw">撤回原等待，否则改为等待另一对象。</param>
    /// <returns>覆盖最大正版本、非法条件与旧提醒。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectBeforeCancel(bool withdraw)
    {
        await using var w = await Setup();
        Assert.True((await w.Since(Request(1), long.MaxValue)).Accepted);
        await w.At();
        var before = w.Status(1);
        var edit = Request(2, "B") with { Change = Change.ReplacePending, ActivityId = 1, ExpectedRevision = before.Revision };
        foreach (var min in new long[] { 0, -1 })
            Assert.Equal("InvalidStop", (await w.Since(edit, min)).Code);
        Assert.Equal("InvalidStop", (await w.Since(edit with { Stop = new(StopKind.NeedDM) }, 2)).Code);
        Assert.Equal("InvalidStop", (await w.Since(edit with { Stop = edit.Stop with { Source = "secret" } }, 2)).Code);
        Assert.Equal(before, w.Status(1));
        Assert.Equal(1, w.Read<int>("auth.count"));
        if (withdraw) Assert.True((await w.Command(2, 1, Control.Withdraw)).Accepted);
        else Assert.True((await w.Since(edit, 4)).Accepted);
        await Publish(w, long.MaxValue);
        await w.At(2);
        Assert.Equal(withdraw ? "Withdrawn" : "WaitFact", w.Status(1).Reason);
        Assert.Equal(withdraw ? 1 : 2, w.Read<int>("auth.count"));
    }
}
