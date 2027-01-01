// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：检验自主追求、复盘时钟和个人差异，全部使用没有业务含义的需要与感知。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Dm;
using Avls.Life.Mind;
using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>核对目标从何而来，哪些状态只读，到期后能否独立重新考虑。</summary>
public sealed class GoalFormationTests
{
    private const long Hour = TimeSpan.TicksPerHour;
    private static Direction Next(Rig r) => r.Driver.Query(new("lc.dm.next")).Result.ReadAs<Direction>();
    private static RecordedProfile Simple(int strength, PlanningPolicy policy) =>
        new([new("z", "理清自己的思绪", 100, strength)], [], Reactivity: 0, Planning: policy);

    /// <summary>无任何外界证据也能形成方向，复盘必须消费观察才能核销。旧追求到期不会立刻重建。</summary>
    /// <returns>无人替角色采取行动。只有真实窗口能写下目标，经过冷静期会出现新的身份。</returns>
    [Fact]
    public async Task UnmetNeedCanOutliveAWindowWithoutMakingUpActions()
    {
        var policy = new PlanningPolicy(35, 12, 60, 2);
        await using var r = await Rig.Start(profile: Simple(35, policy));
        Assert.Equal(CallStatus.Unauthorized, r.Actor.Query(new("lc.mind.purpose")).Status);
        long revision = r.App.Revision;
        Assert.Equal("Need", Next(r).Cause);
        Assert.Null(r.Purpose.Last);
        Assert.Equal(revision, r.App.Revision);
        var initial = await r.Open();
        var goal = Assert.Single(r.Agenda.Goals);
        Assert.Equal("Waiting", goal.Status);
        Assert.Equal((initial.Turn, 0L, 48 * Hour, Hour), (goal.Born, goal.Since, goal.Until, goal.ReviewAt));
        Assert.Contains("理清自己的思绪", initial.Text);
        Assert.DoesNotContain("Waiting", initial.Text);
        Assert.Empty(r.Desk.Choices);
        Assert.Empty(r.Agenda.Steps);
        Assert.Equal("suggested", r.Desk.Mode);
        Assert.Equal(CallStatus.Committed, await r.Say(initial.Turn, "先等等"));
        Assert.Equal("GoalReview", Next(r).Cause);
        Assert.Equal(Hour, Next(r).At);
        await r.At(Hour - 1);
        Assert.Equal(0, (await r.Open()).Turn);
        await r.At(Hour);
        var expired = await r.Open();
        Assert.True(r.Agenda.Review);
        var frozen = JsonSerializer.Serialize(r.Agenda);
        Assert.Equal(expired, await r.Open());
        Assert.Equal(frozen, JsonSerializer.Serialize(r.Agenda));
        await r.At(Hour + 2 * TimeSpan.TicksPerMinute);
        Assert.Equal(CallStatus.Rejected, await r.Say(expired.Turn, "碰一下"));
        Assert.Equal("GoalReview", Next(r).Cause);
        var renewed = await r.Open();
        Assert.True(r.Agenda.Review);
        Assert.Equal(goal.Born, Assert.Single(r.Agenda.Goals).Born);
        await r.Say(renewed.Turn, "先等等");
        Assert.Equal(r.App.Now.Ticks + Hour, Next(r).At);

        await r.At(48 * Hour);
        var due = await r.Open();
        Assert.Equal("Expired", Assert.Single(r.Agenda.Goals).Status);
        Assert.Empty(r.Agenda.Focus);
        Assert.Equal("empty", r.Desk.Mode);
        await r.Say(due.Turn, "先等等");
        Assert.Equal(49 * Hour, Next(r).At);
        await r.At(49 * Hour);
        var next = await r.Open();
        var again = Assert.Single(r.Agenda.Goals);
        Assert.Equal((next.Turn, 49 * Hour, 0), (again.Born, again.Since, again.Progress));
        Assert.Equal(0, r.Count);
    }

    /// <summary>目标正好到期时要保留尚未消费的复盘，即使活跃目标已被移出竞争。</summary>
    /// <returns>无人答复的窗口失效后仍会再开一次，真正消费后才进入冷静期。</returns>
    [Fact]
    public async Task DeadlineReviewRemainsDueWhenTheLastGoalExpired()
    {
        await using var r = await Rig.Start(profile: Simple(80, new(ReviewMinutes: 60, HorizonDays: 1)));
        await r.Say((await r.Open()).Turn, "先等等");
        await r.At(24 * Hour);
        var lost = await r.Open();
        Assert.Equal("Expired", Assert.Single(r.Agenda.Goals).Status);
        Assert.True(r.Agenda.Review);
        await r.At(24 * Hour + 2 * TimeSpan.TicksPerMinute);
        Assert.Equal(r.App.Now.Ticks, Next(r).At);
        var recovered = await r.Open();
        Assert.True(recovered.Turn > lost.Turn);
        Assert.True(r.Agenda.Review);
        Assert.Equal("Expired", Assert.Single(r.Agenda.Goals).Status);
        await r.Say(recovered.Turn, "先等等");
        Assert.Equal(25 * Hour, Next(r).At);
    }

