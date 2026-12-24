// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：验证 A02 的尝试归属、处理分类和控制者隔离，独立核对旧式调用。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using static Avls.Life.Activity.Tests.World;

namespace Avls.Life.Activity.Tests;

/// <summary>另一控制者只用自己的提交类型，不能取得同一角色其他控制者的历史。</summary>
[Plugin("peer")]
internal sealed partial class Peer : IAvlsPlugin
{
    /// <summary>旧版同构契约在新增能力后仍必须通过装配。</summary>
    /// <param name="builder">仅授予测试端两个受限代理入口。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireCommand<Envelope, Receipt>("lc.activity.submit");
        builder.Grant("read", "tester", Access.Query);
        builder.Grant("legacy", "tester", Access.Execute);
    }

    [Transaction("legacy", Modes = Access.Execute, Description = "旧版请求"), Export]
    private Receipt Legacy(PluginTransactionContext ctx, [Description("旧请求")] LocalSubmit request) =>
        ctx.Invoke(new("lc.activity.submit"), new { request }).Result.ReadAs<Receipt>();

    [Query("read", Description = "从另一控制者读取"), Export]
    private HandoffView Read(PluginQueryContext ctx, [Description("编号")] long id) => ctx.ActivityHandoff(id);
}

/// <summary>当前执行键和最后一次有证据的结果拥有各自的来源。</summary>
public sealed class OutcomeTests
{
    /// <summary>首步完成后次步资源不足，只有首步拥有回执。撤回也不制造新的业务结果。</summary>
    /// <returns>核对查询无副作用、身份隐藏及旧版客户端。</returns>
    [Fact]
    public async Task A02_ResultIsNotTheNewHead()
    {
        await using var w = await Start([Allow("plan", new Choice("quote", "hospital"), new Choice("code")),
            Allow("other", new Choice("quote", "hospital")) with { Controller = "peer" }],
            [Travel.QuoteAction, Work.Action()], [new Travel(), new Work(), new Peer()]);
        await w.Run("health.set", new { value = Full with { Points = 10 } });
        var ask = Step("quote", """{"destination":"hospital"}""", "price");
        Assert.True((await w.Submit(Create(1, "plan", ask, Step("code", id: "next")))).Accepted);
        await w.At(1);
        var handoff = w.Handoff(1);
        Assert.True(handoff is { CurrentStepId: "next", CurrentKey: 2, Next: "Wait" });
        Assert.Equal(new OutcomeView("price", "quote", 1, "Done", "Quoted", "Q8", Nine.Ticks), handoff.Last);
        Assert.Equal(handoff, w.Handoff(1));
        Assert.Equal(1, w.Read<int>("auth.count"));
        Assert.Equal(w.Handoff(99), w.Read<HandoffView>("peer.read", new { id = 1L }));
        Assert.True((await w.Command(2, 1, Control.Withdraw)).Accepted);
        Assert.Equal(handoff.Last, w.Handoff(1).Last);
        Assert.Null(w.Handoff(1).CurrentKey);
        Assert.True((await w.Execute<Receipt>("peer.legacy", new { request = Create(1, "other", ask) })).Accepted);
        await w.At(1);
        Assert.Equal("Hidden", w.Handoff(2).Next);
        Assert.Equal("Closed", w.Read<HandoffView>("peer.read", new { id = 2L }).Next);
    }

    /// <summary>会话从启动到结束保留同一尝试，授权撤回另由控制者复核。</summary>
    /// <returns>对照时间与未重复占用的授权。</returns>
    [Fact]
    public async Task A02_SessionAndAuthority()
    {
        await using var w = await Start([Allow("drink", new Choice("sip")), Allow("work", new Choice("code"))],
            [Drink.Action, Work.Action()], [new Drink(), new Work()]);
        await w.Submit(Create(1, "drink", Step("sip")) with { Stop = new(StopKind.NeedDM) });
        await w.At();
        var opened = w.Handoff(1);
        Assert.True(opened.Last is { Stage: "Running", ReceiptRef: "D1" });
        await w.At(0, 5);
        var ended = w.Handoff(1);
        Assert.True(ended is { Next: "PlanNext", Last.Stage: "Completed", Last.ReceiptRef: "D1" });
        Assert.Equal(opened.CurrentKey, ended.Last?.OperationKey);
        Assert.Equal(w.App.Now.Ticks, ended.Last?.AtTicks);
        await w.Submit(Create(2, "work", Step("code")));
        await w.At(0, 5);
        await w.Run("auth.revoke", new { id = "work" });
        Assert.Equal("ReviewAuthority", w.Handoff(2).Next);
        Assert.Equal(2, w.Read<int>("auth.count"));
    }

    /// <summary>报价金额是数字，不能拿它当字符串引用。业务成功后建门失败也不该要求人物作选择。</summary>
    /// <param name="gate">在等待对象或在下一步输入绑定中使用数字。</param>
    /// <returns>验证两种程序错误的归属均不串用车费与回执。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A02_InvalidBindingNeedsRepair(bool gate)
    {
        var quote = ActionBinding.For<Inquiry, Quote>(new("quote", "travel.quote", [new("ask", 0, 0)],
            [new("Quoted", Effect.Done)], TargetField: "destination", IdPath: "quoteId", Outputs: ["fareFen"]));
        await using var w = await Start([Allow("plan", new Choice("quote", "hospital"), new("ride", "hospital", 4000))],
            [quote, Travel.RideAction], [new Travel(), new PublishedFacts()], [new("facts", ["ReplySeen"])]);
        var ask = Step("quote", Clinic.Destination, "price");
        var ride = Step("ride", Clinic.Destination, "order", new Binding("price", "fareFen", "quoteId"));
        var request = gate ? Create(1, "plan", ask) with
            { Stop = new(StopKind.WaitFact, "facts", "ReplySeen", "$price.fareFen") } : Create(1, "plan", ask, ride);
        Assert.True((await w.Submit(request)).Accepted);
        await w.At();
        var result = w.Handoff(1);
        Assert.Equal("RepairOrRecheck", result.Next);
        Assert.Equal("NeedDecision", w.Status(1).Reason);
        Assert.Equal(1, w.Read<int>("auth.count"));
        if (gate)
        {
            Assert.Equal("InvalidSubject", w.Status(1).ResultCode);
            Assert.True(result.Last is { StepId: "price", Stage: "Done", Code: "Quoted", ReceiptRef: "Q8" });
        }
        else Assert.True(result.Last is { StepId: "order", Stage: "Technical", Code: "InvalidInput", ReceiptRef: null });
    }
}
