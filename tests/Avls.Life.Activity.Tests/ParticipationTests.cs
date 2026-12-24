// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：验收 T06–T10、R02 和 R03 的抢占、恢复、同根降容及会话资格。
// ============================================================================

using static Avls.Life.Activity.Tests.World;

namespace Avls.Life.Activity.Tests;

/// <summary>从工作账、饮水账、获准向量和编排进展四个角度核查持续业务。</summary>
public sealed class ParticipationTests
{
    private static Task<World> Setup(bool interrupt = true, bool degrade = false, bool disable = false,
        TimeSpan? collapse = null, bool auto = true, long expiry = long.MaxValue) =>
        Start([Allow("work", new Choice("code")) with { MayDegrade = degrade, ExpiresAtTicks = expiry, Remaining = 1 },
            Allow("drink", new Choice("sip")) with { MayInterrupt = interrupt }],
            [Work.Action(auto), Drink.Action], [new Work(), new Drink(disable)], collapse: collapse);

    private static async Task StartWork(World w)
    {
        Assert.True((await w.Submit(Create(1, "work", Step("code")))).Accepted);
        await w.At();
        Assert.Equal(Phase.Running, w.Status(1).Phase);
        Assert.True(Assert.Single(Stats(w).Grants) is { Left: true, Right: true, Points: 80, SessionId: "W3" });
    }

    private static WorkStats Stats(World w) => w.Read<WorkStats>("work.stats");
    private static Water DrinkStats(World w) => w.Read<Water>("drink.stats");

    /// <summary>在饮水回调内改变一项硬条件。旧工作的两只手都仍合法，未跨过任何中断区间。</summary>
    /// <param name="resume">旧工作是否允许自动恢复。</param>
    /// <param name="straw">改用带屏幕的水机，屏幕失效时仍可使用固定吸管。</param>
    /// <param name="degrade">授权是否允许使用免手模式。</param>
    /// <returns>核对会话、原手部和五秒后的真实耗水量。</returns>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    public async Task A01_StartLosesHardCondition(bool resume, bool straw, bool degrade)
    {
        var action = straw ? ActionBinding.For<StartInput, Started>(new("sip", "drink.start",
            [new("machine", 5, 5, Hands.Left, Swallow: true, Screen: true),
             new("straw", 5, 5, Swallow: true)], [new("Started", Effect.Running)], 20, IdPath: "sessionId"))
            : Drink.Action;
        await using var w = await Start(
            [Allow("hands", new Choice("left"), new Choice("either")),
             Allow("drink", new Choice("sip")) with { MayInterrupt = true, MayDegrade = degrade }],
            [Work.HandAction("left", Hands.Left, -2, resume), Work.HandAction("either", Hands.Either, -1, resume), action],
            [new Work(), new Drink(disable: true)], onDisable: Full with { Screen = !straw, Swallow = straw });
        void CheckWork()
        {
            Assert.Collection(Stats(w).Grants,
                g => Assert.True(g is { SessionId: "W3", Points: 10, Left: true, Right: false }),
                g => Assert.True(g is { SessionId: "W4", Points: 10, Left: false, Right: true }));
            Assert.Equal(Phase.Running, w.Status(1).Phase);
            Assert.Equal(Phase.Running, w.Status(2).Phase);
            Assert.Equal(2, Stats(w).Starts);
        }
        Assert.True((await w.Submit(Create(1, "hands", Step("left")))).Accepted);
        Assert.True((await w.Submit(Create(2, "hands", Step("either")))).Accepted);
        await w.At();
        CheckWork();
        Assert.True((await w.Submit(Create(3, "drink", Step("sip")))).Accepted);
        await w.At();
        Assert.Equal(1, DrinkStats(w).Starts);
        var current = w.Read<Grant[]>("drink.grants");
        if (degrade) Assert.True(current is [{ Mode: "straw", Left: false, Right: false }]);
        else
        {
            Assert.Empty(current);
            Assert.Equal("HardCondition", w.Status(3).ResourceBlock);
        }
        CheckWork();
        await w.At(1);
        if (degrade) Assert.Equal("Completed", w.Status(3).Reason);
        else Assert.Equal("SessionFailed", w.Status(3).ResultCode);
        Assert.Equal(degrade ? 1 : 2, DrinkStats(w).Cups);
        CheckWork();
    }

