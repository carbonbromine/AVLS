// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：用真实正区间、嵌套拒绝与掉线消费验证 A04 及 A07 的可核验行动历史。
// ============================================================================

using System.Text;
using Avls.Framework;
using Xunit.Abstractions;
using static Avls.Life.Activity.Tests.World;

namespace Avls.Life.Activity.Tests;

/// <summary>仅从受限读者和原业务投影核对参与、中断、补读与窗口容量。</summary>
/// <param name="output">记录真实编码字节数及逻辑轨迹。</param>
public sealed class FeedbackTests(ITestOutputHelper output)
{
    private static FeedbackWindow Peek(World w) => w.Read<FeedbackWindow>("observer.peek");
    private static Task<FeedbackPage> Consume(World w, int limit) =>
        w.Execute<FeedbackPage>("observer.consume", new { limit, rollback = false });

    /// <summary>O01 首尾进展相同，延迟读取时仍能区分中断与连续工作。</summary>
    /// <param name="interrupt">是否在第一至第三分钟失去投入。</param>
    /// <param name="split">是否在每个投入区间内额外切段。</param>
    /// <returns>比较发生时间、记录时间、会话、授权次数和实际积分。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WorkIntervals(bool interrupt, bool split)
    {
        await using var w = await Start([Allow("work", new Choice("code"))], [Work.Action()],
            [new Work(), new FeedbackProbe()], feedback: new("observer", ["code"]));
        Assert.True((await w.Submit(Create(1, "work", Step("code")))).Accepted);
        await w.At();
        var start = w.Status(1);
        if (split) await w.At(0, 30);
        await w.At(1);
        if (interrupt) await w.Run("health.set", new { value = Full with { Points = 20 } });
        if (split) await w.At(2);
        await w.At(3);
        if (interrupt) await w.Run("health.set", new { value = Full });
        if (split) await w.At(3, 30);
        await w.At(4);
        Assert.Equal(start, w.Status(1));
        var work = w.Read<WorkStats>("work.stats");
        Assert.Equal((interrupt ? 160 : 320) * TimeSpan.TicksPerMinute, work.WeightedTicks);
        Assert.Equal("W3", Assert.Single(work.Grants).SessionId);
        Assert.Equal(1, work.Starts);
        Assert.Equal(1, w.Read<int>("auth.count"));
        var facts = (await Consume(w, 8)).Items;
        Assert.Equal(interrupt ? new[] { "Started", "Interrupted", "Resumed" } : ["Started"],
            facts.Select(f => f.Kind));
        Assert.Equal((interrupt ? new[] { 0, 1, 3 } : [0]).Select(m => Nine.Ticks + m * TimeSpan.TicksPerMinute),
            facts.Select(f => f.OccurredAtTicks));
        Assert.All(facts, f => Assert.True(f.RecordedAtTicks > f.OccurredAtTicks && f.OperationKey == start.OperationKey));
        if (interrupt) Assert.Equal(Nine.Ticks + (split ? 2 : 3) * TimeSpan.TicksPerMinute, facts[1].RecordedAtTicks);
        output.WriteLine($"split={split} weighted={work.WeightedTicks} " +
            string.Join(" ", facts.Select(f => $"{f.Kind}@{f.OccurredAtTicks}/{f.RecordedAtTicks}")));
    }

    /// <summary>O02 同刻恢复和失败试占均不可见，真实五秒饮水对应真实中断。</summary>
    /// <param name="swallow">饮水同根是否保留吞咽能力。</param>
    /// <returns>核对已开立但未获得投入的会话不会被记为已参与。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RealInterruptionOnly(bool swallow)
    {
        await using var w = await Start([Allow("work", new Choice("code")),
            Allow("drink", new Choice("sip")) with { MayInterrupt = true }],
            [Work.Action(), Drink.Action], [new Work(), new Drink(true), new FeedbackProbe()],
            onDisable: Full with { Swallow = swallow }, feedback: new("observer", ["code", "sip"]));
        await w.Submit(Create(1, "work", Step("code")));
        await w.At(1);
        Assert.True((await w.Command(2, 1, Control.Pause)).Accepted);
        Assert.True((await w.Command(3, 1, Control.Resume)).Accepted);
        await w.At(2);
        Assert.Single(Peek(w).Items);
        await w.Submit(Create(4, "drink", Step("sip")));
        await w.At(3);
        var facts = Peek(w).Items;
        Assert.Equal(swallow ? new[] { "Started", "Interrupted", "Started", "Completed", "Resumed" } : ["Started"],
            facts.Select(x => x.Kind));
        if (swallow)
        {
            Assert.Equal(5 * TimeSpan.TicksPerSecond, facts[4].OccurredAtTicks - facts[1].OccurredAtTicks);
            Assert.Equal(2, facts[2].ActivityId);
        }
    }

