// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：用独立票务插件检验 T16–T19、R01 和 R02 的拒绝、补排、试占收尾与异构接入。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using static Avls.Life.Activity.Tests.World;

namespace Avls.Life.Activity.Tests;

internal sealed record Detail(string Zone, int Count);
internal sealed record TicketInput(string Venue, Detail Detail, long Ceiling, long Nonce);
internal sealed record Proof(string Code, string? Number);
internal sealed record TicketReply(Proof Proof);
internal sealed record Sales(long[] Keys, long Charged, int Callbacks);

/// <summary>票务插件采用不同的参数、嵌套输入和嵌套结果。按原键核对，不允许查询产生写入。</summary>
[Plugin("tickets")]
internal sealed partial class Tickets(bool reject = false, bool unknown = false, bool proof = true, int hold = 0)
    : IAvlsPlugin
{
    private readonly StateRef<Sales> _sales = StateRef.Define<Sales>("sales", new([], 0, 0));

    internal static ActionBinding Action => ActionBinding.For<TicketInput, TicketReply>(new("buy", "tickets.issue",
        [new("counter", 20, 20, Hands.Left, Awake: true)], [new("Sold", Effect.Done), new("Denied", Effect.Choose)],
        Priority: 50, TargetField: "venue", FeeField: "ceiling", KeyField: "nonce", StatusPath: "proof.code",
        IdPath: "proof.number", Outputs: ["proof.number"], CheckQuery: "tickets.lookup"));

    /// <summary>核对和出票均仅授权 Activity，外部客户端只获测试账本。</summary>
    /// <param name="builder">票务方声明表。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("issue", "lc.activity", Access.Invoke);
        builder.Grant("lookup", "lc.activity", Access.Query);
        builder.Grant("sales", "tester", Access.Query);
    }

    [Transaction("issue", Description = "按授权限额出票"), Export]
    private TicketReply Issue(PluginTransactionContext ctx, [Description("场地")] string venue,
        [Description("分区和数量")] Detail detail, [Description("限额分")] long ceiling, [Description("防重号")] long nonce)
    {
        var sales = ctx.States.Get(_sales);
        if (sales.Keys.Contains(nonce)) return new(new("Sold", $"N{nonce}"));
        if (venue != "hall" || detail is not { Zone: "A", Count: 1 } || ceiling < 800) return new(new("Denied", null));
        // 1. 先写真正业务草稿和后继，拒绝场景要证明二者都不会泄漏。
        ctx.States.Set(_sales, sales with { Keys = [.. sales.Keys, nonce], Charged = checked(sales.Charged + 800) });
        if (hold > 0) ctx.Schedule("after", ctx.Now + TimeSpan.FromSeconds(hold));
        if (reject) ctx.Reject("ABORT", "测试业务写后拒绝");
        // 2. 正常返回未知码仍提交业务，后续只能查询原键。
        return unknown ? new(new("Unsure", null)) : new(new("Sold", $"N{nonce}"));
    }

    [Transaction("after", Modes = Access.Schedule)]
    private void After(PluginTransactionContext ctx)
    {
        var sales = ctx.States.Get(_sales);
        ctx.States.Set(_sales, sales with { Callbacks = sales.Callbacks + 1 });
    }

    [Query("lookup", Description = "仅核对已入账的原尝试"), Export]
    private TicketReply Lookup(PluginQueryContext ctx, [Description("原键")] long operationKey) =>
        proof && ctx.States.Get(_sales).Keys.Contains(operationKey) ?
            new(new("Sold", $"N{operationKey}")) : new(new("Absent", null));

    [Query("sales", Description = "供对照试验读取出票账"), Export]
    private Sales Read(PluginQueryContext ctx) => ctx.States.Get(_sales);
}

/// <summary>独立验证可消费拒绝和有结果但无法证实的不同恢复语义。</summary>
public sealed class RecoveryTests
{
    private static StepSpec Buy(string id = "ticket") => Step("buy",
        """{"venue":"hall","detail":{"zone":"A","count":1}}""", id);

    private static Task<World> Setup(Tickets provider, int pending = 4096) =>
        Start([Allow("permit", new Choice("buy", "hall", 800)) with { MayInterrupt = true },
            Allow("work", new Choice("code"))], [Tickets.Action, Work.Action()], [provider, new Work()], pending: pending);

