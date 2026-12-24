// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：以 T11–T15、R02 检验有限段、认知事实、代理离线与被动订单的独立生命周期。
// ============================================================================

using Xunit.Abstractions;
using static Avls.Life.Activity.Tests.World;

namespace Avls.Life.Activity.Tests;

/// <summary>由测试代理在逻辑时刻作出新选择，Activity 不含行程或就医流程分支。</summary>
/// <param name="output">记录真实受限状态和测试账本供验收复核。</param>
public sealed class JourneyTests(ITestOutputHelper output)
{
    private static Task<World> Setup(bool full = true, long price = 3000) => Start(
        [Allow("work", new Choice("code")), Allow("leave", new Choice("apply")),
         Allow("ask", new Choice("quote", "hospital")),
         Allow("pay", new Choice("ride", "hospital", 3000, "home")) with { Remaining = 1 },
         Allow("trip", new Choice("quote", "hospital"), new Choice("ride", "hospital", 3000, "home")),
         Allow("read", new Choice("messages")), Allow("book", new Choice("register", "S19", 500, "hospital"))],
        [Work.Action(), Leave.Action, Mind.Action, Travel.QuoteAction, Travel.RideAction, Hospital.Action],
        [new Work(), new Leave(), new Mind(), new Notice(), new Travel(price), new Hospital(full)],
        [new("mind", ["ReplySeen"]), new("notice", ["ReplySeen"])]);

    private static StepSpec Ask => Step("quote", """{"destination":"hospital"}""", "price");
    private static StepSpec Ride => Step("ride", """{"destination":"hospital"}""", "car",
        new Binding("price", "quoteId", "quoteId"));
    private static StepSpec Book => Step("register", """{"slotId":"S19"}""", "book");
    private static SubmitRequest Apply(long no) => Create(no, "leave", Step("apply", id: "send")) with
    {
        Stop = new(StopKind.WaitFact, "mind", "ReplySeen", "$send.sessionId", Nine.Ticks + 10 * TimeSpan.TicksPerMinute)
    };

    private static SubmitRequest Next(long no, Progress p, Change change, string decision, StepSpec step,
        StopKind stop = StopKind.Complete) => new(no, p.ActivityId, p.Revision, change, decision, [step], new(stop));

    private static TravelBook TravelOf(World w) => w.Read<TravelBook>("travel.book");
    private static Awareness MindOf(World w) => w.Read<Awareness>("mind.known");
    private static LeaveBook LeaveOf(World w) => w.Read<LeaveBook>("leave.book");

    /// <summary>R02 高优先级叫车临时占手，订单受理后不应挤走任一工作会话。</summary>
    /// <returns>等待真实报价、成交与上车回调，核对被动等待期间的投入。</returns>
    [Fact]
    public async Task R02_PassiveOrderReleasesTemporaryHand()
    {
        await using var w = await Start(
            [Allow("hands", new Choice("left"), new Choice("either")),
             Allow("trip", new Choice("quote", "hospital"), new Choice("ride", "hospital", 3000, "home"))
                 with { MayInterrupt = true }],
            [Work.HandAction("left", Hands.Left, -2, false), Work.HandAction("either", Hands.Either, -1, false),
             Travel.QuoteAction, Travel.RideAction], [new Work(), new Travel()]);
        Assert.True((await w.Submit(Create(1, "hands", Step("left")))).Accepted);
        Assert.True((await w.Submit(Create(2, "hands", Step("either")))).Accepted);
        await w.At();
        var before = w.Read<WorkStats>("work.stats").Grants;
        Assert.True(before is [{ Left: true }, { Right: true }]);
        Assert.True((await w.Submit(Create(3, "trip", Ask, Ride))).Accepted);
        await w.At();
        Assert.True(w.Status(3) is { Reason: "Receipt", ReceiptRef: "T1" });
        var after = w.Read<WorkStats>("work.stats").Grants;
        Assert.True(after is [{ SessionId: "W3", Left: true }, { SessionId: "W4", Right: true }]);
        Assert.True(after[0].GrantVersion > before[0].GrantVersion);
        await w.At(4);
        Assert.Equal("Aboard", TravelOf(w).Stage);
        Assert.Equal(after, w.Read<WorkStats>("work.stats").Grants);
    }

