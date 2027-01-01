// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：在真实的活动、分配与时钟上证明观察变化和决定如何行动是不同的权限。
// ============================================================================

using Avls.Framework;
using Avls.Life.Conductor;
using Avls.Life.Mind;
using static Avls.Life.Mind.Tests.WatchRig;

namespace Avls.Life.Mind.Tests;

/// <summary>复用同一提供者，不安装旧版的回报函数、比较规则或推理器。</summary>
public sealed class SubjectiveActivityTests
{
    private static MindProfile Perception => new MindProfile([new("a", "专注一件事", 100, 70)],
        [new("a", "probe", "a", 100, "stay", 60)]) { During = new(QuietSeconds: 5) };

    private static PersonalJournal Book(Rig r) => r.Driver.Query(new("lc.mind.journal")).Result.ReadAs<PersonalJournal>();

    private static async Task<WatchMoment> View(Rig r)
    {
        await Schedule(r, 60 * Second, Alternative());
        await using var session = new MindSession(r.App, new Responses());
        var run = await session.RunUntilAsync(TimeSpan.FromSeconds(60), 0);
        Assert.Equal(LifeStop.TurnLimit, run.Stop);
        var w = Assert.Single(run.Events, e => e.Watch is { Turn: > 0 }).Watch!;
        Assert.Equal(w.Turn, r.Seen.Turn);
        Assert.True(r.Seen.Watching);
        Assert.Null(r.Seen.Preference);
        Assert.Null(w.Current);
        Assert.Null(w.Best);
        Assert.Null(w.Pause);
        Assert.Equal(First, w.Progress!.Action);
        Assert.Equal(60 * Second, w.Pulse.Effective);
        Assert.Empty(r.Desk.Choices);
        Assert.Null(r.Desk.Basis);
        Assert.Equal(0, Book(r).Done);
        return w;
    }

    /// <summary>角色可以对完全相同的在办处境做出不同选择。进度依据实际投入而结算。</summary>
    /// <param name="choice">本人最后表态。</param>
    /// <returns>在原尝试上发生不同结果，不提前执行落在旁边的机会。</returns>
    [Theory]
    [InlineData(ActionChoice.Continue)]
    [InlineData(ActionChoice.Interrupt)]
    [InlineData(ActionChoice.Pause)]
    public async Task SameWindowDifferentDecisions(string choice)
    {
        await using var r = await Start(profile: Perception, personal: true, life: 1800 * Second, resumable: true);
        long operation = r.Review.OperationKey;
        var w = await View(r);
        Assert.Equal(960 * Second, w.Progress!.LatestStart);
        Assert.True(r.Seen.CanPause);
        Assert.Equal(CallStatus.Rejected, await r.Say(w.Turn, Other));
        Assert.Equal(CallStatus.Rejected, (await r.Driver.ExecuteAsync(new("lc.mind.stage_note"),
            new { turn = w.Turn, text = choice, note = new ThoughtNote("", "drop", "", []) })).Status);
        Assert.Equal(CallStatus.Committed, await r.Say(w.Turn, choice));
        Assert.Equal(CallStatus.Committed, await r.Say(w.Turn, choice));
        Assert.Equal(CallStatus.Rejected, await r.Say(w.Turn,
            choice == ActionChoice.Continue ? ActionChoice.Interrupt : ActionChoice.Continue));
        Assert.Equal(0, r.Count);
        Assert.Equal(0, Book(r).Done);
        if (choice == ActionChoice.Interrupt)
        {
            Assert.Equal("Stopped", r.Review.Stage);
            await r.At(300 * Second);
            await r.Open();
            Assert.Contains("没有做完", r.Desk.Basis);
            Assert.Equal(0, Book(r).Done);
            return;
        }
        int expected = 300;
        if (choice == ActionChoice.Pause)
        {
            Assert.Equal("Paused", r.Review.Stage);
            await r.At(62 * Second);
            Assert.Contains("搁下", (await r.Open()).Text);
            await r.Perform(Other);
            Assert.Equal(0, Book(r).Done);
            await r.At(100 * Second);
            var back = await r.Open();
            Assert.Contains("接着做", back.Text);
            Assert.Equal(CallStatus.Committed, await r.Say(back.Turn, First));
            Assert.Equal("Resumed", r.Review.Stage);
            expected += 40;
        }
        Assert.Equal(operation, r.Review.OperationKey);
        await r.Reconcile();
        await r.At(expected * Second - 1);
        await r.Reconcile();
        Assert.Equal("Running", r.Review.Stage);
        Assert.Equal(0, Book(r).Done);
        await r.At(expected * Second);
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Equal(1, Book(r).Done);
        Assert.Single(Book(r).Remaining);
    }

