// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：通过真实命令测试 T01–T05 的装配、身份、去重、业务拒绝和受保护输入。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using static Avls.Life.Activity.Tests.World;

namespace Avls.Life.Activity.Tests;

/// <summary>医院输入和输出均属业务插件，金额仅用分。</summary>
internal sealed record Registration(string SlotId, long MaxFeeFen, long OperationKey);
internal sealed record Registered(string Status, string? RegistrationId, long FeeFen);

/// <summary>测试医院持有自己的号源和收费账，只将受限结果交给编排方。</summary>
[Plugin("hospital")]
internal sealed partial class Hospital(bool full = true, bool grant = true) : IAvlsPlugin
{
    private readonly StateRef<long[]> _orders = StateRef.Define<long[]>("orders", []);
    internal static ActionBinding Action => ActionBinding.For<Registration, Registered>(new("register",
        "hospital.register", [new("mobile", 5, 5, Hands.Either, Awake: true)],
        [new("Full", Effect.Choose), new("PriceChanged", Effect.Choose), new("Booked", Effect.Done)],
        TargetField: "slotId", FeeField: "maxFeeFen", IdPath: "registrationId"));

    /// <summary>缺权分支只用于装配失败反例。</summary>
    /// <param name="builder">医院自己的授权声明。</param>
    public void Configure(PluginBuilder builder)
    {
        if (grant) builder.Grant("register", "lc.activity", Access.Invoke);
        builder.Grant("orders", "tester", Access.Query);
    }

    [Transaction("register", Description = "按真实号源收费挂号"), Export]
    private Registered Register(PluginTransactionContext ctx, [Description("号源")] string slotId,
        [Description("费用上限")] long maxFeeFen, [Description("防重键")] long operationKey)
    {
        var orders = ctx.States.Get(_orders);
        if (full || slotId != "S19") return new("Full", null, 0);
        if (maxFeeFen < 500) return new("PriceChanged", null, 0);
        if (!orders.Contains(operationKey)) ctx.States.Set(_orders, [.. orders, operationKey]);
        return new("Booked", $"B{operationKey}", 500);
    }

    [Query("orders", Description = "核对成功订单"), Export]
    private long[] Orders(PluginQueryContext ctx) => ctx.States.Get(_orders);
}

/// <summary>已获事实提示权限的插件不能借此提交、探知隐藏记录或读取工作分配。</summary>
[Plugin("notice")]
internal sealed partial class Notice : IAvlsPlugin
{
    private readonly StateRef<Evidence> _evidence = StateRef.Define<Evidence>("evidence", new([], []));

    /// <summary>只在测试客户端授权探测，不提供替其他插件指定身份的能力。</summary>
    /// <param name="builder">提示方的局部装配表。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.GrantRead(_evidence, "lc.activity");
        builder.Grant("probe", "tester", Access.Execute);
        builder.Grant("imitate", "tester", Access.Execute);
    }

    [Transaction("imitate", Modes = Access.Execute, Description = "向另一来源的等待发送同名提示"), Export]
    private void Imitate(PluginTransactionContext ctx)
    {
        ctx.States.Set(_evidence, new([new("ReplySeen", "R17", 1)], []));
        ctx.Invoke(new("lc.activity.signal"), new { fact = "ReplySeen", subject = "R17", version = 1L });
    }

    [Transaction("probe", Modes = Access.Execute, Description = "检查越权访问被拒绝"), Export]
    private bool Probe(PluginTransactionContext ctx, [Description("模拟试探载荷")] SubmitRequest request) =>
        ctx.Invoke(new("lc.activity.submit"), new { request }, FailureMode.Optional).Status == CallStatus.Unauthorized &&
        ctx.Invoke(new("lc.activity.rebalance"), failure: FailureMode.Optional).Status == CallStatus.Unauthorized &&
        ctx.Query(new("lc.activity.status"), new { activityId = 1 }, FailureMode.Optional).Status == CallStatus.Unauthorized &&
        ctx.Discover().Where(x => x.Name.StartsWith("lc.activity.", StringComparison.Ordinal))
            .Select(x => x.Name).SequenceEqual(["lc.activity.signal"]) &&
        ctx.States.Discover().All(s => !s.Name.StartsWith("lc.activity.", StringComparison.Ordinal));
}

/// <summary>用跨程序集命令验证权限、去重和有限输入，不直接调用处理器。</summary>
public sealed class ContractTests
{
    private static Decision Permit => Allow("C12", new Choice("register", "S19", 500));
    private static SubmitRequest Request => Create(1, "C12", Step("register", """{"slotId":"S19"}"""));
    private static Task<World> Setup(bool full = true) => Start([Permit], [Hospital.Action], [new Hospital(full)]);

