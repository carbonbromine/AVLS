// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：在同一应用内串联申请、询价、逐笔确认、接驾、阅读和挂号，验证模型离线的边界。
// ============================================================================

using Xunit.Abstractions;
using static Avls.Life.Activity.Tests.World;
using static Avls.Life.Activity.Tests.Clinic;

namespace Avls.Life.Activity.Tests;

/// <summary>测试主体只提供预定义的人物答复与外部条件，实际扣费、位置、获知和工作积分均由插件产生。</summary>
/// <param name="output">供验收复查的逻辑时刻及各业务结果。</param>
public sealed class ParticipationJourneyTests(ITestOutputHelper output)
{
    private static string Location(World w) => w.Read<string>("health.location");
    private static ActionFact[] Events(World w) => w.Read<FeedbackWindow>("observer.peek").Items;
    private static long AtMinute(int m) => Nine.Ticks + m * TimeSpan.TicksPerMinute;

    private void Trace(World w)
    {
        var ride = Ledger(w);
        var handoff = w.Handoff(2);
        var seen = MessagePlan.Visible(w);
        output.WriteLine($"{w.App.Now} {Location(w)} {ride.Stage} charge={ride.Charged} " +
            $"step={handoff.CurrentStepId} last={handoff.Last?.Code} next={handoff.Next} " +
            $"alert={seen.Alert} body={seen.Body} booked={w.Read<long[]>("hospital.orders").Length}");
    }

    /// <summary>09:06 已受理接驾。只替换它后面的安排，不向接驾套用新授权。</summary>
    private async Task Depart(World w, bool wrongRide = false)
    {
        // 1. 提交一次申请，等待已读时继续原工作。
        Assert.True((await w.Submit(Create(1, "work", Step("code")))).Accepted);
        Assert.True((await w.Submit(MessagePlan.Apply(2))).Accepted);
        await w.At();
        Assert.True(w.Status(2) is { Reason: "WaitFact", ReceiptRef: "R17", Scheduling: "Armed" });
        Assert.Equal(80, Assert.Single(w.Read<WorkStats>("work.stats").Grants).Points);
        Trace(w);

        // 2. 人物改为先出发。取消旧等待并展示真实报价，仍然没有付款。
        await w.At(5);
        Assert.True((await w.Command(3, 1, Control.Pause)).Accepted);
        Assert.True((await w.Submit(Ask(4, 2, w.Status(2).Revision))).Accepted);
        await w.At(5);
        Assert.True(w.Read<WorkStats>("work.stats") is { Grants.Length: 0, Starts: 1,
            WeightedTicks: 400 * TimeSpan.TicksPerMinute });
        Assert.True(w.Status(2) is { Reason: "NeedDecision", Scheduling: "None", ReceiptRef: "Q8" });
        Assert.Equal(new RideLedger(), Ledger(w));
        Assert.Equal(0, w.Read<int>("auth.issued"));
        long question = await Question(w, 2);
        Assert.True(question > 0);
        Trace(w);

        // 3. 答复属于这一笔，支付后另用已批准的委托接好参与段。
        await w.At(6);
        Assert.True(await Answer(w, question));
        Assert.True((await w.Submit(Pay(w, 5, 2))).Accepted);
        await w.At(6);
        var ride = Ledger(w);
        Assert.True(ride is { Stage: "Ordered", Charged: 3000, Calls: 1, Key: > 0 });
        var pickup = w.Handoff(2);
        Assert.Equal(ride.Key, pickup.CurrentKey);
        Assert.Equal($"Pickup{ride.Key}", pickup.Last!.ReceiptRef);
        StepSpec FromOrder(string action) => Step(action, Destination, action, new Binding("pick", "rideId", "rideId"));
        var board = wrongRide ? Step("board", """{"destination":"hospital","rideId":"T999"}""", "board")
            : FromOrder("board");
        Assert.True((await w.Submit(new(6, 2, pickup.Revision, Change.ReplacePending, "route",
            [board, FromOrder("wait_arrival"), FromOrder("alight"),
                Step("register", """{"slotId":"S19"}""", "book")], new(StopKind.Complete)))).Accepted);
        Assert.Equal(pickup.CurrentKey, w.Handoff(2).CurrentKey);
        Assert.Equal("Receipt", w.Status(2).Reason);
        Trace(w);
    }

