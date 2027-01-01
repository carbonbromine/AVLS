// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：在相同物理条件下区分公告内容与实际许可，检查跨日和本人技能对时间的影响。
// ============================================================================

using Avls.Life.Transit;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.RosterRig;

namespace Avls.Life.Mind.Tests;

/// <summary>交通只发布预计抵达，岗位只发布本人可用的连续工时。是否赶路由本人决定。</summary>
public sealed class PostingTests
{
    /// <summary>公告可选择是否明示时刻，不因加印预计抵达而放宽上车条件或发出外地开工许可。</summary>
    /// <param name="posted">两种公告是否明示推算结果。</param>
    /// <returns>同车次的费用、出发、抵达、到场后的许可及结算完全相同。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishingChangesOnlyTheNotice(bool posted)
    {
        var env = Hub() with { Links = [Express with { Service = new([546], 3, posted) }] };
        var job = JobAt("b");
        await using var r = await OpenTown(env, [job with { Shift = job.Shift! with { PostLastStart = posted } }]);
        Assert.Equal(posted, (await See(r, Queue)).Text.Contains("09:09抵达"));
        Assert.Equal(posted, (await See(r, "未到场")).Text.Contains("最迟09:18开工"));
        Assert.DoesNotContain(Work, r.Desk.Choices);
        await Complete(r, Queue, 3 * Minute);
        Assert.Equal("Accepted", await Choose(r, Bus));
        Assert.Equal(Nine + 9 * Minute, Ride(r)!.Due);
        await r.At(Ride(r)!.Due);
        await Complete(r, Work, 4 * Minute);
        Assert.Equal(1450, Money(r).Balance);
        Assert.Equal("Paid", Duty(r).Result);
    }

    /// <summary>交接跨日时，发车与到达均相对于本次开放登乘的日期。</summary>
    /// <returns>当前时刻与公布时刻采用同一座时钟。</returns>
    [Fact]
    public async Task NextDayTimes()
    {
        var env = Hub() with { StartHour = 23, Links = [Express with { Service = new([1], 4, true) }] };
        await using var r = await OpenTown(env);
        Assert.Contains("23:57开放登乘、次日00:01出发、次日00:04抵达", (await See(r, Queue)).Text);
    }

    /// <summary>学习的实际收益可以把最晚开始时刻从前一天深夜推到次日凌晨。</summary>
    /// <returns>跨日标注和实际截止一起移动，收班时刻保持不变。</returns>
    [Fact]
    public async Task RecomputesForSkill()
    {
        var job = JobAt(first: 1380, end: 3);
        await using var r = await OpenTown(Town() with { StartHour = 23 },
            [job with { Shift = job.Shift! with { PostLastStart = true } }]);
        Assert.Contains("最迟23:59开工", (await See(r, "练习分装")).Text);
        await Complete(r, "练习分装", 2 * Minute);
        Assert.Contains("最迟次日00:00开工", (await See(r, Work)).Text);
        await r.At(24 * Hour);
        await Complete(r, Work, 3 * Minute);
        Assert.Equal(24 * Hour + 3 * Minute, Duty(r).EndedAt);
    }

    /// <summary>拒绝用另一条线路的乘车文字覆盖候车选项。</summary>
    [Fact]
    public void CannotDisguiseRideAsWait() =>
        Assert.Throws<ArgumentException>(() => new TransitPlugin([Express, new("a", "c", Queue, 1)]));
}
