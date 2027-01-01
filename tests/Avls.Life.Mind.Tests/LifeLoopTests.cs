// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：验证单角色自主运行的在办门控、真实交接、服务失败、额度续跑与并发关闭。
// ============================================================================

using Avls.Framework;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Mind;

namespace Avls.Life.Mind.Tests;

/// <summary>不依赖具体职业、物件、角色提示或模型输出习惯的驱动反例。</summary>
public sealed class LifeLoopTests
{
    /// <summary>未知结果保留原键并停机。明确失败和完成各只交付一条与证据一致的反馈。</summary>
    /// <param name="code">探针的真实业务回执。</param>
    /// <param name="stage">期望核对阶段。</param>
    /// <returns>重复驱动后也只有同一次真实尝试。</returns>
    [Theory]
    [InlineData("OK", "Completed")]
    [InlineData("No", "Declined")]
    [InlineData("Unknown", "Unconfirmed")]
    public async Task SingleAttemptAndTrustedResult(string code, string stage)
    {
        await using var r = await Rig.Start(code);
        await r.Send(Rig.Signal());
        var role = new Responses("碰一下");
        await using var s = new MindSession(r.App, role);
        var run = await s.RunUntilAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Admitted", run.Events[0].Latest.Stage);
        var check = Assert.Single(run.Events, e => e.Decision is null);
        Assert.Equal(TimeSpan.Zero, check.At);
        Assert.Equal(stage, check.Latest.Stage);
        Assert.True(check.Latest.OperationKey > 0);
        if (code == "Unknown")
        {
            Assert.Equal(LifeStop.ReviewRequired, run.Stop);
            Assert.Equal(TimeSpan.Zero, run.Now);
            Assert.Single(role.Heard);
            var revision = r.App.Revision;
            var again = await s.RunUntilAsync(TimeSpan.FromDays(1));
            Assert.Equal(LifeStop.ReviewRequired, again.Stop);
            Assert.Equal(revision, r.App.Revision);
            Assert.Empty(again.Events);
            Assert.Equal(check.Latest, again.Next!.Latest);
        }
        else
        {
            Assert.Equal(LifeStop.Horizon, run.Stop);
            Assert.Equal(2, role.Heard.Count);
            Assert.Equal(TimeSpan.FromSeconds(2), run.Events[^1].At);
            Assert.Contains(code == "OK" ? "我做完了" : "没能完成", role.Heard[^1]);
        }
        Assert.Equal(1, r.Count);
    }

    /// <summary>资源不足时释放未尝试安排，不把接纳或失败写成成功。</summary>
    /// <returns>只核对一次，允许角色在下一轮等待。</returns>
    [Fact]
    public async Task BlockedBeforeClaimHasNoEffect()
    {
        await using var r = await Rig.Start();
        await r.Driver.ExecuteAsync(new("probe.points"), new { amount = 0 });
        await r.Send(Rig.Signal());
        var role = new Responses("碰一下");
        await using var s = new MindSession(r.App, role);
        var run = await s.RunUntilAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(LifeStop.Horizon, run.Stop);
        var blocked = Assert.Single(run.Events, e => e.Latest.Stage == "Blocked");
        // Activity 排队时就会预留尝试键。键存在不能证明已占用决定，更不能证明业务动作开始。
        Assert.True(blocked.Latest.OperationKey > 0);
        Assert.Contains("还没有开始", role.Heard.Last());
        Assert.Equal(0, r.Count);
    }

    /// <summary>每段只给一个处理名额也能恢复同刻 FIFO、决定和交接，绝不重复消费原句。</summary>
    /// <returns>比较单步切分和整段运行的主观记录及终态。</returns>
    [Fact]
    public async Task OneStepSegmentsMatchWholeRun()
    {
        static async Task<LifeEvent[]> Collect(int budget)
        {
            await using var r = await Rig.Start();
            var at = TimeSpan.FromTicks(1923);
            var end = at + TimeSpan.FromSeconds(4);
            await AwakeningTests.Schedule(r, at, Rig.Signal());
            await AwakeningTests.Schedule(r, at, Rig.Signal("第二条。", "b", actionable: false));
            await using var s = new MindSession(r.App, new Responses("碰一下"));
            List<LifeEvent> all = [];
            for (int i = 0; i < 20; i++)
            {
                var run = await s.RunUntilAsync(end, maxSteps: budget);
                Assert.InRange(run.Steps, 0, budget);
                all.AddRange(run.Events);
                if (run.Stop == LifeStop.Horizon)
                {
                    Assert.Equal(end, run.Now);
                    Assert.Equal(1, r.Count);
                    return [.. all];
                }
                Assert.Equal(LifeStop.StepLimit, run.Stop);
                Assert.Equal(budget, run.Steps);
            }
            throw new InvalidOperationException("切分后未在有限处理步内推进。");
        }
        var whole = await Collect(64);
        Assert.Equal(3, whole.Length);
        Assert.Equal(whole, await Collect(1));
    }