    /// <summary>两份真实进度可以由本人任选其一接回。第三份不能覆盖旧进度，先完成后项也不能倒填计划。</summary>
    /// <param name="first">本人首先接回的项目，用同一份原始计划验证两种顺序。</param>
    /// <param name="reverse">反向注册时仍然核对原尝试和实际投入。</param>
    /// <returns>每份进度仅结算一次，只有当时的匹配首步能推进个人计划。</returns>
    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task TwoHeldAttemptsCanReturnInEitherOrder(int first, bool reverse)
    {
        int[] minutes = [2, 3, 4];
        var profile = MindProfile.Baseline with { During = new(QuietSeconds: 4, Capacity: 2) };
        await using var r = await PortfolioRig.Start(minutes, reverse: reverse, perception: profile);
        string[] tasks = [PortfolioRig.Name(0), PortfolioRig.Name(1)];
        var start = await r.Open();
        var note = new ThoughtNote("", "start", "依次照看两份投入", tasks);
        Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("lc.mind.stage_note"),
            new { turn = start.Turn, text = tasks[0], note })).Status);
        long[] keys = new long[3];
        for (int i = 0; i < 3; i++)
        {
            await r.Begin(i);
            keys[i] = r.Review.OperationKey;
            await r.At(r.App.Now.Ticks + 10 * Second);
            Assert.True(await r.Send(new("alarm", r.App.Now.Ticks, "我突然听见一声响。", 98, Second, [])));
            var ask = await r.Open();
            Assert.True(ask.Watching);
            Assert.Null(ask.Preference);
            Assert.Equal(i < 2, ask.CanPause);
            if (i < 2)
            {
                Assert.Equal(CallStatus.Committed, await r.Say(ask.Turn, ActionChoice.Pause));
                Assert.Equal("Paused", r.Review.Stage);
            }
            else
            {
                Assert.Equal(CallStatus.Rejected, await r.Say(ask.Turn, ActionChoice.Pause));
                Assert.Equal(CallStatus.Committed, await r.Say(ask.Turn, ActionChoice.Interrupt));
                Assert.Equal("Stopped", r.Review.Stage);
            }
            await r.At(r.App.Now.Ticks + 2 * Second);
        }
        Assert.Equal(3, keys.Distinct().Count());
        Assert.Empty(r.Book().Finished);
        Assert.Equal(0, Book(r).Done);

        // 原计划为甲、乙。先完成乙时它是一次真实工作，但当时的计划首项仍是甲。
        int[] expectedSteps = first == 0 ? [1, 2] : [0, 1];
        foreach (var (index, expected) in new[] { first, 1 - first }.Zip(expectedSteps))
        {
            var next = await r.Open();
            Assert.Contains(tasks[index], r.Desk.Choices);
            Assert.Equal(CallStatus.Committed, await r.Say(next.Turn, tasks[index]));
            Assert.Equal("Resumed", r.Review.Stage);
            Assert.Equal(keys[index], r.Review.OperationKey);
            await r.Reconcile();
            long effort = minutes[index] * TimeSpan.TicksPerMinute;
            long end = r.App.Now.Ticks + effort - 10 * Second;
            await r.At(end - 1);
            Assert.DoesNotContain(r.Book().Finished, entry => entry.OperationKey == keys[index]);
            await r.At(end);
            await r.Reconcile();
            Assert.Equal("Completed", r.Review.Stage);
            var receipt = Assert.Single(r.Book().Finished, x => x.OperationKey == keys[index]);
            Assert.Equal(effort, receipt.Effort);
            Assert.Equal(end, receipt.At);
            Assert.Equal(expected, Book(r).Done);
        }
        Assert.Equal(2, r.Book().Finished.Length);
        Assert.Equal(tasks.Skip(expectedSteps[^1]), Book(r).Remaining);
        Assert.Null(Book(r).Outlook);
    }

    /// <summary>没有预先枚举的需要时，也能接收外界变化、主动中断并形成一次真实体验。</summary>
    /// <returns>无需写入规划、价值、领域语义或任何内在驱动。</returns>
    [Fact]
    public async Task AttentionDoesNotRequireAListOfGoals()
    {
        var profile = MindProfile.Baseline with { During = new() };
        await using var r = await Start(profile: profile);
        var observed = await View(r);
        Assert.Empty(r.Dynamics.Needs);
        Assert.Empty(Book(r).Goal);
        Assert.Equal(CallStatus.Committed, await r.Say(observed.Turn, ActionChoice.Interrupt));
        Assert.Equal("Stopped", r.Review.Stage);
        await r.At(62 * Second);
        await r.Open();
        Assert.NotNull(r.Desk.Basis);
        Assert.Empty(r.Dynamics.Needs);
        Assert.Null(Book(r).Outlook);
    }

    /// <summary>保存进度必须同时有来源承诺、足够时间和个人容量。提示或本人强烈要求均不能绕过。</summary>
    /// <param name="support">实际提供者是否支持。</param>
    /// <param name="capacity">个人还可挂起几项。</param>
    /// <param name="lifeSeconds">可选时长。</param>
    /// <returns>被拒绝后仍可在同一窗口选择其他合法操作。</returns>
    [Theory]
    [InlineData(false, 3, 1800)]
    [InlineData(true, 0, 1800)]
    [InlineData(true, 3, 900)]
    public async Task CannotPauseOnWordsAlone(bool support, int capacity, int lifeSeconds)
    {
        var profile = Perception with { During = new(Capacity: capacity) };
        await using var r = await Start(profile: profile, resumable: support, life: lifeSeconds * Second);
        var w = await View(r);
        Assert.Null(w.Progress!.LatestStart);
        Assert.False(r.Seen.CanPause);
        Assert.Equal(CallStatus.Rejected, await r.Say(w.Turn, ActionChoice.Pause));
        Assert.Equal("Running", r.Review.Stage);
        Assert.Equal(CallStatus.Committed, await r.Say(w.Turn, ActionChoice.Continue));
    }

    /// <summary>被动等待、缺少停止事务或当前模式禁止中断时，只能感受到变化。</summary>
    /// <param name="passive">是否被动。</param>
    /// <param name="interruptible">模式声明。</param>
    /// <param name="support">业务约束。</param>
    /// <returns>即使现在有强刺激也不能用一句话取消。</returns>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task PerceptionGrantsNoControl(bool passive, bool interruptible, bool support)
    {
        await using var r = await Start(passive, interruptible, support, profile: Perception);
        await Schedule(r, 12 * Second, Alternative());
        await using var session = new MindSession(r.App, new Responses());
        var run = await session.RunUntilAsync(TimeSpan.FromSeconds(20));
        var w = Assert.Single(run.Events, e => e.Watch is not null).Watch!;
        Assert.Equal(0, w.Turn);
        Assert.False(w.Pulse.CanInterrupt);
        Assert.Equal(0, r.Seen.Turn);
        Assert.Equal(CallStatus.Rejected, await r.Say(2, ActionChoice.Interrupt));
        await r.At(300 * Second);
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
    }
}