    /// <summary>只记录查询得到的可见字段。测试端额外核对工作投入、审批账和行程阶段。</summary>
    private void Trace(World w, long id)
    {
        var p = w.Status(id);
        var work = w.Read<WorkStats>("work.stats");
        var mind = MindOf(w);
        var trip = TravelOf(w);
        output.WriteLine($"{w.App.Now} A{id} v{p.Revision} {p.StepId} {p.Phase}/{p.Reason} " +
            $"key={p.OperationKey} ref={p.ReceiptRef} result={p.ResultCode} work={work.Grants.Sum(g => g.Points)} " +
            $"phone={mind.Grants.Sum(g => g.Points)} seen={mind.RequestId} approved={LeaveOf(w).Approved} " +
            $"ride={trip.Stage} charge={trip.Charged}");
    }

    /// <summary>同段结果绑定到按价成交。仅查价的另一个实例不能生成订单。</summary>
    /// <returns>等待两种安排的独立工作结算。</returns>
    [Fact]
    public async Task T11_BindingAndQuoteOnly()
    {
        await using var w = await Setup();
        Assert.True((await w.Submit(Create(1, "trip", Ask, Ride))).Accepted);
        await w.At();
        Assert.True(TravelOf(w) is { QuoteId: "Q8", Orders: 1, Charged: 3000 });
        Assert.True(w.Status(1) is { Cursor: 1, Reason: "Receipt", ReceiptRef: "T1" });
        await using var other = await Setup();
        Assert.True((await other.Submit(Create(1, "ask", Ask))).Accepted);
        await other.At(10);
        Assert.Equal(0, TravelOf(other).Orders);
        Assert.Equal("Q8", other.Status(1).ReceiptRef);
        Assert.Equal("DecisionDenied", (await other.Submit(Create(2, "ask", Ask, Ride))).Code);
    }

    /// <summary>实际成交价上升或报价到期都要求新选择，旧确认不能重用。</summary>
    /// <param name="expired">是否越过原报价有效期。</param>
    /// <returns>等待查价和失败的下单根。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task T11_PriceAndExpiry(bool expired)
    {
        await using var w = await Setup(price: expired ? 3000 : 3500);
        Assert.True((await w.Submit(Create(1, "ask", Ask) with { Stop = new(StopKind.NeedDecision) })).Accepted);
        await w.At(expired ? 3 : 1);
        var prior = w.Status(1);
        Assert.Equal("Stage", (await w.Submit(Next(2, prior, Change.Append, "pay", Ride))).Code);
        Assert.True((await w.Submit(Next(2, prior, Change.ReplacePending, "pay", Ride))).Accepted);
        await w.At(expired ? 3 : 1);
        Assert.Equal(expired ? "Expired" : "PriceChanged", w.Status(1).ResultCode);
        Assert.Equal("NewDecision", (await w.Submit(Next(3, w.Status(1), Change.ReplacePending, "pay", Ride))).Code);
        Assert.Equal(0, TravelOf(w).Charged);
    }