    /// <summary>R03 关闭新启动入口后原会话仍可产出，撤销会话资格则同根清空投入。</summary>
    /// <returns>核对启动次数、每分钟的积分及重复启动的真实拒绝结果。</returns>
    [Fact]
    public async Task R03_StartAvailabilityOnlyGatesNewWork()
    {
        await using var w = await Start([Allow("work", new Choice("code"))],
            [Work.Action()], [new Work(exclusive: true)]);
        // 两项先在入口开放时等待资源，恢复容量后同根排入，只有第一项能真正开工。
        await w.Run("health.set", new { value = Disabled });
        Assert.True((await w.Submit(Create(1, "work", Step("code")))).Accepted);
        Assert.True((await w.Submit(Create(2, "work", Step("code")))).Accepted);
        await w.At();
        Assert.Equal("Resources", w.Status(1).Reason);
        Assert.Equal("Resources", w.Status(2).Reason);
        await w.Run("health.set", new { value = Full });
        await w.At(1);
        var first = Stats(w);
        Assert.Equal(1, first.Starts);
        Assert.Equal(Phase.Running, w.Status(1).Phase);
        Assert.Equal(80, Assert.Single(first.Grants).Points);
        Assert.Equal(80L * TimeSpan.TicksPerMinute, first.WeightedTicks);
        Assert.Equal("NotAvailable", w.Status(2).ResultCode);
        Assert.True(w.Handoff(2) is { Next: "RepairOrRecheck", Last.Stage: "Technical", Last.ReceiptRef: null });
        Assert.Equal("NotAvailable", (await w.Submit(Create(3, "work", Step("code")))).Code);

        await w.Run("work.invalidate");
        Assert.Empty(Stats(w).Grants);
        Assert.Equal("Session", w.Status(1).ResourceBlock);
        await w.At(2);
        Assert.Equal(first.WeightedTicks, Stats(w).WeightedTicks);
        Assert.Equal(1, Stats(w).Starts);
        Assert.Equal(1, w.Read<int>("auth.count"));
    }

    /// <summary>R02 试占中发生失能且启动失败，旧向量即使曾经合法也不能覆盖新容量。</summary>
    /// <returns>核对同根失能、业务拒绝和恢复容量后仍需确认的旧会话。</returns>
    [Fact]
    public async Task R02_DenialCannotRestoreDisabledHands()
    {
        await using var w = await Start([Allow("work", new Choice("code")),
            Allow("drink", new Choice("sip")) with { MayInterrupt = true }],
            [Work.Action(false), Drink.Action], [new Work(), new Drink(collapseBeforeStart: true)]);
        await StartWork(w);
        Assert.True((await w.Submit(Create(2, "drink", Step("sip")))).Accepted);
        await w.At();
        Assert.Equal("Busy", w.Status(2).ResultCode);
        Assert.Equal(0, DrinkStats(w).Starts);
        Assert.Empty(Stats(w).Grants);
        Assert.Equal("ConfirmResume", w.Status(1).Reason);
        await w.Run("health.set", new { value = Full });
        await w.At(1);
        Assert.Empty(Stats(w).Grants);
        Assert.Equal(0, Stats(w).WeightedTicks);
    }