    /// <summary>子业务已写状态并排后继再拒绝，工作投入与授权均回滚，下一正边界识别失联。</summary>
    /// <returns>等待拒绝结算和独立核对。</returns>
    [Fact]
    public async Task T16_RootRejectAndLostWake()
    {
        await using var w = await Setup(new(reject: true, hold: 2));
        Assert.True((await w.Submit(Create(1, "work", Step("code")))).Accepted);
        await w.At();
        Assert.True((await w.Submit(Create(2, "permit", Buy(), Buy("other")))).Accepted);
        var drain = await w.App.AdvanceToAsync(Nine);
        Assert.Contains(drain.Commits, c => c.Source == "RejectionSettlement");
        var before = w.Status(2);
        Assert.True(before is { Scheduling: "Armed", Cursor: 0, Phase: Phase.Ready });
        Assert.Equal(1, w.Read<int>("auth.count"));
        Assert.Equal(80, Assert.Single(w.Read<WorkStats>("work.stats").Grants).Points);
        await w.At(0, 1);
        Assert.True(w.Status(2) is { Reason: "Unconfirmed", Cursor: 0, Scheduling: "None" });
        Assert.True(w.Handoff(2) is { Next: "Reconcile", Last: null });
        Assert.Equal(before.OperationKey, w.Handoff(2).CurrentKey);
        Assert.Equal(before.OperationKey, w.Status(2).OperationKey);
        await w.At(1);
        Assert.True(w.Read<Sales>("tickets.sales") is { Keys.Length: 0, Charged: 0, Callbacks: 0 });
        Assert.Equal(80 * TimeSpan.TicksPerMinute, w.Read<WorkStats>("work.stats").WeightedTicks);
    }

    /// <summary>尚未跨过正边界时控制者也不能通过暂停和恢复重发被消费的尝试。</summary>
    /// <returns>等待拒绝工作与控制根结算。</returns>
    [Fact]
    public async Task T16_PauseCannotReplayConsumedAttempt()
    {
        await using var w = await Setup(new(reject: true));
        Assert.True((await w.Submit(Create(1, "permit", Buy()))).Accepted);
        await w.At();
        Assert.Equal("PendingCheck", (await w.Command(2, 1, Control.Pause)).Code);
        await w.At();
        Assert.Equal("Unconfirmed", w.Status(1).Reason);
        Assert.False((await w.Command(2, 1, Control.Resume)).Accepted);
    }

    /// <summary>启动失败的临时试占不能把原本不能自动恢复的会话永久停掉。</summary>
    /// <returns>检查失败根发布后的原会话。</returns>
    [Fact]
    public async Task T06_FailedTemporaryGrantKeepsWork()
    {
        await using var w = await Start(
            [Allow("permit", new Choice("buy", "hall", 100)) with { MayInterrupt = true },
             Allow("work", new Choice("code"))], [Tickets.Action, Work.Action(false)], [new Tickets(), new Work()]);
        Assert.True((await w.Submit(Create(1, "work", Step("code")))).Accepted);
        Assert.True((await w.Submit(Create(2, "permit", Buy()))).Accepted);
        await w.At();
        Assert.Equal("Denied", w.Status(2).ResultCode);
        Assert.Equal(Phase.Running, w.Status(1).Phase);
        Assert.Equal("W3", Assert.Single(w.Read<WorkStats>("work.stats").Grants).SessionId);
    }

