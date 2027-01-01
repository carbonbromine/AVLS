// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：在最大持有量、同刻结算和记忆失效的边界检查真实提供者与调度行为。
// ============================================================================

using Avls.Framework;
using Avls.Life.Dm;
using Avls.Life.Participation;
using Avls.Life.Projects;
using static Avls.Life.Mind.Tests.PortfolioRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>覆盖同一提供者的五条真实参与、个人遗忘和分段推进，不绕过主体授权。</summary>
public sealed class PortfolioBoundaryTests
{
    /// <summary>四项搁置的硬期限和第五件事的完成点完全相同。外部一次跳到该刻仍须正确交付五份终态。</summary>
    /// <param name="reverse">反向装配时也在边界前一刻额外停一次。</param>
    /// <returns>四笔旧进度独立过期，唯一全额完成的项目保留自己的收据。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FourExpiryReceiptsAndOneCompletionShareOneInstant(bool reverse)
    {
        int[] release = [0, 240, 480, 720, 780];
        await using var r = await Start([6, 5, 4, 3, 11], new(4, 4), reverse, release: release);
        List<ResumptionView> original = [];
        for (int i = 0; i < 4; i++)
        {
            await r.At(release[i] * Second);
            Assert.Equal(i + 1, r.Book().Offered.Length);
            var work = await r.Park(i);
            Assert.Equal(24 * Minute, work.FinishBy);
            original.Add(work);
        }
        Assert.Equal(4, r.Group().Pending.Length);
        await r.At(780 * Second - 1);
        // 重复定向不允许提前开放项目，或重置第一次发布的逻辑时刻。
        Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("projects.orient"))).Status);
        Assert.Equal(4, r.Book().Offered.Length);
        await r.At(780 * Second);
        Assert.Equal(5, r.Book().Offered.Length);
        await r.Begin(4);
        long running = r.Review.OperationKey;
        var window = await r.Disturb(10);
        Assert.False(window.CanPause);
        Assert.Equal(CallStatus.Committed, await r.Say(window.Turn, ActionChoice.Continue));
        await r.Reconcile();
        if (reverse)
        {
            await r.At(24 * Minute - 1);
            Assert.Empty(r.Book().Finished);
            Assert.Equal(4, r.Group().Pending.Length);
        }
        await r.At(24 * Minute);
        var receipt = Assert.Single(r.Book().Finished);
        Assert.Equal(new ProjectReceipt("p4", running, 24 * Minute, 11 * Minute), receipt);
        for (int i = 0; i < 4; i++) await r.Reconcile();
        var state = r.Group();
        Assert.Empty(state.Pending);
        var lost = state.Recent.Where(x => x.Stage == "Expired").ToArray();
        Assert.Equal(original.Select(x => x.OperationKey).Order(), lost.Select(x => x.OperationKey).Order());
        Assert.All(lost, x =>
        {
            Assert.Equal(10 * Second, x.Saved);
            Assert.Equal(24 * Minute, x.At);
        });
        var news = await r.Open();
        foreach (var w in original) Assert.Contains($"失去了“{w.Phrase}”的进度", news.Text);
        Assert.Contains($"我做完了“{Name(4)}”", news.Text);
        Assert.Equal(1, Assert.Single(r.Purpose.Experience).Successes);
        Assert.Single(r.Book().Finished);
    }

    /// <summary>两件事都已看见，但到达组合提醒点时已经忘记。旧提醒不能代替记忆。</summary>
    /// <returns>没有虚假的提前唤醒、提取或失去进度。</returns>
    [Fact]
    public async Task AJointSuggestionCannotOutliveItsMemories()
    {
        await using var r = await Start([4, 4, 20], new(3, 2, 1, 60), drives: [30, 96, 70], remind: 60);
        await r.Park(0);
        await r.Park(1);
        await r.Begin(2);
        var last = r.Group().Last!;
        Assert.Equal(2, last.Order.Length);
        long check = Assert.IsType<long>(last.ReviewAt);
        Assert.NotEqual("Schedule", WatchRig.Next(r).Cause);
        await r.At(check);
        Assert.All(r.Group().Pending, t =>
        {
            Assert.True(t.Dormant);
            Assert.False(t.Recalled);
            Assert.Equal(0, t.Work.Reminders);
        });
        Assert.NotEqual("Schedule", WatchRig.Next(r).Cause);
        Assert.Empty(r.Book().Finished);
    }

    // 直接读取受信观察回执。没有注入优势、顺序或模型表态。
    private static async Task<WatchMoment> InspectChoice(Rig r)
    {
        await r.At(r.App.Now.Ticks + 10 * Second);
        Assert.True(await r.Send(new("alarm", r.App.Now.Ticks, "我忽然听见了响动。", 98, Second, [])));
        var call = await r.Driver.ExecuteAsync(new("lc.dm.observe_action"));
        Assert.Equal(CallStatus.Committed, call.Status);
        var moment = Assert.IsType<WatchMoment>(call.Result.ReadAs<ActionObservation>().Moment);
        Assert.True(moment.Turn > 0);
        Assert.NotNull(moment.Pause);
        return moment;
    }

    /// <summary>多次让位后原样返回，推迟满足的损失会逐步折减。真的做了一件别的事就不应沿用这条判断。</summary>
    /// <param name="intervene">中途是否另有一次真实尝试。</param>
    /// <returns>只折减同一替代项，不能妨碍本人继续选择，不能伪造业务结果。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatedReversalsAffectOnlyTheExpectedDelay(bool intervene)
    {
        await using var r = await Start([15, 6, 1], drives: [60, 98, 5]);
        await r.Begin(0);
        long original = r.Review.OperationKey;
        for (int i = 0; i <= 5; i++)
        {
            var observed = await InspectChoice(r);
            var best = Assert.IsType<Opportunity>(observed.Best);
            Assert.Equal(Name(1), best.Other.Phrase);
            int count = Math.Min(4, i);
            if (intervene && i > 1) count = i - 2;
            Assert.Equal(count == 0 ? null : (int?)count, best.Reversals);
            long patience = (1 + (100 - best.Other.Pressure) / 4) * Minute;
            long wait = observed.Current!.Effort!.Value;
            int expected = (int)(best.Other.Net * wait / (wait + patience)) / (1 + count);
            Assert.Equal(expected, best.DelayCost);
            Assert.Equal(CallStatus.Committed, await r.Say(observed.Turn, ActionChoice.Pause));
            await r.At(r.App.Now.Ticks + 2 * Second);
            if (intervene && i == 1)
            {
                await r.Begin(2);
                await r.At(r.App.Now.Ticks + Minute);
                await r.Reconcile();
                Assert.Equal("Completed", r.Review.Stage);
            }
            var open = await r.Open();
            Assert.Equal(CallStatus.Committed, await r.Say(open.Turn, Name(0)));
            Assert.Equal("Resumed", r.Review.Stage);
            Assert.Equal(original, r.Review.OperationKey);
            await r.Reconcile();
        }
        Assert.Equal(intervene ? 1 : 0, r.Book().Finished.Length);
        Assert.DoesNotContain(r.Book().Finished, receipt => receipt.Id == "p1");
    }

    /// <summary>可复用时钟的缺省模式只有一个位置，多位置必须具备原进度保留能力。</summary>
    /// <param name="capacity">拟分配的总位置数。</param>
    /// <param name="resumable">提供者是否能保留并结束未完投入。</param>
    [Theory]
    [InlineData(0, true)]
    [InlineData(6, true)]
    [InlineData(2, false)]
    public void SharedClockRequiresBoundedResumableSessions(int capacity, bool resumable)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ParticipationClock("projects", interruptible: true, resumable: resumable, capacity: capacity));
    }
}
