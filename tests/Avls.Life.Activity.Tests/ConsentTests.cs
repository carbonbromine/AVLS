// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：对照指定报价与上限许可，检验真实展示、一次签发、受保护字段和原键核账。
// ============================================================================

using static Avls.Life.Activity.Tests.World;
using static Avls.Life.Activity.Tests.Clinic;

namespace Avls.Life.Activity.Tests;

/// <summary>严格联调环境。两类付费动作分开装配，接驾后的参与使用单独的长期决定。</summary>
internal static class Clinic
{
    internal const string Destination = """{"destination":"hospital"}""";

    internal static Task<World> Setup(TripOptions? options = null, bool capped = false, bool approve = true,
        bool full = false, TimeSpan? collapse = null)
    {
        List<Decision> decisions = [Allow("ask", new Choice("estimate", "hospital"), new("display", "hospital")),
            Allow("apply", new Choice("apply")), Allow("read", new Choice("read_message", "M1")),
            Allow("work", new Choice("code")), Allow("route", new Choice("board", "hospital", Location: "home"),
                new("wait_arrival", "hospital", Location: "cabin"), new("alight", "hospital", Location: "cabin"),
                new("register", "S19", 500, "hospital"))];
        if (capped) decisions.Add(Allow("cap", new Choice("pickup_cap", "hospital", 4000, "home")));
        var pay = capped ? Trip.Capped : Trip.Exact;
        return Start([.. decisions], [Trip.Estimate, Trip.Display, pay, Trip.Board, Trip.Wait, Trip.Alight,
                Hospital.Action, Work.Action(), Office.Apply, Phone.ReadAction],
            [new Trip(options ?? new()), new Hospital(full), new Work(), new Office(approve), new Phone(),
                new MindStub(), new FeedbackProbe()], [MessagePlan.Source], collapse,
            feedback: new("observer", ["code", "board", "alight", "read_message", "display"]));
    }

    internal static SubmitRequest Ask(long no, long? activity = null, long revision = 0) =>
        new(no, activity, revision, activity is null ? Change.Create : Change.ReplacePending, "ask",
            [Step("estimate", Destination, "price"),
                Step("display", Destination, "screen", new Binding("price", "sessionId", "quoteId"))],
            new(StopKind.NeedDecision));

    internal static SubmitRequest Pay(World w, long no = 2, long id = 1) =>
        new(no, id, w.Status(id).Revision, Change.ReplacePending, "exact_Q8",
            [Step("pickup_exact", """{"quoteId":"Q8"}""", "pick")], new(StopKind.NeedDM));

    internal static Task<long> Question(World w, long activityId = 1) =>
        w.Execute<long>("dm.question", new { activityId });

    internal static Task<bool> Answer(World w, long questionId, string answer = "可以") =>
        w.Execute<bool>("dm.answer", new { questionId, answer });

    internal static RideLedger Ledger(World w) => w.Read<RideLedger>("trip.audit");

    internal static async Task<long> Show(World w)
    {
        Assert.True((await w.Submit(Ask(1))).Accepted);
        await w.At();
        Assert.True(w.Handoff(1) is { Next: "ReviewChoice", Last: { Code: "Shown", ReceiptRef: "Q8" } });
        long q = await Question(w);
        Assert.True(q > 0);
        Assert.Equal(0, w.Read<int>("auth.issued"));
        Assert.Equal(new RideLedger(), Ledger(w));
        return q;
    }
}

/// <summary>脚本只认明确的答复枚举。没有自然语言推断，也不向观察者泄漏私有账目。</summary>
public sealed class ConsentTests
{
    /// <summary>不叫、暂缓和不明确答复均终止原问题，重答无法补签。</summary>
    /// <param name="answer">本轮回答。</param>
    /// <returns>等待迟到回复。</returns>
    [Theory]
    [InlineData("不叫了")]
    [InlineData("再看看")]
    [InlineData("大概吧")]
    public async Task Q01_NoConsent(string answer)
    {
        await using var w = await Setup();
        long q = await Show(w);
        Assert.False(await Answer(w, q, answer));
        Assert.False(await Answer(w, q));
        Assert.Equal(0, await Question(w));
        Assert.Equal("DecisionDenied", (await w.Submit(Pay(w))).Code);
        await w.At(6);
        Assert.Equal(0, w.Read<int>("auth.issued"));
        Assert.Equal(new RideLedger(), Ledger(w));
    }

    /// <summary>真实报价已生成但屏幕不亮。离线十分钟不能替人物看见或作答。</summary>
    /// <returns>等待报价自然失效。</returns>
    [Fact]
    public async Task Q01_NumberAloneIsNotAnObservation()
    {
        await using var w = await Setup();
        await w.Run("health.set", new { value = Full with { Screen = false } });
        Assert.True((await w.Submit(Ask(1))).Accepted);
        await w.At(10);
        Assert.True(w.Handoff(1) is { CurrentStepId: "screen", Last: { ReceiptRef: "Q8", Code: "Quoted" } });
        Assert.Equal(0, await Question(w));
        Assert.Equal(0, w.Read<int>("auth.issued"));
        Assert.Equal(new RideLedger(), Ledger(w));
    }