    /// <summary>O03 内层会话重复通知，外层成功或拒绝，不覆盖内层写入或泄漏未提交记录。</summary>
    /// <param name="reject">是否在已发布内层证据之后拒绝外根。</param>
    /// <returns>查看同一时刻两次独立根的序号及结果。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NestedAppend(bool reject)
    {
        await using var w = await Start([Allow("both", new Choice("open"), new Choice("trigger"))],
            [Nested.Open, Nested.Trigger], [new Nested(reject), new FeedbackProbe()],
            feedback: new("observer", ["open", "trigger"]));
        await w.Submit(Create(1, "both", Step("open")));
        await w.At();
        var before = w.Handoff(1);
        Assert.Equal("Accepted", before.Last?.Stage);
        await w.Submit(Create(2, "both", Step("trigger")));
        await w.At(1);
        var window = Peek(w);
        if (reject)
        {
            Assert.Equal(before, w.Handoff(1));
            Assert.Equal("Reconcile", w.Handoff(2).Next);
            Assert.Equal(1, window.HighWater);
            Assert.Equal("Accepted", Assert.Single(window.Items).Kind);
        }
        else
        {
            Assert.Equal(3, window.HighWater);
            Assert.True(window.Items is [{ Kind: "Accepted", OperationKey: 1 },
                { Kind: "Completed", OperationKey: 1 }, { Kind: "Done", OperationKey: 2 }]);
        }
    }

    /// <summary>O04 预接后提醒仍指向建门尝试，已经满足的条件取消旧提醒。</summary>
    /// <param name="early">事实是否早于首次提醒。</param>
    /// <returns>验证提醒次数与未公开动作不占用序号。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReminderOrigin(bool early)
    {
        await using var w = await Start([Allow("plan", new Choice("register", "S19", 500), new Choice("quote", "hospital"))],
            [Hospital.Action, Travel.QuoteAction], [new Hospital(false), new Travel(), new PublishedFacts(), new FeedbackProbe()],
            [new("facts", ["ReplySeen"])], feedback: new("observer", ["register"]));
        var request = Create(1, "plan", Step("register", """{"slotId":"S19"}""", "original")) with
            { Stop = new(StopKind.WaitFact, "facts", "ReplySeen", "A", Nine.Ticks + TimeSpan.TicksPerMinute) };
        Assert.True((await w.Since(request, 2)).Accepted);
        await w.At();
        Assert.True((await w.Submit(new(2, 1, w.Status(1).Revision, Change.Append, "plan",
            [Step("quote", """{"destination":"hospital"}""", "later")], new(StopKind.Complete)))).Accepted);
        if (!early) await w.At(1);
        for (int i = 0; i < 2; i++) await w.Run("facts.publish", new { subject = "A", actual = 2L, sent = 2L });
        await w.At(2);
        Assert.Equal(2, w.Status(1).Cursor);
        Assert.Equal(early ? 1 : 2, Peek(w).HighWater);
        Assert.All(Peek(w).Items, f => Assert.True(f is { StepId: "original", OperationKey: 1 }));
        if (!early) Assert.Equal("Reminder", Peek(w).Items[1].Kind);
    }

    /// <summary>O05 真实写满、回收活动槽、掉线缺口、分页消费、拒绝回滚与字节边界。</summary>
    /// <returns>检查最大合法窗口经 Framework 序列化并可再次解码。</returns>
    [Fact]
    public async Task BoundedWindowAndConsumption()
    {
        var action = new string('A', 48);
        var binding = ActionBinding.For<Registration, Registered>(new(action, "hospital.register",
            [new("instant", 0, 0)], [new("Booked", Effect.Done)], TargetField: "slotId", FeeField: "maxFeeFen",
            IdPath: "registrationId"));
        await using var w = await Start([Allow("plan", new Choice(action, "S19", 500)) with { Remaining = 100 }],
            [binding], [new Hospital(false), new FeedbackProbe()], feedback: new("observer", [action]));
        Assert.True(await w.Execute<bool>("observer.isolation"));
        Assert.True(Peek(w) is { HighWater: 0, FirstRetained: 1, Items.Length: 0 });
        Assert.Equal("InvalidCursor", Peek(w).ReadAfter(1, 1).Status);
        Assert.Equal("InvalidCursor", Peek(w).ReadAfter(-1, 1).Status);
        for (int i = 1; i <= 17; i++)
        {
            var steps = Enumerable.Range(1, 4).Select(n => Step(action, """{"slotId":"S19"}""",
                n.ToString().PadLeft(48, 's'))).ToArray();
            Assert.True((await w.Submit(Create(i, "plan", steps))).Accepted);
            await w.At();
        }
        var window = Peek(w);
        Assert.True(window is { FirstRetained: 5, HighWater: 68, Items.Length: 64 });
        Assert.Equal(2, window.Items[0].ActivityId);
        Assert.Equal(17, window.Items[^1].ActivityId);
        Assert.Equal("Hidden", w.Status(1).Reason);
        Assert.Equal("Gap", (await Consume(w, 7)).Status);
        Assert.Equal(new Cursor(4, 1, 4), w.Read<Cursor>("observer.cursor"));
        var rejected = await w.Client.ExecuteAsync(new("observer.consume"), new { limit = 7, rollback = true });
        Assert.Equal(CallStatus.Rejected, rejected.Status);
        Assert.Equal(new Cursor(4, 1, 4), w.Read<Cursor>("observer.cursor"));
        Assert.Equal(window.Items.Take(7), (await Consume(w, 7)).Items);
        Assert.Equal(57, (await Consume(w, 64)).Items.Length);
        Assert.Empty((await Consume(w, 64)).Items);
        Assert.Equal(new Cursor(68, 1, 4, 64), w.Read<Cursor>("observer.cursor"));
        foreach (var name in new[] { "observer.maximum", "observer.outcome" })
        {
            var value = w.Client.Query(new(name)).Result;
            if (name == "observer.maximum") Assert.Equal(64, value.ReadAs<FeedbackWindow>().Items.Length);
            else Assert.Equal(48, value.ReadAs<OutcomeView>().StepId.Length);
            int bytes = Encoding.UTF8.GetByteCount(value.GetRawText());
            output.WriteLine($"{name} bytes={bytes}");
            Assert.InRange(bytes, 1, name == "observer.maximum" ? 24 * 1024 : 384);
        }
    }