    /// <summary>无许可时等待，有许可时中断五秒，恢复原会话且只扣一次水。</summary>
    /// <param name="interrupt">可信决定是否允许临时中断工作。</param>
    /// <returns>等待饮水业务的真实完成回调。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task T06_SipAndRestore(bool interrupt)
    {
        await using var w = await Setup(interrupt);
        await StartWork(w);
        await w.At(1);
        Assert.True((await w.Submit(Create(2, "drink", Step("sip")))).Accepted);
        await w.At(1);
        if (!interrupt)
        {
            Assert.Equal("Resources", w.Status(2).Reason);
            Assert.Equal("Hands", w.Status(2).ResourceBlock);
            Assert.Equal(0, DrinkStats(w).Starts);
            Assert.Single(Stats(w).Grants);
            Assert.True((await w.Command(3, 1, Control.Pause)).Accepted);
            await w.At(1);
        }
        Assert.Empty(Stats(w).Grants);
        Assert.Equal(Phase.Running, w.Status(2).Phase);
        Assert.True(Assert.Single(w.Read<Grant[]>("drink.grants")) is { Left: true, Right: false, Points: 5 });
        await w.At(1, 4);
        Assert.Equal(2, DrinkStats(w).Cups);
        await w.At(1, 5);
        Assert.Equal(Phase.Closed, w.Status(2).Phase);
        Assert.True(DrinkStats(w) is { Cups: 1, Starts: 1, OtherViewHidden: true });
        Assert.Equal(80 * TimeSpan.TicksPerMinute, Stats(w).WeightedTicks);
        if (!interrupt)
        {
            Assert.Equal(Phase.Paused, w.Status(1).Phase);
            Assert.True((await w.Command(4, 1, Control.Resume)).Accepted);
        }
        Assert.Equal("W3", Assert.Single(Stats(w).Grants).SessionId);
        await w.At(2, 5);
        Assert.Equal(160 * TimeSpan.TicksPerMinute, Stats(w).WeightedTicks);
        Assert.Equal(1, Stats(w).Starts);
        Assert.Equal(1, DrinkStats(w).Cups);
        Assert.Equal(2, w.Read<int>("auth.count"));
    }

    /// <summary>低于编码门槛时需要明确降级许可，撤销后容量恢复也不能继续。</summary>
    /// <param name="degrade">能否按次选模式阅读。</param>
    /// <returns>等待授权和容量变更结算。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task T07_DegradeAndRevoke(bool degrade)
    {
        await using var w = await Setup(degrade: degrade);
        await StartWork(w);
        long revision = w.Status(1).Revision;
        await w.Run("health.set", new { value = Full with { Points = 60 } });
        await w.At(1);
        Assert.Equal(60 * TimeSpan.TicksPerMinute, Stats(w).WeightedTicks);
        await w.Run("health.set", new { value = Full with { Points = 40 } });
        if (degrade) Assert.Equal("read", Assert.Single(Stats(w).Grants).Mode);
        else Assert.Empty(Stats(w).Grants);
        await w.At(2);
        Assert.Equal(60 * TimeSpan.TicksPerMinute, Stats(w).WeightedTicks);
        await w.Run("health.set", new { value = Full with { Points = 20 } });
        Assert.Empty(Stats(w).Grants);
        Assert.Equal(revision, w.Status(1).Revision);
        Assert.Equal("Cognition", w.Status(1).ResourceBlock);
        await w.Run("auth.revoke", new { id = "work" });
        await w.Run("health.set", new { value = Full });
        Assert.Empty(Stats(w).Grants);
        Assert.Equal("DecisionDenied", w.Status(1).ResourceBlock);
    }

    /// <summary>整段和分段推进都只在失能之前产出四分钟。</summary>
    /// <param name="split">是否显式停在三分钟、四分钟。</param>
    /// <returns>等待推进到九点十分。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task T08_ExactFourMinutes(bool split)
    {
        await using var w = await Setup(collapse: Nine + TimeSpan.FromMinutes(4));
        await StartWork(w);
        if (split)
        {
            await w.At(3);
            await w.At(4);
            Assert.Empty(Stats(w).Grants);
        }
        await w.At(10);
        Assert.Equal(4 * 80 * TimeSpan.TicksPerMinute, Stats(w).WeightedTicks);
        Assert.Empty(Stats(w).Grants);
        Assert.Equal(Phase.Waiting, w.Status(1).Phase);
        Assert.Equal("HardCondition", w.Status(1).ResourceBlock);
    }

    /// <summary>普通写入与饮水中的嵌套降容立即生效，饮水定时器不得把中止算作成功。</summary>
    /// <param name="nested">是否在饮水启动帧内降容。</param>
    /// <returns>等待嵌套调用和业务收尾。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task T09_SameRootDisability(bool nested)
    {
        await using var w = await Setup(disable: nested);
        await StartWork(w);
        Assert.True((await w.Submit(Create(2, "drink", Step("sip")))).Accepted);
        await w.At();
        if (!nested)
        {
            await w.At(0, 2);
            await w.Run("health.set", new { value = Disabled });
        }
        Assert.Empty(Stats(w).Grants);
        Assert.Empty(w.Read<Grant[]>("drink.grants"));
        await w.At(0, 5);
        Assert.Equal(2, DrinkStats(w).Cups);
        Assert.Equal("SessionFailed", w.Status(2).ResultCode);
        Assert.Equal(0, Stats(w).WeightedTicks);
    }

