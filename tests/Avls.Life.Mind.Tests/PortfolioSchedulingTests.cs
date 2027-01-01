// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：验证组合调度、交错结束、独立语义建议和跨次暂停对真实计划的影响。
// ============================================================================

using Avls.Framework;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using static Avls.Life.Mind.Tests.PortfolioRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>调度只提供有时限的预期。个人表态、原尝试和提供者结算要分别检验。</summary>
public sealed class PortfolioSchedulingTests
{
    /// <summary>两个选择分别都来得及，按原综合顺序的首项却将无余量。应在第三项前台工作中提前复核。</summary>
    /// <param name="pause">是否愿意再搁下一项。</param>
    /// <returns>提醒与个人偏好独立。任何答案都不能自动恢复另一项。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JointDeadlineWakesBeforeEitherIndividualReminder(bool pause)
    {
        await using var r = await Start([4, 4, 20], drives: [30, 96, 70], remind: 60);
        var a = await r.Park(0);
        var b = await r.Park(1);
        await r.Begin(2);
        var planned = Assert.IsType<PortfolioDecision>(r.Group().Last);
        Assert.Equal([b.OperationKey, a.OperationKey], planned.Order.Select(x => x.OperationKey));
        Assert.Equal(498 * Second, planned.LatestFirst);
        Assert.Equal(466 * Second, planned.ReviewAt);
        Assert.All(planned.Ranked, x => Assert.True(x.Work.Due > planned.ReviewAt));
        long foreground = r.Review.OperationKey;
        var next = WatchRig.Next(r);
        Assert.Equal("Schedule", next.Cause);
        Assert.Equal(planned.ReviewAt, next.At);
        await r.At(next.At!.Value - 1);
        Assert.Equal(0, (await r.Open()).Turn);
        await r.At(next.At.Value);
        var watch = await r.Open();
        Assert.True(watch.CanPause);
        Assert.Contains("先把手头的事做完", watch.Text);
        Assert.All(r.Group().Pending, x => Assert.Equal(0, x.Work.Reminders));
        Assert.Equal(CallStatus.Committed, await r.Say(watch.Turn, pause ? ActionChoice.Pause : ActionChoice.Continue));
        var vote = Assert.IsType<PortfolioDecision>(r.Group().Last);
        Assert.True(vote.Watching);
        Assert.Equal(2, vote.Reminded.Length);
        Assert.All(vote.Ranked, x => Assert.Equal("Schedule", x.Cue));
        Assert.Empty(Assert.IsType<TentativeStep[]>(vote.AfterCurrent));
        Assert.Equal(pause ? 3 : 2, r.Group().Pending.Length);
        Assert.Equal(pause ? "Paused" : "Continued", r.Review.Stage);
        Assert.Equal(foreground, r.Review.OperationKey);
        Assert.Empty(r.Book().Finished);
        if (!pause)
        {
            await r.Reconcile();
            Assert.Equal(496 * Second, WatchRig.Next(r).At);
        }
    }

    /// <summary>组合依据在下一轮之前已有一份被明确丢弃，不应要求处理旧时刻的虚假紧迫性。</summary>
    /// <returns>没有旧的组合唤醒，另外一项仍继续存在。</returns>
    [Fact]
    public async Task ADiscardedMemberCancelsTheOldJointWarning()
    {
        await using var r = await Start([4, 4], remind: 60);
        var first = await r.Park(0);
        await r.Park(1);
        var open = await r.Open();
        Assert.Equal(CallStatus.Committed, await r.Say(open.Turn, ActionChoice.DiscardFor(first.Phrase)));
        var planned = r.Group().Last!;
        Assert.NotNull(planned.ReviewAt);
        await r.At(planned.ReviewAt!.Value);
        Assert.NotEqual("Schedule", WatchRig.Next(r).Cause);
        var later = await r.Wait();
        Assert.Single(later.Order);
        Assert.Null(later.ReviewAt);
        Assert.Empty(r.Book().Finished);
    }

    /// <summary>另一个原任务可以在已接回工作完成的同一刻失效，两种结果都要交付且归属不得交换。</summary>
    /// <param name="divide">是否在边界前停一刻。</param>
    /// <returns>两条真实终态分别可查，只有前台完成有成功经历。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiryCannotEraseAResumedCompletion(bool divide)
    {
        await using var r = await Start([5, 4]);
        var a = await r.Park(0);
        var b = await r.Park(1);
        long finish = b.LatestStart + 1;
        await r.At(finish - a.Remaining);
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, a.Phrase));
        Assert.Equal("Resumed", r.Review.Stage);
        if (divide)
        {
            await r.At(finish - 1);
            Assert.Single(r.Group().Pending);
            Assert.Empty(r.Book().Finished);
        }
        await r.At(finish);
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Equal(a.OperationKey, Assert.Single(r.Book().Finished).OperationKey);
        Assert.Empty(r.Group().Pending);
        var ending = r.Group().Recent.Where(x => x.At == finish).ToArray();
        Assert.Equal(b.OperationKey, Assert.Single(ending, x => x.Stage == "Expired").OperationKey);
        Assert.Equal(a.OperationKey, Assert.Single(ending, x => x.Stage == "Completed").OperationKey);
        var news = await r.Open();
        Assert.Contains("我错过了接着做的时间", news.Text);
        Assert.Contains("我做完了", news.Text);
        Assert.Equal(a.FromTurn, r.Agenda.Update!.FromTurn);
        Assert.Equal(1, Assert.Single(r.Purpose.Experience).Successes);
    }

    /// <summary>本人另行确认指向真正看见的一项。解释期间的过期使旧窗口关闭，不能改指仍在的另一项。</summary>
    /// <param name="expire">是否在解释后跨过较早截止点。</param>
    /// <returns>没有一次解释可以代替新的本人确认。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReinterpretingOneResumeCannotSelectItsNeighbour(bool expire)
    {
        await using var r = await Start([10, 2], semantic: true);
        var a = await r.Park(0, semantic: true);
        var b = await r.Park(1, semantic: true);
        var old = await r.Open();
        int pick = Array.IndexOf(r.Desk.Choices, b.Phrase) + 1;
        Assert.True(pick > 0);
        Assert.Equal(CallStatus.Committed, await r.Say(old.Turn, "我还想接着做第二项。"));
        Assert.Equal(CallStatus.Committed, await r.Resolve(r.Request, "now", pick));
        Assert.Equal("Proposed", r.Review.Stage);
        Assert.Equal(2, r.Group().Pending.Length);
        await r.At(r.App.Now.Ticks + 2 * Second);
        var confirm = await r.Open();
        Assert.True(confirm.Verifying, confirm.Text);
        Assert.Equal(CallStatus.Rejected, await r.Say(confirm.Turn, ActionChoice.DiscardFor(a.Phrase)));
        if (expire)
        {
            await r.At(b.LatestStart + 1);
            await r.Reconcile();
            Assert.Equal(CallStatus.Rejected, await r.Say(confirm.Turn, "确认这样做"));
            Assert.False((await r.Open()).Verifying);
            Assert.Equal("Expired", r.Group().Recent[^1].Stage);
        }
        else
        {
            Assert.Equal(CallStatus.Committed, await r.Say(confirm.Turn, "确认这样做"));
            Assert.Equal("Resumed", r.Review.Stage);
            Assert.Equal(b.OperationKey, r.Review.OperationKey);
        }
        Assert.Equal(a.OperationKey, Assert.Single(r.Group().Pending).Work.OperationKey);
        Assert.Empty(r.Book().Finished);
    }
}
