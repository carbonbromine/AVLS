// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：用独立票务插件和异常回执检验 T16–T19 的整根拒绝、补排、只读核对和异构接入。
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