    /// <summary>授权失效应切到精确边界，需重新确认的会话不能自行恢复。</summary>
    /// <returns>等待失效预测和独立容量变更。</returns>
    [Fact]
    public async Task T09_ExpiryAndManualResume()
    {
        await using var w = await Setup(expiry: Nine.Ticks + TimeSpan.TicksPerMinute);
        await StartWork(w);
        await w.At(5);
        Assert.Equal(80 * TimeSpan.TicksPerMinute, Stats(w).WeightedTicks);
        await using var other = await Setup(auto: false);
        await StartWork(other);
        await other.Run("health.set", new { value = Disabled });
        await other.Run("health.set", new { value = Full });
        Assert.Equal(Phase.Paused, other.Status(1).Phase);
        Assert.True((await other.Command(2, 1, Control.Resume)).Accepted);
        Assert.Equal(Phase.Running, other.Status(1).Phase);
    }

    /// <summary>反转动作和提交顺序，不同优先级仍产生同样手部向量。两个实例独立降容。</summary>
    /// <returns>等待两个独立手动时钟分别结算。</returns>
    [Fact]
    public async Task T10_StableHandsAndIsolation()
    {
        static ActionBinding Side(string name, Hands hands, int priority) =>
            ActionBinding.For<StartInput, Started>(new(name, "work.start", [new(name, 20, 40, hands)],
                [new("Started", Effect.Running)], priority, IdPath: "sessionId"));
        var actions = new[] { Side("left", Hands.Left, 30), Side("right", Hands.Right, 20), Side("both", Hands.Both, 1) };
        var permit = Allow("hands", new Choice("left"), new Choice("right"), new Choice("both"))
            with { MayInterrupt = true };
        await using var first = await Start([permit], actions, [new Work()]);
        await using var second = await Start([permit], [.. actions.Reverse()], [new Work()]);
        foreach (var world in new[] { first, second })
        {
            await world.Run("health.set", new { value = Full with { Points = 60 } });
            Assert.True((await world.Submit(Create(1, "hands", Step(world == first ? "left" : "right")))).Accepted);
            Assert.True((await world.Submit(Create(2, "hands", Step(world == first ? "right" : "left")))).Accepted);
            Assert.True((await world.Submit(Create(3, "hands", Step("both")))).Accepted);
            await world.At();
            var grants = Stats(world).Grants.OrderBy(x => x.Mode, StringComparer.Ordinal).ToArray();
            Assert.True(grants is [{ Points: 40, Left: true, Right: false }, { Points: 20, Left: false, Right: true }]);
            Assert.Equal("Resources", world.Status(3).Reason);
            Assert.Equal(2, Stats(world).Starts);
        }
        await first.Run("health.set", new { value = Disabled });
        Assert.Empty(Stats(first).Grants);
        Assert.Equal(2, Stats(second).Grants.Length);
        Assert.Throws<ArgumentException>(() => Side("bad", (Hands)99, 0));
        Assert.Throws<ArgumentException>(() => ActionBinding.For<StartInput, Started>(
            new("bad", "work.start", [new("bad", 50, 10)], [new("Started", Effect.Done)])));
    }

    /// <summary>高优先级新会话未获抢占权，临时右手投入转正后不能挤走原左手。</summary>
    /// <returns>等待临时分配、正式分配和正边界复核。</returns>
    [Fact]
    public async Task T10_EitherHandCannotStealOnRebalance()
    {
        await using var w = await Start([Allow("hands", new Choice("left"), new Choice("either"))],
            [Work.HandAction("left", Hands.Left, 1), Work.HandAction("either", Hands.Either, 2)], [new Work()]);
        await w.Submit(Create(1, "hands", Step("left")));
        await w.Submit(Create(2, "hands", Step("either")));
        await w.At(1);
        Assert.True(Stats(w).Grants is [{ Mode: "left", Left: true }, { Mode: "either", Right: true }]);
    }
}