    /// <summary>轮数限制停在下次思考需要发生的时点，未打开窗口。重建会话不重置思考间隔。</summary>
    /// <returns>核对间隔、轮号与单次成功经历。</returns>
    [Fact]
    public async Task TurnBudgetStopsBeforeAnotherWindow()
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal());
        var end = TimeSpan.FromSeconds(4);
        await using (var s = new MindSession(r.App, new Responses("碰一下")))
        {
            var first = await s.RunUntilAsync(end, maxTurns: 1);
            Assert.Equal(LifeStop.TurnLimit, first.Stop);
            Assert.Equal(TimeSpan.FromSeconds(2), first.Now);
            Assert.Equal("Completed", first.Next!.Latest.Stage);
            Assert.Equal("Feedback", first.Next.Cause);
            Assert.Equal(0, r.Seen.Turn);
        }
        await using var resumed = new MindSession(r.App, new Responses());
        var rest = await resumed.RunUntilAsync(end, maxTurns: 1);
        Assert.Equal(LifeStop.Horizon, rest.Stop);
        Assert.Equal(2, Assert.Single(rest.Events).Decision!.Turn);
        Assert.Equal(1, r.Count);
    }

    /// <summary>同刻硬阻塞不自动授额，受信恢复后只接受仍可核实的原工作结算。</summary>
    /// <param name="history">保留回执的容量。</param>
    /// <returns>旧证据不可查时不能把无在办工作当作成功。</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(256)]
    public async Task HardBudgetAndLostHistory(int history)
    {
        await using var r = await Rig.Start(budget: 2, history: history);
        await r.Send(Rig.Signal());
        var role = new Responses("碰一下");
        await using var s = new MindSession(r.App, role);
        var end = TimeSpan.FromSeconds(1);
        var first = await s.RunUntilAsync(end);
        Assert.Equal(LifeStop.Blocked, first.Stop);
        Assert.Equal(0, r.Count);
        Assert.NotNull(r.App.Blocked);
        Assert.Equal(LifeStop.Blocked, (await s.RunUntilAsync(end)).Stop);
        Assert.Equal(CallStatus.Succeeded, (await r.App.RecoverAsync(r.App.Blocked!, 16))?.Status);
        var next = await s.RunUntilAsync(end);
        Assert.Equal(history == 0 ? LifeStop.Incomplete : LifeStop.Horizon, next.Stop);
        if (history == 0)
        {
            Assert.Equal("Unsettled", next.Detail);
            await using var reconnected = new MindSession(r.App, role);
            Assert.Equal("Unsettled", (await reconnected.RunUntilAsync(end)).Detail);
        }
        Assert.Single(role.Heard);
        Assert.Equal(1, r.Count);
    }

    /// <summary>语义服务失败只停一次，继续时使用原窗口原话。焦点撤销后只清理失效原话。</summary>
    /// <param name="withdraw">是否在两次驱动之间撤回感知。</param>
    /// <returns>检查解释次数与真实尝试次数。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryOrDiscardTheSameDraft(bool withdraw)
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        int calls = 0;
        var role = new Responses("碰一下");
        var dm = new MeaningInterpreter((_, _, _) => Task.FromResult(++calls == 1 ? "{}" : """{"kind":"now","pick":1}"""));
        await using var s = new MindSession(r.App, role, dm);
        var run = await s.RunUntilAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(LifeStop.Incomplete, run.Stop);
        Assert.Equal("InvalidMeaning", run.Detail);
        Assert.Equal("碰一下", r.Request.Text);
        if (withdraw) await r.Send(new("a", 2, "", 0, 0, []));
        var next = await s.RunUntilAsync(run.Target);
        Assert.Equal(LifeStop.Horizon, next.Stop);
        Assert.Equal(withdraw ? "ExpiredDraft" : "Interpretation", next.Events[0].Cause);
        Assert.Equal(withdraw ? "Stale" : "Completed", r.Review.Stage);
        Assert.Equal(0, r.Request.Turn);
        Assert.Equal(withdraw ? 1 : 2, calls);
        Assert.Single(role.Heard);
        Assert.Equal(withdraw ? 0 : 1, r.Count);
    }

    /// <summary>一直拒绝表达时，单窗口两次上限保留。服务失败不会推进时间或合成等待决定。</summary>
    /// <returns>检查未消费原窗口和服务调用上限。</returns>
    [Fact]
    public async Task NoServiceRetryLoop()
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal());
        var role = new Responses("", "");
        await using var s = new MindSession(r.App, role);
        foreach (string cause in new[] { "InvalidReply", "InvalidReply", "Limited" })
        {
            var run = await s.RunUntilAsync(TimeSpan.FromDays(2));
            Assert.Equal(LifeStop.Incomplete, run.Stop);
            Assert.Equal(cause, run.Detail);
            Assert.Equal(1, run.Turns);
            Assert.Equal(TimeSpan.Zero, run.Now);
            Assert.Equal(1, r.Seen.Turn);
        }
        Assert.Equal(2, role.Heard.Count);
        Assert.Equal(0, r.Count);
    }
}