    private async Task RideAndRead(World w, bool loseScreen = false)
    {
        await w.At(10);
        var ride = Ledger(w);
        Assert.True(ride is { Stage: "Aboard", Boarded: > 0, Waiting: > 0, Exited: 0 });
        Assert.Equal(3, new[] { ride.Key, ride.Boarded, ride.Waiting }.Distinct().Count());
        Assert.Equal("cabin", Location(w));
        Assert.Equal($"Arrival{ride.Waiting}", w.Handoff(2).Last!.ReceiptRef);
        Assert.Equal(AtMinute(10), Assert.Single(Events(w), e => e.ActionKey == "board").OccurredAtTicks);
        Trace(w);
        await w.At(12);
        Assert.True(w.Read<Letter>("office.audit") is { Requests: 1, RequestId: "R17", Approved: not null });
        Assert.Equal(new Perception("有新消息", "M1", AtMinute(12)), MessagePlan.Visible(w));
        Assert.False(w.Status(2).Reminded);
        Trace(w);

        await w.At(15);
        Assert.True((await w.Submit(Create(7, "read", MessagePlan.Read))).Accepted);
        if (loseScreen)
        {
            await w.At(15, 2);
            await w.Run("health.set", new { value = Full with { Location = "cabin", Screen = false } });
            await w.At(15, 3);
            await w.Run("health.set", new { value = Full with { Location = "cabin" } });
        }
        await w.At(15, 4);
        Assert.Null(MessagePlan.Visible(w).Body);
        await w.At(15, 5);
        Assert.Equal(loseScreen ? 0L : AtMinute(15) + 5 * TimeSpan.TicksPerSecond, MessagePlan.Visible(w).SeenAt);
        Assert.Equal(ride, Ledger(w));
        Assert.Equal("Receipt", w.Status(2).Reason);
        Trace(w);
        await w.At(30);
        Assert.True(Ledger(w) is { Stage: "Exited", Charged: 3000, Calls: 1, Exited: > 0 });
        Assert.Equal("hospital", Location(w));
        Assert.Equal(AtMinute(30), Assert.Single(Events(w), e => e.ActionKey == "alight").OccurredAtTicks);
        Assert.False(w.Status(2).Reminded);
        Assert.DoesNotContain(Events(w), e => e.Kind == "Reminder");
        Trace(w);
    }

    /// <summary>审批不同的世界中，阅读前的观察、候选、路线和消息请求均一致。</summary>
    /// <param name="full">医院是否已无号。</param>
    /// <returns>等待两次行程，核对何时可见审批结果。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A07_SameNoticeDifferentAnswer(bool full)
    {
        await using var first = await Setup(full: full);
        await using var second = await Setup(approve: false, full: full);
        await Depart(first);
        await Depart(second);
        await RideAndRead(first);
        await RideAndRead(second);
        Assert.Equal("批准", MessagePlan.Visible(first).Body);
        Assert.Equal("拒绝", MessagePlan.Visible(second).Body);
        Assert.Equal(Ledger(first), Ledger(second));
        Assert.Equal(Events(first), Events(second));
        Assert.Equal(first.Handoff(2), second.Handoff(2));
        foreach (var w in new[] { first, second })
        {
            var result = w.Handoff(2);
            Assert.Equal("register", result.Last!.ActionKey);
            Assert.Equal(full ? "Full" : "Booked", result.Last.Code);
            Assert.Equal(full ? "ReviewChoice" : "Closed", result.Next);
            Assert.Equal(full ? null : $"B{result.Last.OperationKey}", result.Last.ReceiptRef);
            Assert.NotEqual(Ledger(w).RideId, result.Last.ReceiptRef);
            long[] orders = w.Read<long[]>("hospital.orders");
            if (full) Assert.Empty(orders);
            else Assert.Equal(result.Last.OperationKey, Assert.Single(orders));
        }
    }

