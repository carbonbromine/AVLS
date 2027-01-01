// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：通过真实折返、记忆线索、重复提醒和失去进度检验自我调节能否迁移，也能否接受反例。
// ============================================================================

using Avls.Framework;
using Avls.Life.Dm;
using static Avls.Life.Mind.Tests.ReflectionRig;
using static Avls.Life.Mind.Tests.PortfolioRig;

namespace Avls.Life.Mind.Tests;

/// <summary>对比相同行为依据下不同反馈选择。自评可以改变考虑的代价，不能替人行动。</summary>
public sealed class ReflectionAttentionTests
{
    private static async Task<WatchMoment> Observe(Rig r)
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

    private static async Task Resume(Rig r, int id)
    {
        var next = await r.Open();
        Assert.Equal(CallStatus.Committed, await r.Say(next.Turn, Name(id)));
        Assert.Equal("Resumed", r.Review.Stage);
        await r.Reconcile();
    }

    /// <summary>在不同项目反复搁下又直接接回，第三项的切换成本才改变。当前项目已有的特定折返不二次累罚。</summary>
    /// <param name="gain">零表示只核对，不据此调节。</param>
    /// <returns>比较同一时点、相同替代和相同投入下的真实在办权衡。</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(80)]
    public async Task ReconsideringAThirdAttemptHasAMemory(int gain)
    {
        await using var r = await Start([1, 1, 5, 3], drives: [60, 60, 60, 98], reflection: new(Adaptation: gain));
        for (int i = 0; i < 2; i++)
        {
            var item = await r.Park(i);
            await Resume(r, i);
            Assert.Equal(100, r.Self().Recent.Single(s => s.OperationKey == item.OperationKey && s.Aspect == "RoundTrip").Observed);
            await r.Finish(item.Remaining);
        }
        await r.Begin(2);
        int extra = r.Used().SwitchCaution;
        Assert.Equal(gain > 0, extra > 0);
        var before = await Observe(r);
        Assert.False(before.Best!.AtRisk);
        Assert.Equal(8 + 7 + extra, before.Friction);
        Assert.Equal(before.Best.DelayCost - before.Current!.Net - before.Friction, before.Best.Advantage);
        Assert.Equal(CallStatus.Committed, await r.Say(before.Turn, ActionChoice.Pause));
        await r.At(r.App.Now.Ticks + 2 * Second);
        await Resume(r, 2);
        var after = await Observe(r);
        Assert.True(after.Best!.Reversals > 0);
        Assert.Equal(15, after.Friction);
        Assert.Equal(CallStatus.Committed, await r.Say(after.Turn, ActionChoice.Continue));
        Assert.True(r.Used().Watching);
        Assert.Equal(2, r.Book().Finished.Length);
    }

    /// <summary>重复暂停同一尝试没有多份独立证据，实际做过另一件事也不等同于原地折返。</summary>
    /// <param name="intervene">第一次返回以前是否另有真实投入。</param>
    /// <returns>原键只贡献一条观察，没有第二个样本时不能生成普遍性判断。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedSwitchesStillBelongToOneOriginalAttempt(bool intervene)
    {
        await using var r = await Start([15, 6, 1], drives: [60, 98, 5], reflection: new());
        await r.Begin(0);
        for (int i = 0; i < 4; i++)
        {
            var moment = await Observe(r);
            Assert.Equal(CallStatus.Committed, await r.Say(moment.Turn, ActionChoice.Pause));
            await r.At(r.App.Now.Ticks + 2 * Second);
            if (i == 0 && intervene)
            {
                await r.Begin(2);
                await r.Finish(Minute);
            }
            await Resume(r, 0);
            Assert.Equal(intervene ? 0 : 100, Assert.Single(r.Self().Recent, s => s.Aspect == "RoundTrip").Observed);
            Assert.Equal(0, r.Used().SwitchCaution);
        }
    }