    /// <summary>同请求重放只取原回执。未知结果查询一次原键即可回到同一被动会话。</summary>
    /// <param name="unknown">模拟业务已接受但首次回执无法解释。</param>
    /// <returns>等待回执和核对。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Q02_Q07_OneExactOrder(bool unknown)
    {
        await using var w = await Setup(new(Unknown: unknown));
        long q = await Show(w);
        Assert.True(await Answer(w, q));
        Assert.False(await Answer(w, q));
        var request = Pay(w);
        var accepted = await w.Submit(request);
        Assert.True(accepted.Accepted);
        await w.At();
        Assert.Equal(accepted, await w.Submit(request));
        var ride = Ledger(w);
        Assert.True(ride is { Stage: "Ordered", Charged: 3000, Calls: 1, Key: > 0 });
        Assert.Equal($"T{ride.Key}", ride.RideId);
        var handoff = w.Handoff(1);
        Assert.Equal(ride.Key, handoff.CurrentKey);
        Assert.Equal(ride.Key, handoff.Last!.OperationKey);
        Assert.Equal($"Pickup{ride.Key}", handoff.Last.ReceiptRef);
        Assert.Equal("Accepted", handoff.Last.Stage);
        Assert.Equal(1, w.Read<int>("auth.issued"));
        Assert.Equal(3, w.Read<int>("auth.count"));
        Assert.Equal("DecisionDenied", (await w.Submit(Create(3, "exact_Q8", request.Steps))).Code);
        Assert.Equal(ride, Ledger(w));
        Assert.DoesNotContain(w.Read<FeedbackWindow>("observer.peek").Items, e => e.OperationKey == ride.Key);
    }

    /// <summary>同价的新报价也没有被授权。尝试绑定目标、自填金额或键均在业务调用前失败。</summary>
    /// <returns>等待一组无副作用的拒绝。</returns>
    [Fact]
    public async Task Q03_ProtectedTargetAmountAndKey()
    {
        await using var w = await Setup();
        Assert.True(await Answer(w, await Show(w)));
        await w.Run("trip.replace", new { amount = 3000L });
        var changes = new[]
        {
            Step("pickup_exact", """{"quoteId":"Q9"}"""),
            Step("pickup_exact", "{}", "fake", new Binding("price", "sessionId", "quoteId")),
            Step("pickup_exact", """{"quoteId":"Q8","maxFeeFen":3000}"""),
            Step("pickup_exact", """{"quoteId":"Q8","operationKey":42}""")
        };
        for (int i = 0; i < changes.Length; i++)
        {
            var receipt = await w.Submit(Pay(w, i + 2) with { Steps = [changes[i]] });
            Assert.Equal(i == 0 ? "DecisionDenied" : "InvalidInput", receipt.Code);
        }
        Assert.Equal(new RideLedger(), Ledger(w));
        Assert.Equal(2, w.Read<int>("auth.count"));
    }

    /// <summary>下单许可已签发，资源暂时不足。真实执行时必须重验报价、位置和权限。</summary>
    /// <param name="change">发生在授权与实际成交之间的变化。</param>
    /// <returns>等待资源恢复和拒绝。</returns>
    [Theory]
    [InlineData("过期")]
    [InlineData("降价")]
    [InlineData("撤销")]
    [InlineData("异地")]
    public async Task Q04_DispatchRechecks(string change)
    {
        await using var w = await Setup();
        Assert.True(await Answer(w, await Show(w)));
        await w.Run("health.set", new { value = Full with { Points = 0 } });
        Assert.True((await w.Submit(Pay(w))).Accepted);
        await w.At();
        Assert.Equal("Resources", w.Status(1).Reason);
        if (change == "过期") await w.At(2);
        if (change == "降价") await w.Run("trip.replace", new { amount = 2900L });
        if (change == "撤销") await w.Run("auth.revoke", new { id = "exact_Q8" });
        await w.Run("health.set", new { value = change == "异地" ? Full with { Location = "park" } : Full });
        await w.At(3);
        Assert.True(Ledger(w) is { Charged: 0, Key: 0, RideId: null });
        if (change == "降价")
        {
            Assert.Equal(1, Ledger(w).Calls);
            Assert.True(w.Handoff(1) is { Next: "ReviewChoice", Last: { Stage: "Choice", Code: "Expired" } });
        }
        else
        {
            Assert.Equal(0, Ledger(w).Calls);
            Assert.Equal("ReviewAuthority", w.Handoff(1).Next);
        }
    }