    /// <summary>同一输入下比较无人在线时的整段和细分推进，两边都没有额外的手机操作。</summary>
    /// <returns>等待所有离线业务独立结束。</returns>
    [Fact]
    public async Task A07_OfflineWithAuthorization()
    {
        await using var direct = await Setup();
        await using var split = await Setup();
        await Depart(direct);
        await Depart(split);
        await direct.At(30);
        foreach (int minute in new[] { 7, 9, 10, 11, 12, 15, 28, 30 }) await split.At(minute);
        Assert.True(Ledger(direct) is { Stage: "Exited", Charged: 3000, Calls: 1 });
        Assert.Equal(Ledger(direct), Ledger(split));
        Assert.Equal(Location(direct), Location(split));
        Assert.Equal(direct.Handoff(2), split.Handoff(2));
        Assert.Equal(Assert.Single(direct.Read<long[]>("hospital.orders")),
            Assert.Single(split.Read<long[]>("hospital.orders")));
        Assert.Equal(new Perception("有新消息", "M1", AtMinute(12)), MessagePlan.Visible(direct));
        Assert.Equal(MessagePlan.Visible(direct), MessagePlan.Visible(split));
        Assert.Equal(Comparable(direct), Comparable(split));

        static ActionFact[] Comparable(World w) => Events(w).Select(e => e with { RecordedAtTicks = 0 }).ToArray();
    }

    /// <summary>车内阅读少一秒时，实际行程照常到站，不提前交付正文。</summary>
    /// <returns>等待失败的阅读和成功的行程两个独立结果。</returns>
    [Fact]
    public async Task A05_InterruptedReadingDoesNotStopVehicle()
    {
        await using var w = await Setup();
        await Depart(w);
        await RideAndRead(w, loseScreen: true);
        Assert.Null(MessagePlan.Visible(w).Body);
        Assert.Equal("SessionFailed", w.Handoff(3).Last!.Stage);
        Assert.Single(w.Read<long[]>("hospital.orders"));
    }

    /// <summary>到达时真实容量为零，即使清醒也无法上车，截止时刻只由业务登记失约。</summary>
    /// <param name="predicted">是否由预测失能取代清醒时的零点阻塞。</param>
    /// <returns>等待恢复后复核并验证没有到院副作用。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A05_MissedPickup(bool predicted)
    {
        await using var w = await Setup(collapse: predicted ? Nine + TimeSpan.FromMinutes(9) : null);
        await Depart(w);
        if (!predicted) await w.Run("health.set", new { value = Full with { Points = 0 } });
        await w.At(10);
        Assert.Equal("DriverHere", Ledger(w).Stage);
        Assert.Equal("Resources", w.Status(2).Reason);
        Trace(w);
        await w.At(11);
        Assert.Equal("Missed", Ledger(w).Stage);
        Assert.Equal("Resources", w.Status(2).Reason);
        Trace(w);
        await w.At(12);
        await w.Run("health.set", new { value = Full });
        await w.At(30);
        Assert.True(w.Handoff(2) is { Next: "ReviewChoice", Last.Code: "Missed" });
        Assert.True(Ledger(w) is { Stage: "Missed", Boarded: 0, Exited: 0, Calls: 1, Charged: 3000 });
        Assert.Empty(w.Read<long[]>("hospital.orders"));
        Assert.Equal("home", Location(w));
        Trace(w);
    }

    /// <summary>同目的地的其他车单不能登车。上车后撤回也不会让已付款行程消失。</summary>
    /// <param name="wrongRide">尝试替换订单，或在实际登车后撤回。</param>
    /// <returns>等待原业务到站。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A05_WrongRideOrWithdraw(bool wrongRide)
    {
        await using var w = await Setup();
        await Depart(w, wrongRide);
        await w.At(10);
        if (wrongRide) Assert.Equal("WrongRide", w.Handoff(2).Last!.Code);
        else
        {
            Assert.Equal("Aboard", Ledger(w).Stage);
            Assert.True((await w.Command(7, 2, Control.Withdraw)).Accepted);
        }
        await w.At(30);
        Assert.Equal(wrongRide ? "Missed" : "AtStation", Ledger(w).Stage);
        Assert.True(Ledger(w) is { Exited: 0, Calls: 1, Charged: 3000 });
        Assert.Equal(wrongRide ? "home" : "cabin", Location(w));
        Assert.Empty(w.Read<long[]>("hospital.orders"));
    }
}
