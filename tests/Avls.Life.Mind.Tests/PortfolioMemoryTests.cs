// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：验证时间遗忘、主动回想、需要线索、有限提取和真实消费，不允许回忆替代执行权限。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Dm;
using Avls.Life.Projects;
using static Avls.Life.Mind.Tests.PortfolioRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>用同一业务事实检验不同的认识。没有直接写入记忆强度、时钟或授权。</summary>
public sealed class PortfolioMemoryTests
{
    /// <summary>保留位置和记忆强度是两件事。主动回想只在本人下一次有效窗口恢复辨认。</summary>
    /// <param name="split">是否分段推进并重复读取记忆。</param>
    /// <returns>原进度仍在，过期前能被再次想起，回忆本身没有提交业务。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForgettingDoesNotReleaseOrRenewAnAttempt(bool split)
    {
        await using var r = await Start([20], new(2, 1, 1, 60), remind: 1);
        var original = await r.Park(0);
        await r.Wait();
        if (split)
        {
            for (int i = 1; i <= 24; i++)
            {
                await r.At((12 + i * 10) * Second);
                Assert.Equal(original, r.One(0).Work);
                Assert.Equal(1, r.One(0).Interference);
                Assert.NotEqual("Return", WatchRig.Next(r).Cause);
            }
        }
        await r.At(315 * Second);
        var dim = r.One(0);
        Assert.True(dim.Dormant);
        Assert.Equal(15, dim.Strength);
        Assert.False(dim.Recalled);
        var open = await r.Open();
        Assert.DoesNotContain(Name(0), r.Desk.Choices);
        Assert.DoesNotContain("再选它", open.Text);
        Assert.Equal(CallStatus.Rejected, await r.Say(open.Turn, ActionChoice.DiscardFor(Name(0))));
        Assert.Equal(original, r.One(0).Work);
        Assert.Equal(CallStatus.Committed, await r.Say(open.Turn, "回想一下"));
        Assert.Empty(r.Book().Finished);
        Assert.Equal("Recall", r.Review.Stage);
        await r.At(317 * Second);
        var recall = await r.Open();
        Assert.Contains(Name(0), r.Desk.Choices);
        Assert.Contains("我这才想起", recall.Text);
        Assert.True(r.One(0).Dormant);
        Assert.Equal(original, r.One(0).Work);
        Assert.Equal(CallStatus.Committed, await r.Say(recall.Turn, "先等等"));
        var known = r.One(0);
        Assert.Equal(100, known.Strength);
        Assert.False(known.Dormant);
        Assert.Equal(original.OperationKey, Assert.Single(r.Group().Last!.Reminded));
        Assert.Equal(original.LatestStart, known.Work.LatestStart);
        Assert.Equal(original.Saved, known.Work.Saved);
        Assert.Equal(1, known.Work.Reminders);
        Assert.Empty(r.Book().Finished);
        // 这名角色保持时间很短，第一次回想后仍可能在下次提醒前再次忘记。提醒时间本身没有恢复权。
        await r.At(known.Work.Due!.Value);
        Assert.True(r.One(0).Dormant);
        Assert.NotEqual("Return", WatchRig.Next(r).Cause);
        Assert.True(await r.Send(new("alarm", r.App.Now.Ticks, "我听到身后有动静。", 98, Second, [])));
        var again = await r.Open();
        Assert.DoesNotContain(Name(0), r.Desk.Choices);
        Assert.Equal(CallStatus.Committed, await r.Say(again.Turn, "回想一下"));
        await r.At(r.App.Now.Ticks + 2 * Second);
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, Name(0)));
        Assert.Equal("Resumed", r.Review.Stage);
        Assert.Equal(original.OperationKey, r.Review.OperationKey);
    }

    /// <summary>新的强烈需求可以唤起已经模糊的旧事。稳定的弱需求不会靠真实后台时限凭空得知。</summary>
    /// <param name="rising">是否允许原始需要随时间自然上升。</param>
    /// <returns>同样的时间、原工作和遗忘强度，只有有线索的本人重新获得机会。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NeedCanCueAnOtherwiseDormantMemory(bool rising)
    {
        await using var r = await Start([18], new(1, 1, 1, 70), drives: [10], rising: rising);
        var original = await r.Park(0);
        await r.Wait();
        await r.At(330 * Second);
        var before = r.One(0);
        Assert.True(before.Dormant);
        Assert.Equal(rising, before.Recalled);
        Assert.Equal(rising ? "Need" : "", before.Cue);
        var decision = await r.Wait();
        Assert.Equal(rising, decision.Visible.Contains(original.OperationKey));
        Assert.Equal(rising, decision.Reminded.Contains(original.OperationKey));
        Assert.Equal(rising ? 1 : 0, r.One(0).Work.Reminders);
        Assert.Empty(r.Book().Finished);
    }

    /// <summary>两件事同时到期，只有一次提醒的位置。无论读多少次都不能核销，另一个机会在后续决定竞争。</summary>
    /// <returns>过时或非法表态不强化记忆，不可见的事项不能按口令被释放。</returns>
    [Fact]
    public async Task OnlyTheDisplayedReminderIsAcknowledged()
    {
        await using var r = await Start([10, 12], new(2, 1), remind: 1);
        await r.Park(0);
        await r.Park(1);
        await r.At(85 * Second);
        var first = await r.Open();
        var pending = r.Group().Pending;
        var winner = Assert.Single(pending, x => x.Recalled);
        var other = Assert.Single(pending, x => !x.Recalled);
        Assert.DoesNotContain(other.Work.Phrase, r.Desk.Choices);
        Assert.Equal(CallStatus.Rejected, await r.Say(first.Turn, ActionChoice.DiscardFor(other.Work.Phrase)));
        Assert.Equal(CallStatus.Rejected, await r.Say(first.Turn + 1, "先等等"));
        Assert.Equal(first, await r.Open());
        Assert.Equal(JsonSerializer.Serialize(pending), JsonSerializer.Serialize(r.Group().Pending));
        Assert.Equal(CallStatus.Committed, await r.Say(first.Turn, "先等等"));
        Assert.Equal(winner.Work.OperationKey, Assert.Single(r.Group().Last!.Reminded));
        Assert.Equal(other.Work, r.Group().Pending.Single(x => x.Work.Reminders == 0).Work);
        var next = WatchRig.Next(r);
        Assert.Equal("Return", next.Cause);
        Assert.Equal(87 * Second, next.At);
        await r.At(next.At!.Value);
        var second = await r.Wait();
        Assert.Equal(other.Work.OperationKey, Assert.Single(second.Reminded));
        Assert.All(r.Group().Pending, x => Assert.Equal(1, x.Work.Reminders));
    }

    /// <summary>四个不同项目都保留独立原记忆。各自中断后等待，不允许查询改变进度，也不能把顺序当作执行。</summary>
    /// <param name="width">这次最多能想起几项。</param>
    /// <returns>存储、提取与前台在办数量各自受限。</returns>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task FullCapacityDoesNotForceFullRecall(int width)
    {
        await using var r = await Start([15, 7, 12, 25], new(4, width));
        for (int i = 0; i < 4; i++) await r.Park(i);
        var frame = await r.Wait();
        Assert.Equal(4, frame.Ranked.Length);
        Assert.Equal(width, frame.Ranked.Count(t => t.Recalled));
        Assert.Equal(width, frame.Visible.Length);
        Assert.True(frame.Order.Length <= width);
        Assert.Equal(4, r.Group().Pending.Select(p => p.Work.OperationKey).Distinct().Count());
        Assert.Empty(r.Book().Finished);
        foreach (var step in frame.Order)
        {
            var original = frame.Ranked.Single(t => t.Work.OperationKey == step.OperationKey).Work;
            Assert.Equal(original.Remaining, step.Finish - step.Start);
            Assert.True(step.Finish <= original.FinishBy);
        }
    }

    /// <summary>同一个提供者的不同项目到达同一硬期限时，每个原键都要单独提供终态。</summary>
    /// <returns>外部跨时后两条安排均可清理，无过期完成凭据。</returns>
    [Fact]
    public async Task ASharedProviderCanExpireTwoSessionsAtOneInstant()
    {
        await using var r = await Start([5, 4]);
        var a = await r.Park(0);
        await r.At(240 * Second);
        var b = await r.Park(1);
        Assert.Equal(a.FinishBy, b.FinishBy);
        await r.At(a.FinishBy);
        await r.Reconcile();
        await r.Reconcile();
        Assert.Empty(r.Group().Pending);
        Assert.Equal(2, r.Group().Recent.Count(x => x.Stage == "Expired" && x.At == a.FinishBy));
        Assert.Empty(r.Book().Finished);
    }

    /// <summary>拒绝无界容量、非法衰减长度及不可实现的同时回忆数，避免无效配置进入运行。</summary>
    /// <param name="capacity">保留数量。</param>
    /// <param name="width">可回忆项数。</param>
    /// <param name="minutes">保持时间。</param>
    /// <param name="threshold">自发回忆阈值。</param>
    [Theory]
    [InlineData(0, 1, 3, 60)]
    [InlineData(5, 1, 3, 60)]
    [InlineData(1, 2, 3, 60)]
    [InlineData(2, 0, 3, 60)]
    [InlineData(2, 1, 0, 60)]
    [InlineData(2, 1, 1441, 60)]
    [InlineData(2, 1, 5, 0)]
    [InlineData(2, 1, 5, 91)]
    public void InvalidPortfolioCannotBeInstalled(int capacity, int width, int minutes, int threshold)
    {
        var p = WatchRig.Profile with { Engagement = new() { Resumption = new()
            { Portfolio = new(capacity, width, minutes, threshold) } } };
        Assert.Throws<ArgumentException>(() => new RecordedMindPlugin([new("probe", "a", 100, ["stay"]),
            new("probe", "b", 100, ["take"])], "probe", "我看得见。", profile: p));
    }
}
