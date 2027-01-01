// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：检验提前准备、真实两步联想、反例和遇阻后的计划修订。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind;
using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>给端口任意名称和纯符号意义的行为，只让个人经历决定哪些间接路线值得考虑。</summary>
public sealed class SequenceLearningTests
{
    private const long Minute = TimeSpan.TicksPerMinute;
    private static RecordedProfile Profile => new([new("m", "保持余地", 100, 94)],
        [new("m", "probe", "b", 95, "use", 21)], Reactivity: 0, Planning: new(ReviewMinutes: 60));

    private static Impression StartAt(int version, string target = "origin") => Rig.Signal(version: version,
        life: 2 * TimeSpan.TicksPerDay) with { Options = [new("use", target, "绕一圈")] };
    private static Impression FinishAt(int version) => Rig.Signal(topic: "b", version: version)
        with { Options = [new("use", "origin", "换个方法")] };

    /// <summary>当前压力相同，只有将来会达到形成点且能提前准备，才可以提前形成这个目标。</summary>
    /// <param name="growing">需要能否自然增长。</param>
    /// <param name="preparation">可见机会有无已声明的准备关系。</param>
    /// <returns>未来预测不会预写变化或开放以后才可能得到的做法。</returns>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AnticipationUsesOnlyInternalGrowthAndAvailablePreparation(bool growing, bool preparation)
    {
        var profile = Profile with { Needs = [new("m", "保持余地", 100, 32, growing ? TimeSpan.FromHours(2) : null)] };
        await using var r = await Rig.Start(profile: profile, keys: ["prepare", "use"]);
        Assert.True(await r.Send(Rig.Signal(topic: "b") with
            { Options = [new("prepare", "origin", "先熟悉一下", preparation ? "use" : null)] }));
        var first = await r.Open();
        Assert.Equal(32, Assert.Single(r.Dynamics.Needs).Internal);
        if (growing && preparation)
        {
            var goal = Assert.Single(r.Agenda.Goals);
            Assert.True(goal.Anticipated);
            Assert.Equal(82, goal.Forecast);
            Assert.Equal("Prepare", r.Agenda.Route);
            Assert.Contains("趁现在", first.Text);
        }
        else Assert.Empty(r.Agenda.Goals);
        Assert.Equal("先熟悉一下", Assert.Single(r.Desk.Choices));
        Assert.Equal(0, r.Count);
    }

    /// <summary>没有声明两件事之间的关系。只有亲历相邻成功、获得真实缓解才能记下一种可能。</summary>
    /// <param name="results">两次真实行动的终态。</param>
    /// <param name="alreadyVisible">第一轮是否已看见直接做法。</param>
    /// <param name="relief">第二项对原需要的内在缓解。</param>
    /// <param name="delay">两次尝试间的逻辑分钟数。</param>
    /// <param name="learned">是否有足够经历支持一条联想。</param>
    /// <returns>不能通过同一主题、两次成功或时间先后来强行赋予新的机会。</returns>
    [Theory]
    [InlineData("OK|OK", false, 21, 0, true)]
    [InlineData("OK|OK", false, 21, 59, true)]
    [InlineData("OK|OK", false, 21, 60, false)]
    [InlineData("No|OK", false, 21, 0, false)]
    [InlineData("OK|No", false, 21, 0, false)]
    [InlineData("OK|OK", true, 21, 0, false)]
    [InlineData("OK|OK", false, 0, 0, false)]
    public async Task OnlyObservedProductiveSequencesBecomeTentativeMeans(string results, bool alreadyVisible,
        int relief, int delay, bool learned)
    {
        var profile = Profile with { Links = [new("m", "probe", "b", 95, "use", relief)] };
        await using var r = await Rig.Start(results, profile: profile);
        await r.Send(StartAt(1));
        if (alreadyVisible) await r.Send(FinishAt(1));
        var first = await r.Open();
        Assert.Equal(alreadyVisible ? "Direct" : "Await", r.Agenda.Route);
        await r.Perform("绕一圈");
        await r.At(delay * Minute);
        if (!alreadyVisible) await r.Send(FinishAt(1));
        await r.Open();
        Assert.Equal("Direct", r.Agenda.Route);
        Assert.Empty(r.Agenda.Paths);
        await r.Perform("换个方法");
        await r.Send(new("b", 2, "", 0, 0, []));
        await r.Open();
        Assert.Equal(first.Turn, Assert.Single(r.Agenda.Goals).Born);
        Assert.Equal("绕一圈", Assert.Single(r.Desk.Choices));
        Assert.Equal(2, r.Count);
        if (!learned)
        {
            Assert.Empty(r.Agenda.Paths);
            Assert.Equal("Await", r.Agenda.Route);
            return;
        }
        var path = Assert.Single(r.Agenda.Paths);
        Assert.Equal(("m", "绕一圈", "换个方法", 1), (path.Need, path.First, path.Next, path.Times));
        Assert.Equal("Learned", r.Agenda.Route);
        Assert.Equal("绕一圈", Assert.Single(r.Agenda.Steps));
        Assert.DoesNotContain("换个方法", r.Agenda.Voice);
        Assert.Contains("未必", r.Desk.Plan);
        Assert.True(await r.Send(StartAt(2, "different")));
        await r.Open();
        Assert.Equal("Await", r.Agenda.Route);
        Assert.True(await r.Send(StartAt(3)));
        await r.Open();
        Assert.Equal("Learned", r.Agenda.Route);
        await r.Perform("绕一圈");
        await r.Open();
        Assert.Equal("Await", r.Agenda.Route);
        Assert.Equal(r.App.Now.Ticks + 60 * Minute, Assert.Single(r.Agenda.Paths).PauseUntil);
        Assert.Equal(1, Assert.Single(r.Agenda.Goals).Progress);
        Assert.Equal(3, r.Count);
    }

    /// <summary>中间只有一次等待也会打断两步联想。跨窗口不能拼接偶然出现的成功。</summary>
    /// <returns>两项真实经验都保留，不能形成近期可用的探索建议。</returns>
    [Fact]
    public async Task AnInterveningChoiceBreaksTheAssociation()
    {
        await using var r = await Rig.Start(profile: Profile);
        await r.Send(StartAt(1));
        await r.Open();
        await r.Perform("绕一圈");
        var pause = await r.Open();
        Assert.Equal(CallStatus.Committed, await r.Say(pause.Turn, "先等等"));
        await r.Send(FinishAt(1));
        await r.Open();
        await r.Perform("换个方法");
        await r.Open();
        Assert.Equal(2, r.Agenda.Experience.Length);
        Assert.Empty(r.Agenda.Paths);
    }
}
