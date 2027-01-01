// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：核实策略配置范围、观察隔离以及关闭影响后的兼容性。
// ============================================================================

using Avls.Framework;
using static Avls.Life.Mind.Tests.IdentityRig;
using static Avls.Life.Mind.Tests.ValueFormationRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;


/// <summary>验证新机制必须显式启用，也能保持旁观。</summary>
public sealed class ValueFormationBoundaryTests
{
    private static void Reject(RecordedProfile profile)
    {
        var e = Assert.Throws<ArgumentException>(() => new RecordedMindPlugin([new("probe", "a", 100, ["use", "try"])],
            "probe", "这是我自己的生活。", profile: profile));
        Assert.Equal("profile", e.ParamName);
    }

    /// <summary>缺少人格连续性、负采纳、越界时间与不可比的压力阈值均在装配时拒绝。</summary>
    [Fact]
    public void OnlyValidPoliciesCanBeUsed()
    {
        var p = CreateProfile();
        Reject(p with { Identity = null });
        FormationPolicy[] invalid = [new(-1), new(101), new(50, 0), new(50, 25), new(0, 1, 19), new(100, 24, 81)];
        foreach (var policy in invalid) Reject(p with { Formation = policy });
    }

    /// <summary>对同一段生活逐窗比较未启用和只记录的两人。</summary>
    /// <returns>核实主观语言、排序、情绪和计划完全相同，且角色身份不能直接读写原则。</returns>
    [Fact]
    public async Task LearningAndApplyingAreIndependent()
    {
        var p = CreateProfile(0);
        await using var prior = await Two(p with { Formation = null });
        await using var observer = await Two(p);
        Assert.Equal(CallStatus.Unauthorized, observer.Actor.Query(new("lc.mind.values")).Status);
        Assert.Equal(CallStatus.Unauthorized, observer.Actor.Query(new("lc.mind.value_decision")).Status);
        Assert.Throws<InvalidOperationException>(() => ValueDevelopment.Read(observer.Actor));
        for (int i = 1; i <= 5; i++)
        {
            await prior.At(i * Day);
            await observer.At(i * Day);
            var a = await prior.Offer(i);
            var b = await observer.Offer(i);
            Assert.Equal(a.Text, b.Text);
            Assert.Equal(prior.Agenda.Goals, observer.Agenda.Goals);
            Assert.Equal(prior.Agenda.Steps, observer.Agenda.Steps);
            Assert.Equal(prior.LastFocus.Feeling, observer.LastFocus.Feeling);
            Assert.False(observer.Desk.CanName);
            Assert.Equal(CallStatus.Rejected, await observer.Submit(b.Turn, "先等等", "随心而为"));
            await prior.Perform(Path("try", i).Phrase);
            await observer.Perform(Path("try", i).Phrase);
            Assert.Empty(observer.Decision().Voice);
            Assert.All(observer.Decision().Adjustments, a => Assert.Equal(0, a.Points));
        }
        Assert.Empty(prior.Values().Principles);
        Assert.Null(prior.Values().Current);
        Assert.Null(prior.Values().Last);
        Assert.Empty(prior.Values().Recent);
        Assert.Equal(-3, observer.Rule().Priority);
        Assert.Equal(5, observer.Count);
    }

    /// <summary>强烈不适屏蔽本人偏好和学习，感受消退后重新考虑。</summary>
    /// <param name="tone">外界迹象的负面程度。</param>
    /// <returns>检查保护阈值两侧的选择归因。</returns>
    [Theory]
    [InlineData(-79)]
    [InlineData(-80)]
    [InlineData(-100)]
    public async Task AcuteFeelingsSuspendBothUseAndLearning(int tone)
    {
        var p = CreateProfile();
        await using var r = await Two(p with { Links = [.. p.Links, new("alpha", "probe", "c", 100)] });
        await r.Practice(false);
        Assert.True(await r.Send(Rig.Signal(topic: "c", score: 100, actionable: false, life: Gap) with { Tone = tone }));
        await r.Pick(3);
        bool guarded = tone <= -80;
        Assert.Equal(guarded, r.Decision().Guarded);
        Assert.Equal(guarded, r.Decision().Conflicts.Length == 0);
        Assert.Equal(guarded, r.Decision().Naming is null);
        Assert.Equal(guarded ? 2 : 3, r.Values().Recent.Length);
        await r.Pick(4);
        Assert.False(r.Decision().Guarded);
        Assert.Equal(-3, Assert.Single(r.Decision().Conflicts).Shift);
        Assert.Equal(guarded ? 3 : 4, r.Values().Recent.Length);
    }
}
