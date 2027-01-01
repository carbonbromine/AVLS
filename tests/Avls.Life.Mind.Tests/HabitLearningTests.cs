// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：用练习间隔、情境替换、重复失败、长期遗忘与容量压力检验学习。
// ============================================================================

using System.Text.Json;
using Avls.Life.Mind;
using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>将完成预期、习惯倾向和可执行性分开验证。</summary>
public sealed class HabitLearningTests
{
    private const long Minute = TimeSpan.TicksPerMinute;
    private const long Day = TimeSpan.TicksPerDay;
    private static RecordedProfile Profile => new(
        [new("p", "保持好状态", 100, 80), new("q", "换个心情", 10)],
        [new("p", "probe", "a", 100, "use"), new("p", "probe", "c", 95, "use"),
            new("q", "probe", "b", 100)], Reactivity: 0, Planning: new());

    private static async Task<LearnedApproach> Practice(Rig r, long at, int habit, bool strengthened)
    {
        await r.At(at);
        await r.Open();
        await r.Perform("碰一下");
        var prior = JsonSerializer.Serialize(r.Agenda);
        for (int i = 0; i < 3; i++)
        {
            await r.Reconcile();
            r.Driver.Query(new("lc.dm.next"));
            Assert.Equal(prior, JsonSerializer.Serialize(r.Agenda));
        }
        await r.Open();
        var lesson = Assert.Single(r.Agenda.Experience);
        Assert.Equal(r.Count, lesson.Attempts);
        Assert.Equal(habit, lesson.Habit);
        Assert.Equal(strengthened, r.Agenda.Update!.Reinforced);
        return lesson;
    }

    /// <summary>同一时刻连做仍修正预期，只有隔开足够时间的练习才会加深习惯。</summary>
    /// <returns>一刻之前不加强，到点加强。失败使习惯减弱，延长等待，真实成功再恢复。</returns>
    [Fact]
    public async Task ReliabilityAndRoutineRunOnDifferentClocks()
    {
        await using var r = await Rig.Start("OK|OK|OK|OK|OK|No|No|OK", profile: Profile);
        await r.Send(Rig.Signal(life: 7 * Day));
        var first = await Practice(r, 0, 28, true);
        var duplicate = await Practice(r, 0, 28, false);
        Assert.Equal(75, first.Confidence);
        Assert.Equal(87, duplicate.Confidence);
        await Practice(r, 30 * Minute - 1, 28, false);
        await Practice(r, 30 * Minute, 48, true);
        var familiar = await Practice(r, 60 * Minute, 62, true);
        Assert.Contains("常会想到", r.Desk.Prospects);
        var setback = await Practice(r, 60 * Minute, 31, false);
        Assert.Equal(-familiar.Confidence, r.Agenda.Update!.Error);
        Assert.Equal(65 * Minute, setback.RetryAt);
        Assert.Equal("RetryLater", r.Agenda.Route);
        var again = await Practice(r, 60 * Minute, 15, false);
        Assert.Equal(70 * Minute, again.RetryAt);
        Assert.Equal(5, again.Successes);
        var recovery = await Practice(r, 65 * Minute, 15, false);
        Assert.Equal(0, recovery.RetryAt);
        Assert.Equal((8, 6), (recovery.Attempts, recovery.Successes));
        Assert.Equal("Direct", r.Agenda.Route);
    }

    /// <summary>两个办法成功率相同。分散练习改变首选，换情境时习惯沉寂，回到原情境又能联想。</summary>
    /// <returns>仅改变无关的感受，不改变原有两项需要关联、成功率或实际可用做法。</returns>
    [Fact]
    public async Task SpacedHabitCanTipThePlanOnlyInItsOwnContext()
    {
        await using var r = await Rig.Start(profile: Profile);
        await r.Send(Rig.Signal(life: 7 * Day));
        await r.Send(Rig.Signal(topic: "c", life: 7 * Day) with { Options = [new("use", "origin", "试另一种")] });
        await r.Open();
        for (int n = 0; n < 3; n++)
        {
            await r.Perform("碰一下");
            await r.Open();
        }
        for (int n = 0; n < 3; n++)
        {
            await r.At(n * 30 * Minute);
            await r.Open();
            await r.Perform("试另一种");
            await r.Open();
        }
        var current = r.Agenda;
        Assert.Equal(2, current.Experience.Length);
        Assert.Single(current.Experience.Select(e => e.Confidence).Distinct());
        Assert.Equal([28, 62], current.Experience.Select(e => e.Habit));
        Assert.Equal("试另一种", Assert.Single(current.Steps));
        await r.Say(current.Turn, "先等等");

        Assert.True(await r.Send(Rig.Signal(topic: "b", score: 60, actionable: false) with { Tone = -60 }));
        var uneasy = await r.Open();
        Assert.Equal("Uneasy", r.Agenda.Context);
        Assert.All(r.Agenda.Experience, e => Assert.Equal(0, e.Habit));
        Assert.Equal("碰一下", Assert.Single(r.Agenda.Steps));
        Assert.Equal(current.Experience.Select(e => e.Confidence), r.Agenda.Experience.Select(e => e.Confidence));
        await r.Say(uneasy.Turn, "先等等");
        await r.Send(Rig.Signal(topic: "b", version: 2, actionable: false));
        await r.Open();
        Assert.Equal("Steady", r.Agenda.Context);
        Assert.Equal("试另一种", Assert.Single(r.Agenda.Steps));
        Assert.Equal(6, r.Count);
    }

