// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：在真实多项投入上核验顺序重排、原键归属、容量上界、明确放弃和独立到期。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Projects;
using static Avls.Life.Mind.Tests.PortfolioRig;

namespace Avls.Life.Mind.Tests;

/// <summary>多项投入可以并存，但任何时刻只能亲自做其中一项。</summary>
public sealed class PortfolioTests
{
    /// <summary>主动选择另一项先完成，原项仍保留原键。离开的时间和第二份工作都不能借给第一份。</summary>
    /// <param name="reverse">反转插件安装和项目清单。</param>
    /// <param name="first">本人选择先接回哪一项。</param>
    /// <returns>两次独立接回、两次最后刻度核验和各自的真实学习结果。</returns>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task TwoOriginalEffortsStaySeparate(bool reverse, int first)
    {
        await using var r = await Start([4, 3], reverse: reverse);
        var inputs = new[] { await r.Park(0), await r.Park(1, 12) };
        Assert.Equal(2, r.Group().Pending.Length);
        Assert.Empty(r.Book().Finished);
        Assert.NotEqual(inputs[0].OperationKey, inputs[1].OperationKey);
        int count = 0;
        foreach (int id in new[] { first, 1 - first })
        {
            var item = inputs[id];
            var open = await r.Open();
            Assert.Contains(ActionChoice.DiscardFor(item.Phrase), open.Text);
            Assert.Equal(CallStatus.Committed, await r.Say(open.Turn, item.Phrase));
            Assert.Equal("Resumed", r.Review.Stage);
            Assert.Equal(item.OperationKey, r.Review.OperationKey);
            Assert.Equal(1 - count, r.Group().Pending.Length);
            if (count == 0) Assert.Equal(inputs[1 - id], r.One(1 - id).Work);
            long done = r.App.Now.Ticks + item.Remaining;
            await r.At(done - 1);
            Assert.Equal(count, r.Book().Finished.Length);
            await r.At(done);
            await r.Reconcile();
            Assert.Equal("Completed", r.Review.Stage);
            var receipt = r.Book().Finished[count++];
            Assert.Equal(new ProjectReceipt($"p{id}", item.OperationKey, done, item.Saved + item.Remaining), receipt);
            Assert.True((await r.Open()).Turn > 0);
            Assert.Equal(item.FromTurn, r.Agenda.Update!.FromTurn);
            Assert.Equal("Succeeded", r.Agenda.Update.Kind);
        }
        Assert.Empty(r.Group().Pending);
        Assert.Empty(r.Book().Offered);
        Assert.Equal(2, r.Group().Recent.Count(x => x.Stage == "Completed"));
    }

    /// <summary>当时间只够按特定次序完成两项，先照顾即将失去余量的事项。再迟一点则须权衡哪一项更重要。</summary>
    /// <returns>同一对需要在不同时间得到不同的可行次序，没有发生后台执行。</returns>
    [Fact]
    public async Task JointFeasibilityChangesBeforeAnySingleDeadline()
    {
        await using var r = await Start([4, 4], drives: [30, 96]);
        var a = await r.Park(0);
        var b = await r.Park(1);
        var first = await r.Wait();
        Assert.Equal([b.OperationKey, a.OperationKey], first.Order.Select(s => s.OperationKey));
        await r.At(505 * Second);
        var second = await r.Wait();
        Assert.True(second.Ranked.Single(x => x.Work == b).Priority > second.Ranked.Single(x => x.Work == a).Priority);
        Assert.Equal([a.OperationKey, b.OperationKey], second.Order.Select(s => s.OperationKey));
        Assert.Empty(second.Missed);
        Assert.Equal(737 * Second, second.Order[1].Start);
        await r.At(515 * Second);
        Assert.True(await r.Send(new("alarm", r.App.Now.Ticks, "环境有了变化。", 96, Second, [])));
        var final = await r.Wait();
        Assert.Equal(b.OperationKey, Assert.Single(final.Order).OperationKey);
        Assert.Equal(a.OperationKey, Assert.Single(final.Missed));
        Assert.All(r.Group().Pending, x => Assert.Equal(10 * Second, x.Work.Saved));
        Assert.Empty(r.Book().Finished);
    }