    /// <summary>缺 Invoke 或版本不一致在装配时失败，异型输入和手册样本在真实帧往返。</summary>
    /// <returns>等待装配和客户端调用完成。</returns>
    [Fact]
    public async Task T01_WireSchemaAndAssembly()
    {
        Assert.Throws<InvalidOperationException>(() => Builder([Permit], [Hospital.Action], [new Hospital(grant: false)]).Build());
        Assert.Throws<InvalidOperationException>(() => Builder([Permit], [Hospital.Action], [new Hospital()], dmVersion: "2.0").Build());
        await using var w = await Setup(false);
        Assert.True(await w.Execute<bool>("dm.schema"));
        const string json = """
            {"request":{"requestNo":1,"activityId":null,"expectedRevision":0,"change":"Create","decisionRef":"C12",
            "steps":[{"stepId":"s1","actionKey":"register","version":"1.0","argsJson":"{\"slotId\":\"S19\"}","bindings":[]}],
            "stop":{"kind":"Complete","source":null,"fact":null,"subject":null,"remindAtTicks":null}}}
            """;
        var call = await w.Client.ExecuteAsync(new("dm.submit"), new JsonArguments(json));
        Assert.True(call.HasResult);
        var result = call.Result.ReadAs<Receipt>();
        Assert.Equal(new Receipt(true, "Accepted", 1, 1, 1), result);
        await w.At();
        Assert.Equal(Phase.Closed, w.Status(1).Phase);
        Assert.Equal("B1", w.Status(1).ReceiptRef);
        Assert.Equal([1L], w.Read<long[]>("hospital.orders"));
    }

    /// <summary>普通插件与外部主体不能把提示权限升级为执行权，伪造主体字段被拒绝。</summary>
    /// <returns>真实客户端的权限检查任务。</returns>
    [Fact]
    public async Task T02_IdentityAndPrivateState()
    {
        await using var w = await Start([Permit], [Hospital.Action], [new Hospital(), new Notice()],
            [new("notice", ["reply"])]);
        Assert.DoesNotContain(w.Client.Discover(), x => x.Name.StartsWith("lc.activity.", StringComparison.Ordinal));
        Assert.False((await w.Client.ExecuteAsync(new("lc.activity.submit"), new { request = Request })).HasResult);
        Assert.False(w.Client.Query(new("lc.activity.status"), new { activityId = 1 }).HasResult);
        Assert.True(await w.Execute<bool>("notice.probe", new { request = Request }));
        Assert.False((await w.Client.ExecuteAsync(new("dm.submit"), new { request = Request, caller = "dm" })).HasResult);
        Assert.Equal("Hidden", w.Status(1).Reason);
    }

    /// <summary>重放先于版本核对，冲突和被淘汰的请求均不增加业务订单。</summary>
    /// <returns>等待十次真实接纳和重放结算。</returns>
    [Fact]
    public async Task T03_ReplayConflictStaleAndExpiry()
    {
        await using var w = await Setup(false);
        var original = await w.Submit(Request);
        await w.At();
        Assert.Equal(original, await w.Submit(Request));
        Assert.Equal("Conflict", (await w.Submit(Request with { ExpectedRevision = 1 })).Code);
        Assert.Equal("Stale", (await w.Submit(Request with { RequestNo = 2, ActivityId = 1,
            ExpectedRevision = 1, Change = Change.ReplacePending })).Code);
        for (long i = 2; i <= 10; i++) Assert.True((await w.Submit(Request with { RequestNo = i })).Accepted);
        await w.At();
        Assert.Equal("Expired", (await w.Submit(Request)).Code);
        Assert.Equal(10, w.Read<long[]>("hospital.orders").Length);
    }

    /// <summary>有返回值的无号结果只留下选择阻塞，不能冒充完成。</summary>
    /// <returns>等待私有工作结算。</returns>
    [Fact]
    public async Task T04_FullIsACommittedChoice()
    {
        await using var w = await Setup();
        Assert.True((await w.Submit(Request)).Accepted);
        await w.At();
        Assert.True(w.Status(1) is { Phase: Phase.Waiting, Reason: "NeedDecision", ResultCode: "Full", Cursor: 0 });
        Assert.Empty(w.Read<long[]>("hospital.orders"));
    }

    /// <summary>受保护值、重复字段、任意路径和超限输入在消费授权和扣费前被拒绝。</summary>
    /// <returns>等待所有错误输入结束并验证原序号可用。</returns>
    [Fact]
    public async Task T05_RejectInvalidInputBeforeEffects()
    {
        await using var w = await Setup(false);
        var good = Request.Steps[0];
        foreach (var step in new[]
        {
            Step("register", """{"slotId":"S21"}"""), Step("register", """{"slotId":"S19","caller":"dm"}"""),
            Step("register", """{"slotId":"S19","maxFeeFen":1}"""), Step("register", """{"slotId":"S19","operationKey":4}"""),
            Step("register", """{"slotId":"S19","x":null}"""), Step("register", """{"slotId":"S19","slotId":"S19"}"""),
            Step("register", new string(' ', 2049)), Step("register", """{"slotId":"S19","n":[[[[[[[[1]]]]]]]]}"""),
            good with { Bindings = [new("s1", "../secret", "slotId")] }, good with { ActionKey = "hospital.register" }
        })
            Assert.False((await w.Submit(Request with { Steps = [step] })).Accepted);
        Assert.Equal(0, w.Read<int>("auth.count"));
        Assert.Empty(w.Read<long[]>("hospital.orders"));
        Assert.True((await w.Submit(Request)).Accepted);
    }
}