    /// <summary>核对未知回执时，只有原键获证后才发布一次确认，不能根据扣款猜测成交。</summary>
    /// <param name="proof">票务方能否查证原尝试。</param>
    /// <returns>等待原键核对以及相同请求重放。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedOnlyWithProof(bool proof)
    {
        await using var w = await Start([Allow("permit", new Choice("buy", "hall", 800))],
            [Tickets.Action], [new Tickets(unknown: true, proof: proof), new FeedbackProbe()],
            feedback: new("observer", ["buy"]));
        var request = Create(1, "permit", Step("buy", """{"venue":"hall","detail":{"zone":"A","count":1}}"""));
        var first = await w.Submit(request);
        Assert.True(first.Accepted);
        await w.At(1);
        Assert.Equal(first, await w.Submit(request));
        var sale = w.Read<Sales>("tickets.sales");
        Assert.Equal(800, sale.Charged);
        long key = Assert.Single(sale.Keys);
        if (proof)
        {
            var fact = Assert.Single(Peek(w).Items);
            Assert.Equal("ConfirmedDone", fact.Kind);
            Assert.Equal(key, fact.OperationKey);
        }
        else Assert.Empty(Peek(w).Items);
    }

    /// <summary>零点正式投入也能形成参与证据。多活动同刻变化按完整编号排序，暂停保留原键。</summary>
    /// <returns>验证正区间和同刻控制的区别。</returns>
    [Fact]
    public async Task ZeroPointGrantsAndPausedSessions()
    {
        var action = ActionBinding.For<StartInput, Started>(new("listen", "work.start",
            [new("listen", 0, 0, Awake: true)], [new("Started", Effect.Running)], IdPath: "sessionId"));
        await using var w = await Start([Allow("pass", new Choice("listen"))],
            [action], [new Work(), new FeedbackProbe()], feedback: new("observer", ["listen"]));
        await w.Run("health.set", new { value = Full with { Points = 0 } });
        for (int id = 1; id <= 2; id++) Assert.True((await w.Submit(Create(id, "pass", Step("listen")))).Accepted);
        await w.At(1);
        Assert.Equal(2, w.Read<WorkStats>("work.stats").Grants.Length);
        Assert.True((await w.Command(3, 2, Control.Pause)).Accepted);
        Assert.True((await w.Command(4, 1, Control.Pause)).Accepted);
        await w.At(2);
        Assert.True((await w.Command(5, 2, Control.Resume)).Accepted);
        Assert.True((await w.Command(6, 1, Control.Resume)).Accepted);
        await w.At(3);
        var items = Peek(w).Items;
        Assert.Equal([1L, 2L, 1L, 2L, 1L, 2L], items.Select(f => f.ActivityId));
        Assert.Equal(["Started", "Started", "Interrupted", "Interrupted", "Resumed", "Resumed"],
            items.Select(f => f.Kind));
        Assert.All(items, f => Assert.Equal(f.ActivityId, f.OperationKey));
        Assert.Equal(2, w.Read<int>("auth.count"));
    }

    /// <summary>O06 无配置没有状态读权，读者不能兼任控制者或观察未知动作。</summary>
    [Fact]
    public void FeedbackIsOptIn()
    {
        Assert.Throws<InvalidOperationException>(() => Builder([], [], [new FeedbackProbe()]).Build());
        var denied = Assert.Throws<InvalidOperationException>(() =>
            Builder([], [Work.Action()], [new Work(), new FeedbackProbe(), new Outsider(feedback: true)],
                feedback: new("observer", ["code"])).Build());
        Assert.Contains("状态读授权", denied.Message);
        Assert.Throws<ArgumentException>(() => Builder([], [Work.Action()], [new Work()],
            feedback: new("dm", ["code"])));
        Assert.Throws<ArgumentException>(() => Builder([], [Work.Action()], [new Work()],
            feedback: new("observer", ["unknown"])));
    }
}