    /// <summary>容量不足只去掉暂停权限。匿名放弃、猜测目标和旧轮替换都无法改动另一个原键。</summary>
    /// <param name="choose">明确要释放的目标。</param>
    /// <returns>受保护的另一项仍有完整进度和时限。</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ReleasingOneNeedsAnExplicitUniqueTarget(int choose)
    {
        await using var r = await Start([7, 8, 9], new(2, 2));
        var saved = new[] { await r.Park(0), await r.Park(1) };
        await r.Begin(2);
        var window = await r.Disturb(10);
        Assert.False(window.CanPause);
        string initial = JsonSerializer.Serialize(r.Group());
        Assert.Equal(CallStatus.Rejected, await r.Say(window.Turn, ActionChoice.Pause));
        Assert.Equal(initial, JsonSerializer.Serialize(r.Group()));
        Assert.Equal(CallStatus.Committed, await r.Say(window.Turn, ActionChoice.Interrupt));
        Assert.Equal("Stopped", r.Review.Stage);
        await r.At(r.App.Now.Ticks + 2 * Second);
        var seen = await r.Open();
        foreach (string text in new[] { ActionChoice.Discard, ActionChoice.DiscardFor(Name(2)), ActionChoice.DiscardFor("猜想") })
        {
            Assert.Equal(CallStatus.Rejected, await r.Say(seen.Turn, text));
            Assert.Equal(seen, r.Seen);
        }
        var answer = ActionChoice.DiscardFor(Name(choose));
        Assert.Equal(CallStatus.Committed, await r.Say(seen.Turn, answer));
        Assert.Equal(CallStatus.Committed, await r.Say(seen.Turn, answer));
        Assert.Equal(CallStatus.Rejected, await r.Say(seen.Turn, ActionChoice.DiscardFor(Name(1 - choose))));
        Assert.Equal(saved[1 - choose], Assert.Single(r.Group().Pending).Work);
        Assert.Equal(saved[choose].OperationKey, Assert.Single(r.Group().Recent, x => x.Stage == "Discarded").OperationKey);
        Assert.Empty(r.Book().Finished);
        Assert.Contains(Name(choose), (await r.Open()).Text);
    }

    /// <summary>接回遇到资源不足时，不能把暂停的原进度借给另一项，也不能重建业务期限。</summary>
    /// <returns>资源恢复后的重新选择仍使用原尝试。</returns>
    [Fact]
    public async Task ResourceLossOnlyReparksTheChosenOne()
    {
        await using var r = await Start([5, 6]);
        var a = await r.Park(0);
        var b = await r.Park(1);
        Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("probe.points"), new { amount = 0 })).Status);
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, a.Phrase));
        Assert.Equal("ResumeBlocked", r.Review.Stage);
        Assert.Equal(a, r.One(0).Work);
        Assert.Equal(b, r.One(1).Work);
        Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("probe.points"), new { amount = 100 })).Status);
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, b.Phrase));
        Assert.Equal("Resumed", r.Review.Stage);
        Assert.Equal(b.OperationKey, r.Review.OperationKey);
        Assert.Equal(a, Assert.Single(r.Group().Pending).Work);
    }

    /// <summary>后搁置的项目先过期，驱动不能按插入顺序越过它。整段离开跨过硬期限时只认原业务的失败。</summary>
    /// <param name="skip">是否直接跨越所有业务截止时间。</param>
    /// <returns>后台没有虚假完成或收益学习，两条失效通知都要交付。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndependentExpiryKeepsAllNotices(bool skip)
    {
        await using var r = await Start([4, 2]);
        var a = await r.Park(0);
        var b = await r.Park(1);
        Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("probe.span"), new { width = 0 })).Status);
        Assert.Equal(b.LatestStart + 1, WatchRig.Next(r).At);
        if (skip) await r.At(a.FinishBy + Second);
        else
        {
            await r.At(b.LatestStart);
            Assert.Equal(2, r.Group().Pending.Length);
            await r.At(b.LatestStart + 1);
        }
        await r.Reconcile();
        Assert.Equal(a.OperationKey, Assert.Single(r.Group().Pending).Work.OperationKey);
        Assert.Equal(b.OperationKey, r.Group().Recent[^1].OperationKey);
        if (!skip) await r.At(a.LatestStart + 1);
        await r.Reconcile();
        Assert.Empty(r.Group().Pending);
        Assert.Equal(2, r.Group().Recent.Count(x => x.Stage == "Expired"));
        Assert.Empty(r.Book().Finished);
        Assert.Equal(0, (await r.Open()).Turn);
        Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("probe.span"), new { width = 4 })).Status);
        var news = await r.Open();
        Assert.Equal(2, news.Text.Split("我错过了接着做的时间").Length - 1);
        Assert.Empty(r.Purpose.Experience);
    }
}