    /// <summary>R02 临时抢占结束后，固定左手和可用任意手的两份工作都应保留原来的合法投入。</summary>
    /// <param name="ceiling">购票限额，低于票价时由业务方正常返回拒绝。</param>
    /// <param name="resume">失去已提交的投入后能否自动恢复。</param>
    /// <param name="unknown">出票后是否返回未知结果并且无法查证。</param>
    /// <returns>检查试占前、收尾根发布后及下一分钟的投入和票款。</returns>
    [Theory]
    [InlineData(100, true, false)]
    [InlineData(100, false, false)]
    [InlineData(800, false, false)]
    [InlineData(800, false, true)]
    public async Task R02_TemporaryGrantPreservesBothHands(long ceiling, bool resume, bool unknown)
    {
        await using var w = await Start(
            [Allow("hands", new Choice("left"), new Choice("either")),
             Allow("permit", new Choice("buy", "hall", ceiling)) with { MayInterrupt = true }],
            [Work.HandAction("left", Hands.Left, 1, resume), Work.HandAction("either", Hands.Either, 2, resume),
             Tickets.Action], [new Work(), new Tickets(unknown: unknown, proof: false)]);
        Assert.True((await w.Submit(Create(1, "hands", Step("left")))).Accepted);
        Assert.True((await w.Submit(Create(2, "hands", Step("either")))).Accepted);
        await w.At(1);
        var before = w.Read<WorkStats>("work.stats").Grants;
        Assert.True(before is [{ SessionId: "W3", Mode: "left", Left: true, Right: false },
            { SessionId: "W4", Mode: "either", Left: false, Right: true }]);

        Assert.True((await w.Submit(Create(3, "permit", Buy()))).Accepted);
        await w.At(1);
        if (unknown) Assert.Equal("Unconfirmed", w.Status(3).Reason);
        else Assert.Equal(ceiling < 800 ? "Denied" : "Sold", w.Status(3).ResultCode);
        Assert.Equal(ceiling < 800 ? 0L : 800L, w.Read<Sales>("tickets.sales").Charged);
        var after = w.Read<WorkStats>("work.stats").Grants;
        Assert.Equal(2, after.Length);
        // 左手被临时替换，恢复时必须取得新版本。右手未变，不应无故换版本。
        Assert.True(after[0].GrantVersion > before[1].GrantVersion);
        Assert.Equal(before[0] with { GrantVersion = after[0].GrantVersion }, after[0]);
        Assert.Equal(before[1], after[1]);
        await w.At(2);
        Assert.Equal(after, w.Read<WorkStats>("work.stats").Grants);
        Assert.Equal(Phase.Running, w.Status(1).Phase);
        Assert.Equal(Phase.Running, w.Status(2).Phase);
    }

    /// <summary>首次排期无容量时不保存计划或高水位，正时间后可用原序号再次提交。</summary>
    /// <returns>等待测试占位到期及后续真实执行。</returns>
    [Fact]
    public async Task T17_FirstBusyIsAtomic()
    {
        await using var w = await Setup(new(), 1);
        var request = Create(1, "permit", Buy());
        Assert.Equal("Busy", (await w.Execute<Receipt>("dm.filled", new { request })).Code);
        Assert.Equal("Hidden", w.Status(1).Reason);
        await w.At(0, 2);
        Assert.Equal(1, (await w.Submit(request)).ActivityId);
        await w.At(0, 2);
        Assert.Equal("Completed", w.Status(1).Reason);
    }

    /// <summary>后继补排遵循正时间退避；持续无空间三次后阻塞，不能自旋。</summary>
    /// <param name="blocked">占位是否超过补排上限。</param>
    /// <returns>等待所有相关正边界。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task T17_BoundedReschedule(bool blocked)
    {
        await using var w = await Setup(new(hold: blocked ? 60 : 2), 1);
        Assert.True((await w.Submit(Create(1, "permit", Buy(), Buy("other")))).Accepted);
        await w.At();
        Assert.True(w.Status(1) is { Cursor: 1, Scheduling: "NeedsSchedule" });
        await w.At(0, 1);
        Assert.Equal("NeedsSchedule", w.Status(1).Scheduling);
        await w.At(0, 3);
        await w.At(0, 7);
        Assert.Equal(blocked ? "Blocked" : "None", w.Status(1).Scheduling);
        Assert.Equal(blocked ? 1 : 2, w.Status(1).Cursor);
        await w.At(2);
        Assert.Equal(blocked ? 800 : 1600, w.Read<Sales>("tickets.sales").Charged);
    }

    /// <summary>R01 队列只有一个位置，推进分段不能改变第二笔交易、尝试键或补排结论。</summary>
    /// <param name="hold">首笔出票回调占用队列的秒数，第七秒同刻仍先协调再派发。</param>
    /// <param name="sold">预期成交张数。</param>
    /// <returns>分别验证在每次退避处停留和一次直达两分钟后的真实业务账。</returns>
    [Theory]
    [InlineData(60, 1)]
    [InlineData(2, 2)]
    [InlineData(7, 1)]
    public async Task R01_RetryIsIndependentOfHostSteps(int hold, int sold)
    {
        foreach (bool split in new[] { true, false })
        {
            await using var w = await Setup(new(hold: hold), 1);
            Assert.True((await w.Submit(Create(1, "permit", Buy(), Buy("other")))).Accepted);
            await w.At();
            Assert.True(w.Status(1) is { Cursor: 1, Scheduling: "NeedsSchedule" });
            if (split)
                foreach (int second in new[] { 1, 3, 7 }) await w.At(0, second);
            await w.At(2);
            var bill = w.Read<Sales>("tickets.sales");
            Assert.Equal(800L * sold, bill.Charged);
            Assert.Equal(sold == 1 ? new long[] { 1 } : [1, 2], bill.Keys);
            Assert.Equal(sold, bill.Callbacks);
            Assert.Equal(sold, w.Status(1).Cursor);
            Assert.Equal(sold == 1 ? "Blocked" : "None", w.Status(1).Scheduling);
            Assert.Equal(sold == 1 ? "OperatorReview" : "Closed", w.Handoff(1).Next);
        }
    }