    /// <summary>先到事实由建立等待时的重读接住，重复和伪造来源均不重复调度。</summary>
    /// <returns>等待受限证据和提醒交接。</returns>
    [Fact]
    public async Task T12_FactOrderReminderAndAppend()
    {
        await using var w = await Setup();
        Assert.True((await w.Submit(Apply(1))).Accepted);
        await w.At();
        Assert.True((await w.Submit(Next(2, w.Status(1), Change.Append, "ask", Ask))).Accepted);
        await w.Run("notice.imitate");
        await w.At(10);
        Assert.True(w.Status(1) is { Reason: "WaitFact", Reminded: true });
        Assert.False(LeaveOf(w).Approved);
        Assert.Null(MindOf(w).RequestId);
        Assert.Equal(0, TravelOf(w).Quotes);
        await w.Run("mind.inject", new { actual = 2, sent = 1 });
        Assert.Equal("WaitFact", w.Status(1).Reason);
        await w.Run("mind.inject", new { actual = 2, sent = 2 });
        await w.Run("mind.inject", new { actual = 2, sent = 2 });
        await w.At(10);
        Assert.Equal(1, TravelOf(w).Quotes);
        Assert.Equal(Phase.Closed, w.Status(1).Phase);
        await using var early = await Setup();
        await early.Run("mind.inject", new { actual = 1, sent = 1 });
        Assert.True((await early.Submit(Apply(1))).Accepted);
        await early.At(11);
        Assert.True(early.Status(1) is { Reason: "NeedDM", Reminded: false, Scheduling: "None" });
    }

    /// <summary>九点申请、改意愿、报价确认、在途迟批、已读、到院后挂号，包含有号对照。</summary>
    /// <param name="full">提供方的真实号源状态。</param>
    /// <returns>等待全部客观过程和受限观察结算。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task T13_LeaveRideAndHospital(bool full)
    {
        await using var w = await Setup(full);
        Assert.True((await w.Submit(Create(1, "work", Step("code")))).Accepted);
        Assert.True((await w.Submit(Apply(2))).Accepted);
        await w.At();
        var old = w.Status(2);
        Assert.True(old is { ReceiptRef: "R17", Reason: "WaitFact", Scheduling: "Armed" });
        Assert.Equal("W3", Assert.Single(w.Read<WorkStats>("work.stats").Grants).SessionId);
        Trace(w, 2);

        await w.At(5);
        Assert.True((await w.Submit(Next(3, old, Change.ReplacePending, "ask", Ask, StopKind.NeedDecision))).Accepted);
        Assert.True((await w.Command(4, 1, Control.Pause)).Accepted);
        await w.At(5);
        Assert.True(w.Status(2) is { ReceiptRef: "Q8", Reason: "NeedDecision", Scheduling: "None" });
        Assert.Equal("Stale", (await w.Submit(Next(5, old, Change.ReplacePending, "ask", Ask))).Code);
        Assert.True(TravelOf(w) is { Orders: 0, Charged: 0 });
        Assert.Empty(w.Read<WorkStats>("work.stats").Grants);
        Trace(w, 2);

        await w.At(6);
        Assert.True((await w.Submit(Next(5, w.Status(2), Change.ReplacePending, "pay", Ride, StopKind.NeedDM))).Accepted);
        await w.At(6);
        Assert.True(TravelOf(w) is { Orders: 1, Charged: 3000 });
        var ride = w.Status(2);
        Assert.True(ride is { Reason: "Receipt", ReceiptRef: "T1" });
        Assert.Equal(TravelOf(w).Key, ride.OperationKey);
        Trace(w, 2);
        await w.At(11);
        Assert.True((await w.Submit(Create(6, "read", Step("messages")))).Accepted);
        await w.At(12);
        Assert.True(LeaveOf(w) is { Requests: 1, Approved: true });
        Assert.Equal("Aboard", TravelOf(w).Stage);
        Assert.Null(MindOf(w).RequestId);
        Assert.False(w.Status(2).Reminded);
        await w.Run("health.set", new { value = Full with { Points = 20 } });
        Assert.Equal(20, Assert.Single(MindOf(w).Grants).Points);
        await w.Run("health.set", new { value = Full with { Points = 19 } });
        Assert.Empty(MindOf(w).Grants);
        Assert.False(await w.Execute<bool>("mind.look"));
        Assert.Equal("Aboard", TravelOf(w).Stage);
        Trace(w, 2);

        await w.At(15);
        await w.Run("health.set", new { value = Full });
        Assert.True(await w.Execute<bool>("mind.look"));
        Assert.Equal(w.App.Now.Ticks, MindOf(w).SeenAt);
        Assert.Equal("R17", MindOf(w).RequestId);
        Assert.Equal(1, TravelOf(w).Orders);
        Assert.Equal("Receipt", w.Status(2).Reason);
        Trace(w, 2);
        await w.At(30);
        Assert.Equal("Arrived", TravelOf(w).Stage);
        Assert.Equal("NeedDM", w.Status(2).Reason);
        Assert.True((await w.Submit(Next(7, w.Status(2), Change.Append, "book", Book))).Accepted);
        await w.At(30);
        var booking = w.Status(2);
        Assert.NotEqual(ride.OperationKey, booking.OperationKey);
        Assert.Equal(full ? "Full" : "Booked", booking.ResultCode);
        Assert.Equal(full ? "NeedDecision" : "Completed", booking.Reason);
        var handoff = w.Handoff(2);
        Assert.Equal(full ? "ReviewChoice" : "Closed", handoff.Next);
        Assert.Null(handoff.CurrentKey);
        Assert.Equal(new OutcomeView("book", "register", booking.OperationKey, full ? "Choice" : "Done",
            full ? "Full" : "Booked", full ? null : $"B{booking.OperationKey}", w.App.Now.Ticks), handoff.Last);
        // 1.0 的可见引用可能来自上一步。无号时车单仍属于行程，医院只按自己的尝试键记账。
        var orders = w.Read<long[]>("hospital.orders");
        if (full)
        {
            Assert.Equal(ride.ReceiptRef, booking.ReceiptRef);
            Assert.Empty(orders);
        }
        else
        {
            Assert.Equal(booking.OperationKey, Assert.Single(orders));
            Assert.Equal($"B{booking.OperationKey}", booking.ReceiptRef);
        }
        Assert.Equal(1, LeaveOf(w).Requests);
        Trace(w, 2);
    }