    /// <summary>后台有效期已过时，现场可能又有同名新机会。失去旧进度本身不能用来断言本人记性不好。</summary>
    /// <returns>核对原键过期、新键重开以及没有学习失败或记忆偏差。</returns>
    [Fact]
    public async Task ExpiredWorkAndNewOfferAreIndependent()
    {
        await using var r = await Start([1], new(1, 1, 1, 55), reflection: new());
        var item = await r.Park(0);
        await r.Wait();
        await r.At(item.At + 305 * Second);
        Assert.True(r.App.Now.Ticks > item.LatestStart);
        var next = await r.Open();
        Assert.Empty(r.Group().Pending);
        Assert.Equal("Expired", r.Group().Recent[^1].Stage);
        Assert.Contains(Name(0), r.Desk.Choices);
        Assert.Equal(CallStatus.Committed, await r.Say(next.Turn, Name(0)));
        await r.At(r.App.Now.Ticks);
        await r.Reconcile();
        Assert.NotEqual(item.OperationKey, r.Self().Current!.OperationKey);
        Assert.Empty(r.Self().Recent);
        Assert.Empty(r.Book().Finished);
    }

    private static async Task NeedACue(Rig r, int index)
    {
        var original = await r.Park(index);
        await r.Wait();
        await r.At(original.At + 305 * Second);
        Assert.True(r.App.Now.Ticks <= original.LatestStart);
        Assert.True(r.One(index).Dormant);
        var before = r.Self().Retained;
        var view = await r.Open();
        // 现场描述可以出现事物名称，不能由此恢复旧进度或虚构一次提取。
        Assert.DoesNotContain(Name(index), r.Desk.Choices);
        Assert.DoesNotContain("再选它就是接着做", view.Text);
        Assert.Equal(CallStatus.Rejected, await r.Say(view.Turn, ActionChoice.DiscardFor(Name(index))));
        Assert.Equal(CallStatus.Committed, await r.Say(r.Seen.Turn, "回想一下"));
        await r.At(r.App.Now.Ticks + 2 * Second);
        var recall = await r.Open();
        Assert.Contains(Name(index), r.Desk.Choices);
        Assert.Equal(before, r.Self().Retained);
        Assert.Equal(CallStatus.Committed, await r.Say(recall.Turn, Name(index)));
        Assert.Equal("Resumed", r.Review.Stage);
        var acknowledged = Assert.Single(r.Self().Recent, s => s.OperationKey == original.OperationKey && s.Aspect == "Lapse");
        Assert.Equal(("Aided", 100), (acknowledged.Basis, acknowledged.Observed));
        await r.Finish(original.Remaining);
    }

    /// <summary>两次需要主动想起后，下一份搁置可以在遗忘前主动提醒。只记录组在相同保持时间下仍然会忘记。</summary>
    /// <param name="gain">是否让策略采纳先前经历。</param>
    /// <returns>两组使用完全相同的强度公式，提醒和接回权限分开核验。</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(80)]
    public async Task EarlierCheckCanBeatForgettingWithoutChangingMemoryStrength(int gain)
    {
        await using var r = await Start([3, 3, 6], new(3, 2, 1, 55), remind: 1, reflection: new(Adaptation: gain));
        await NeedACue(r, 0);
        await NeedACue(r, 1);
        var next = await r.Park(2);
        Assert.Equal(gain > 0, r.Used().Earlier > 0);
        Assert.Equal(next.At + Minute * (100 - r.Used().Earlier) / 100, next.Due);
        await r.Wait();
        await r.At(next.Due!.Value);
        var thought = r.One(2);
        Assert.Equal((int)(96L * Minute / (Minute + next.Due.Value - next.At)), thought.Strength);
        Assert.Equal(gain == 0, thought.Dormant);
        Assert.Equal(gain > 0, WatchRig.Next(r).Cause == "Return");
        Assert.Equal(2, r.Book().Finished.Length);
        Assert.Equal(10 * Second, thought.Work.Saved);
        if (gain == 0) return;
        await r.Wait();
        Assert.Equal("Accessible", r.Self().Recent[^1].Basis);
        Assert.Equal(0, r.Self().Recent[^1].Observed);
        Assert.Equal(1, r.One(2).Work.Reminders);
        Assert.Equal(2, r.Book().Finished.Length);
    }
}