    /// <summary>同一端口换对象、换措辞或换类别都要区分，只有相同的可辨认做法跨版本积累。</summary>
    /// <param name="key">新类别。</param>
    /// <param name="target">新对象。</param>
    /// <param name="phrase">新短语。</param>
    /// <param name="known">是否仍是原做法。</param>
    /// <returns>陌生对象没有经验加分。旧经验仍可在受信诊断中独立检验。</returns>
    [Theory]
    [InlineData("use", "other", "碰一下", false)]
    [InlineData("use", "origin", "碰两下", false)]
    [InlineData("second", "origin", "碰一下", false)]
    [InlineData("use", "origin", "碰一下", true)]
    public async Task ExperienceCannotLeakAcrossNearbyOptions(string key, string target, string phrase, bool known)
    {
        await using var r = await Rig.Start(profile: Profile, keys: ["use", "second"]);
        await r.Send(Rig.Signal());
        await r.Open();
        await r.Perform("碰一下");
        await r.Send(Rig.Signal(version: 2) with { Options = [new(key, target, phrase)] });
        await r.Open();
        Assert.Equal(known, Assert.Single(r.LastFocus.Selected).History > 0);
        Assert.Equal(known, r.Agenda.Voice.Contains("以前有做成的经验", StringComparison.Ordinal));
        Assert.Equal("origin", Assert.Single(r.Purpose.Experience).Target);
        Assert.Equal(1, r.Count);
    }

    /// <summary>读档式查询和反复观察都不刷新记忆。衰减以真实获知结果的时间为准。</summary>
    /// <returns>第十五天的回归幅度减半。恰好满三十天的经验从投影移除。</returns>
    [Fact]
    public async Task ReadingAndReviewCannotReinforceOrKeepExperienceAlive()
    {
        await using var r = await Rig.Start(profile: Profile);
        await r.Send(Rig.Signal());
        await Practice(r, 0, 28, true);
        await r.Say(r.Seen.Turn, "先等等");
        await r.At(15 * Day);
        long revision = r.App.Revision;
        var halfway = Assert.Single(r.Purpose.Experience);
        Assert.Equal((63, 14, 0L), (halfway.Confidence, halfway.Habit, halfway.LastAt));
        Assert.Equal(halfway, Assert.Single(r.Purpose.Experience));
        Assert.Equal(revision, r.App.Revision);
        await r.Open();
        Assert.Empty(r.Desk.Choices);
        Assert.Empty(r.Agenda.Steps);
        Assert.Equal("Expired", Assert.Single(r.Agenda.Goals).Status);
        await r.At(30 * Day - 1);
        Assert.Single(r.Purpose.Experience);
        await r.At(30 * Day);
        Assert.Empty(r.Purpose.Experience);
        Assert.Equal(halfway, Assert.Single(r.Agenda.Experience));
        await r.Send(Rig.Signal(version: 2));
        await r.Open();
        Assert.Equal(0, Assert.Single(r.LastFocus.Selected).History);
        await r.Perform("碰一下");
        await r.Open();
        Assert.Equal(1, Assert.Single(r.Purpose.Experience).Attempts);
    }

    /// <summary>超过三十二项时淘汰最久未得到实际结果的做法。查询不能挤占记忆。</summary>
    /// <returns>重试第一项后保留它，淘汰第二项。同刻不同的真实尝试保持稳定顺序。</returns>
    [Fact]
    public async Task CapacityUsesLastActualUseEvenAtIdenticalTimes()
    {
        await using var r = await Rig.Start(profile: Profile);
        int version = 0;
        foreach (int i in Enumerable.Range(1, 32).Append(1).Append(33))
        {
            string phrase = $"换第{i}项";
            Assert.True(await r.Send(Rig.Signal(version: ++version) with { Options = [new("use", "origin", phrase)] }));
            await r.Open();
            await r.Perform(phrase);
            await r.Open();
        }
        var all = r.Purpose.Experience;
        Assert.Equal(32, all.Length);
        Assert.Equal(2, all.Single(e => e.Phrase == "换第1项").Attempts);
        Assert.DoesNotContain(all, e => e.Phrase == "换第2项");
        Assert.Equal("换第33项", all[^1].Phrase);
        Assert.Equal(34, Assert.Single(r.Agenda.Goals).Progress);
    }
}