    /// <summary>新的形成阈值可以早于、介于或晚于既有的动机提醒，保持每一档的准确边界。</summary>
    /// <param name="threshold">目标形成点。</param>
    /// <returns>提前一刻不能唤醒，跨档不多次创建。增长速率不能整除刻度。</returns>
    [Theory]
    [InlineData(35)]
    [InlineData(50)]
    [InlineData(70)]
    [InlineData(80)]
    [InlineData(95)]
    [InlineData(100)]
    public async Task FormationAndDriveClocksAreIndependent(int threshold)
    {
        const long period = 10 * TimeSpan.TicksPerMinute + 3;
        var profile = Simple(0, new(threshold)) with { Needs = [new("z", "找点方向", 100, Rise: TimeSpan.FromTicks(period))] };
        await using var r = await Rig.Start(profile: profile);
        long born = 0;
        foreach (int key in new[] { 50, 80, threshold }.Distinct().Order())
        {
            long boundary = (key * period + 99) / 100;
            Assert.Equal(boundary, Next(r).At);
            await r.At(boundary - 1);
            Assert.Equal(0, (await r.Open()).Turn);
            await r.At(boundary);
            var view = await r.Open();
            if (key == threshold) born = view.Turn;
            Assert.Equal(key, Assert.Single(r.LastFocus.Needs).Strength);
            if (key < threshold) Assert.Empty(r.Agenda.Goals);
            else Assert.Equal(born, Assert.Single(r.Agenda.Goals).Born);
            await r.Say(view.Turn, "先等等");
        }
        Assert.Equal("GoalReview", Next(r).Cause);
    }

    /// <summary>相同环境与需要，只有当情绪足够强才跨过形成阈值，后续情绪消退不会立即放弃。</summary>
    /// <param name="reactivity">敏感度。</param>
    /// <returns>无业务关联的负性感受只通过本人的情感影响目标得分。</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task FeelingCanChangeFormationWithoutChangingNeed(int reactivity)
    {
        await using var r = await Rig.Start(profile: Simple(48, new()) with { Reactivity = reactivity });
        Assert.True(await r.Send(Rig.Signal(score: 80, actionable: false) with { Tone = -80 }));
        var view = await r.Open();
        Assert.Equal(48, Assert.Single(r.LastFocus.Needs).Strength);
        Assert.Equal(reactivity == 0 ? "" : "z", r.Agenda.Focus);
        await r.Say(view.Turn, "先等等");
        await r.At(Hour / 2);
        await r.Open();
        Assert.Equal(new Affect(0, 0, 0), r.Dynamics.Feeling);
        if (reactivity == 0) Assert.Empty(r.Agenda.Goals);
        else Assert.Equal(48, Assert.Single(r.Agenda.Goals).Score);
    }

    /// <summary>过往成功能使本来不够迫切的愿望成为追求，却不能倒记成新目标的进度。</summary>
    /// <param name="result">相同个人选择的不同实际结果。</param>
    /// <returns>只改变实际结果，驱动力和情绪始终相同。</returns>
    [Theory]
    [InlineData("OK")]
    [InlineData("No")]
    public async Task ExperienceCanCreateAGoalWithoutRetroactiveCredit(string result)
    {
        var profile = Simple(42, new()) with { Links = [new("z", "probe", "a", 100, "use")] };
        await using var r = await Rig.Start(result, profile: profile);
        await r.Send(Rig.Signal());
        var first = await r.Open();
        Assert.Empty(r.Agenda.Goals);
        await r.Say(first.Turn, "碰一下");
        await r.At();
        await r.Reconcile();
        var second = await r.Open();
        Assert.Equal(42, Assert.Single(r.LastFocus.Needs).Strength);
        Assert.Equal(new Affect(0, 0, 0), r.Dynamics.Feeling);
        if (result == "OK")
        {
            var goal = Assert.Single(r.Agenda.Goals);
            Assert.Equal((second.Turn, 0, 0), (goal.Born, goal.Progress, goal.Setbacks));
        }
        else Assert.Empty(r.Agenda.Goals);
        Assert.Equal(1, r.Count);
    }

    /// <summary>拒绝无法收敛或无限增长的尺度，兼容未启用策略的原有个人模型。</summary>
    /// <returns>异常必须在运行前出现，缺省策略不产生额外持久状态。</returns>
    [Fact]
    public async Task InvalidPoliciesCannotStart()
    {
        PlanningPolicy[] broken = [new(19, 0), new(101), new(40, 40), new(SettleAt: -1), new(ReviewMinutes: 4),
            new(ReviewMinutes: 1441), new(HorizonDays: 0), new(HorizonDays: 31), new(PracticeMinutes: 0),
            new(PracticeMinutes: 1441), new(MemoryDays: 1), new(MemoryDays: 91)];
        foreach (var policy in broken)
            await Assert.ThrowsAsync<ArgumentException>(() => Rig.Start(profile: Simple(80, policy)));
        await Assert.ThrowsAsync<ArgumentException>(() => Rig.Start(profile: new RecordedProfile([], [], Planning: new())));
        await using var r = await Rig.Start(profile: Simple(80, new()) with { Planning = null });
        await r.Open();
        Assert.Null(r.Purpose.Last);
        Assert.Empty(r.Purpose.Experience);
    }
}