    /// <summary>R01 重试与授权过期共用边界，先后到期和同刻到期都不得多积分或漏补排。</summary>
    /// <param name="seconds">工作授权的有效秒数。</param>
    /// <returns>一次推进穿越所有重试和过期时刻。</returns>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task R01_ExpiryAndRetriesShareBoundaries(int seconds)
    {
        await using var w = await Start(
            [Allow("work", new Choice("code")) with { ExpiresAtTicks = Nine.Ticks + seconds * TimeSpan.TicksPerSecond },
             Allow("permit", new Choice("buy", "hall", 800)) with { MayInterrupt = true }],
            [Work.Action(), Tickets.Action], [new Work(), new Tickets(hold: 60)], pending: 1);
        Assert.True((await w.Submit(Create(1, "work", Step("code")))).Accepted);
        await w.At();
        Assert.True((await w.Submit(Create(2, "permit", Buy(), Buy("other")))).Accepted);
        await w.At(2);
        Assert.Equal(80L * seconds * TimeSpan.TicksPerSecond, w.Read<WorkStats>("work.stats").WeightedTicks);
        Assert.Equal("DecisionDenied", w.Status(1).ResourceBlock);
        Assert.Equal("Blocked", w.Status(2).Scheduling);
        Assert.Equal("OperatorReview", w.Handoff(2).Next);
        Assert.Equal(800L, w.Read<Sales>("tickets.sales").Charged);
    }

    /// <summary>未知回执只有同键证据才能推进，缺证据时保留键且不重扣。</summary>
    /// <param name="proof">能否查回成交证据。</param>
    /// <returns>等待独立核对和后续长推进。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task T18_UnknownUsesOriginalKey(bool proof)
    {
        await using var w = await Setup(new(unknown: true, proof: proof));
        var request = Create(1, "permit", Buy());
        var accepted = await w.Submit(request);
        await w.At();
        var p = w.Status(1);
        Assert.Equal(proof ? "Completed" : "Unconfirmed", p.Reason);
        Assert.Equal(proof ? "Closed" : "Reconcile", w.Handoff(1).Next);
        if (proof) Assert.Equal(p.OperationKey, w.Handoff(1).Last?.OperationKey);
        else Assert.Null(w.Handoff(1).Last);
        Assert.Equal(accepted, await w.Submit(request));
        Assert.False((await w.Command(2, 1, Control.Resume)).Accepted);
        await w.At(30);
        var sales = w.Read<Sales>("tickets.sales");
        Assert.Equal(p.OperationKey, Assert.Single(sales.Keys));
        Assert.Equal(800, sales.Charged);
        Assert.Equal(1, w.Read<int>("auth.count"));
    }

    /// <summary>异构动作通过配置接入，拒绝数字字符串和重复嵌套字段，真实结果读取深层编号。</summary>
    /// <returns>等待真实业务命令成功。</returns>
    [Fact]
    public async Task T19_IndependentNestedProvider()
    {
        await using var w = await Setup(new());
        foreach (var input in new[] { """{"venue":"hall","detail":{"zone":"A","count":"1"}}""",
            """{"venue":"hall","detail":{"zone":"A","count":1,"count":2}}""" })
            Assert.Equal("InvalidInput", (await w.Submit(Create(1, "permit", Step("buy", input)))).Code);
        Assert.True((await w.Submit(Create(1, "permit", Buy()))).Accepted);
        await w.At();
        Assert.True(w.Status(1) is { ReceiptRef: "N1", ResultCode: "Sold", Phase: Phase.Closed });
    }
}