    /// <summary>另一活动可以替换报价，即便原活动进展版本完全没有变化也必须重查。</summary>
    /// <param name="change">旧问题失效的原因。</param>
    /// <returns>等待过期、替换、转问或撤回后的答复。</returns>
    [Theory]
    [InlineData("另询")]
    [InlineData("转问")]
    [InlineData("过期")]
    [InlineData("撤回")]
    public async Task Q05_OldReplyCannotAuthorizeReplacement(string change)
    {
        await using var w = await Setup();
        long q = await Show(w);
        long revision = w.Status(1).Revision;
        long next = 0;
        if (change == "过期") await w.At(2);
        if (change == "撤回") Assert.True((await w.Command(2, 1, Control.Withdraw)).Accepted);
        if (change == "另询") await w.Run("trip.replace", new { amount = 3000L });
        if (change == "转问")
        {
            Assert.True((await w.Submit(Ask(2))).Accepted);
            await w.At();
            Assert.Equal("Q9", w.Handoff(2).Last!.ReceiptRef);
            next = await Question(w, 2);
            Assert.True(next > q);
        }
        if (change != "撤回") Assert.Equal(revision, w.Status(1).Revision);
        Assert.False(await Answer(w, q));
        Assert.Equal(0, w.Read<int>("auth.issued"));
        if (next != 0) Assert.True(await Answer(w, next));
        Assert.Equal(new RideLedger(), Ledger(w));
    }

    /// <summary>上限许可专用世界。即使外部传入有效的报价号，业务仍须复核委托的全部条件。</summary>
    /// <param name="amount">当前报价，单位分。</param>
    /// <param name="vehicle">车型。</param>
    /// <param name="pricing">计价规则。</param>
    /// <param name="destination">静态目的地。</param>
    /// <param name="paid">应扣金额。</param>
    /// <returns>等待真实业务或授权拒绝。</returns>
    [Theory]
    [InlineData(3900, "standard", "fixed", "hospital", 3900)]
    [InlineData(4001, "standard", "fixed", "hospital", 0)]
    [InlineData(3900, "standard", "estimate", "hospital", 0)]
    [InlineData(3900, "deluxe", "fixed", "hospital", 0)]
    [InlineData(3900, "standard", "fixed", "park", 0)]
    public async Task Q06_CapIsNotAnExactQuote(long amount, string vehicle, string pricing, string destination, long paid)
    {
        await using var w = await Setup(new(amount, vehicle, pricing), capped: true);
        Assert.True((await w.Submit(Ask(1))).Accepted);
        await w.At();
        string args = System.Text.Json.JsonSerializer.Serialize(new { destination, quoteId = "Q8" });
        var result = await w.Submit(Create(2, "cap", Step("pickup_cap", args)));
        await w.At();
        Assert.Equal(destination == "hospital", result.Accepted);
        Assert.Equal(paid, Ledger(w).Charged);
        Assert.Equal(paid > 0, Ledger(w).RideId is not null);
        Assert.Equal(0, w.Read<int>("auth.issued"));
        if (paid == 0 && result.Accepted) Assert.Equal("Changed", w.Handoff(2).Last!.Code);
    }

    /// <summary>真实受理后整根拒绝。已签发许可仍存在，本次占用、排期和订单必须回滚。</summary>
    /// <returns>跨越司机本应到达的时刻。</returns>
    [Fact]
    public async Task Q07_RejectedOrderDoesNotSurvive()
    {
        await using var w = await Setup(new(Reject: true));
        Assert.True(await Answer(w, await Show(w)));
        var request = Pay(w);
        Assert.True((await w.Submit(request)).Accepted);
        await w.At();
        long? key = w.Handoff(1).CurrentKey;
        Assert.NotNull(key);
        await w.At(5);
        Assert.True(w.Handoff(1) is { Next: "Reconcile", Last.Code: "Shown" });
        Assert.Equal(key, w.Handoff(1).CurrentKey);
        Assert.Equal(1, w.Read<int>("auth.issued"));
        Assert.Equal(2, w.Read<int>("auth.count"));
        Assert.Equal(new RideLedger(), Ledger(w));
        Assert.DoesNotContain(w.Read<FeedbackWindow>("observer.peek").Items, e => e.OperationKey == key);
    }

    /// <summary>问题已出现而人物离线，等待经过接驾和到站时刻也不能自动增加承诺。</summary>
    /// <returns>对照已接好参与段的离线世界。</returns>
    [Fact]
    public async Task A07_OfflineWithoutAuthorization()
    {
        await using var w = await Setup();
        await Show(w);
        await w.At(30);
        Assert.Equal("ReviewChoice", w.Handoff(1).Next);
        Assert.Equal(0, w.Read<int>("auth.issued"));
        Assert.Equal(new RideLedger(), Ledger(w));
    }
}