    /// <summary>无任何模型在线，授权行程和病情都按逻辑时间推进；上车时另核对清醒条件。</summary>
    /// <param name="miss">上车前是否失能。</param>
    /// <returns>一次长推进到行程结束。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task T14_OfflineAndBoarding(bool miss)
    {
        await using var w = await Setup();
        Assert.True((await w.Submit(Create(1, "trip", Ask, Ride))).Accepted);
        await w.At();
        if (miss) await w.Run("health.set", new { value = Disabled });
        await w.At(30);
        Assert.Equal(miss ? "Missed" : "Arrived", TravelOf(w).Stage);
        Assert.Equal(miss ? "NeedDecision" : "Completed", w.Status(1).Reason);
        Assert.Equal(30 * TimeSpan.TicksPerMinute, w.Read<long>("health.illness"));
    }

    /// <summary>撤回取消后继但不撤单，晚到的真实结果不能复活旧段。</summary>
    /// <returns>等待原业务订单到达和旧提案被拒绝。</returns>
    [Fact]
    public async Task T15_WithdrawAndLateReceipt()
    {
        await using var w = await Setup(false);
        Assert.True((await w.Submit(Create(1, "trip", Ask, Ride))).Accepted);
        await w.At(1);
        var previous = w.Status(1);
        Assert.True((await w.Submit(Next(2, previous, Change.ReplacePending, "book", Book))).Accepted);
        Assert.Equal("Receipt", w.Status(1).Reason);
        Assert.True((await w.Command(3, 1, Control.Withdraw)).Accepted);
        var terminal = w.Status(1);
        await w.At(30);
        Assert.Equal(terminal, w.Status(1));
        Assert.Equal("Withdrawn", terminal.Reason);
        Assert.True(TravelOf(w) is { Stage: "Arrived", Orders: 1, Charged: 3000 });
        Assert.Equal("Stale", (await w.Submit(Next(4, previous, Change.ReplacePending, "book", Book))).Code);
        Assert.Empty(w.Read<long[]>("hospital.orders"));
    }
}
