// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：验证外部变化、快照失效、回落重开、期限、反向目标与数量上界，分清达标和个人功劳。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind;
using static Avls.Life.Mind.Tests.ScaleRig;

namespace Avls.Life.Mind.Tests;

/// <summary>目标有独立的可核验条件，计划步数、主观压力和个人贡献不能互相替代。</summary>
public sealed class AchievementTests
{
    /// <summary>进度由本人能看到的最新数量决定，等于阈值即达标。外界帮助不会教会角色一种做法。</summary>
    /// <param name="increase">目标相对起点是增加还是减少。</param>
    /// <param name="extra">实际变化超出目标的数量。</param>
    /// <returns>可改为追求新一轮目标，保留分开的出生轮号。</returns>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 10)]
    [InlineData(false, 0)]
    [InlineData(false, 10)]
    public async Task OutsideHelpAndLoss(bool increase, int extra)
    {
        long start = increase ? 0 : 150;
        long target = increase ? 100 : 50;
        var c = Rule with { Baseline = start, Target = target };
        await using var r = await Start(Profile with { Criteria = [c] });
        Possibility[] options = [Act(amount: increase ? 30 : -30)];
        Assert.True(await r.Send(See(1, start, choices: options)));
        var first = await r.Open();
        Assert.Equal(4, r.Agenda.Steps.Length);
        Assert.True(await r.Send(See(2, target + (increase ? extra : -extra), choices: options)));
        Assert.Equal(CallStatus.Rejected, await r.Say(first.Turn, "沿甲路"));
        var met = await r.Open();
        Assert.Contains("已经达到了", met.Text);
        Assert.Equal("Reached", Assert.Single(r.Valuation.Readings).Transition);
        Assert.Empty(r.Agenda.Steps);
        Assert.Equal("Achieved", Assert.Single(r.Agenda.Goals).Status);
        Assert.Equal(0, Assert.Single(r.Agenda.Goals).Progress);
        Assert.Equal(90, Assert.Single(r.LastFocus.Needs).Internal);
        Assert.Empty(r.Purpose.Experience);
        Assert.Null(r.Valuation.Received);
        Assert.True(await r.Send(See(3, target, choices: options)));
        await r.Open();
        Assert.Equal("", Assert.Single(r.Valuation.Readings).Transition);
        Assert.Equal(first.Turn, Assert.Single(r.Agenda.Goals).Born);
        Assert.True(await r.Send(See(4, start, choices: options)));
        var again = await r.Open();
        Assert.Equal("Reopened", Assert.Single(r.Valuation.Readings).Transition);
        Assert.Equal(again.Turn, Assert.Single(r.Agenda.Goals).Born);
        Assert.Equal(0, Assert.Single(r.Agenda.Goals).Progress);
        Assert.Equal(4, r.Agenda.Steps.Length);
        Assert.Equal(0, r.Count);
    }

    /// <summary>只凭感到轻松不能判断已经达标。反过来即使仍有较大压力，也必须承认已有达标证据。</summary>
    /// <returns>接近达标后不暴露已经不存在的机会，撤销证据后不能把未知算作已失守。</returns>
    [Fact]
    public async Task PressureIsNotCompletion()
    {
        await using var r = await Start(Profile with { Criteria = [Rule with { FullRelief = 100 }] });
        Assert.True(await r.Send(See(1, 0)));
        long born = (await r.Open()).Turn;
        await Settle(r, See(2, 90, await Attempt(r, 0)));
        Assert.Equal(0, Assert.Single(r.LastFocus.Needs).Internal);
        Assert.Equal("Pursuing", Assert.Single(r.Agenda.Goals).Status);
        Assert.Single(r.Agenda.Steps);
        await Settle(r, See(3, 100, await Attempt(r, 90), []));
        Assert.Equal("Achieved", Assert.Single(r.Agenda.Goals).Status);
        Assert.Equal(born, Assert.Single(r.Agenda.Goals).Born);
        Assert.Empty(r.Agenda.Steps);
        Assert.Equal(CallStatus.Committed, await r.Say(r.Seen.Turn, "先等等"));
        Assert.True(await r.Send(new("a", 4, "", 0, 0, [])));
        Assert.True(await r.Send(Rig.Signal(topic: "b", actionable: false)));
        await r.Open();
        Assert.Equal("Unverified", Assert.Single(r.Agenda.Goals).Status);
        var hidden = Assert.Single(r.Valuation.Readings);
        Assert.Equal("Unknown", hidden.State);
        Assert.Null(hidden.Remaining);
        Assert.Null(hidden.Value);
        var frozen = r.Seen;
        Assert.True(await r.Send(See(5, 85)));
        Assert.Equal(frozen, await r.Open());
        Assert.Equal(CallStatus.Committed, await r.Say(frozen.Turn, "先等等"));
        await r.Open();
        Assert.Equal("Reopened", Assert.Single(r.Valuation.Readings).Transition);
        Assert.Equal(0, Assert.Single(r.Agenda.Goals).Progress);
        Assert.Equal(0, Assert.Single(r.LastFocus.Needs).Internal);
    }

    /// <summary>未入选和恰好到期的版本不能证明达标。过往可见的数值也不能绕过撤回。</summary>
    /// <returns>紧急干扰和新版本决定最早可以声称达标的时刻。</returns>
    [Fact]
    public async Task InformationMustBePerceivedAndLive()
    {
        await using var r = await Start(Profile with { Breadth = 1 });
        Assert.True(await r.Send(See(1, 10)));
        await r.Open();
        Assert.True(await r.Send(Rig.Signal(topic: "c", score: 95, actionable: false)));
        Assert.True(await r.Send(See(2, 100) with { Lifetime = 2 }));
        var distracted = await r.Open();
        Assert.Equal("Unknown", Assert.Single(r.Valuation.Readings).State);
        Assert.DoesNotContain("我看到水平为100格", distracted.Text);
        Assert.DoesNotContain("已经达到了", distracted.Text);
        Assert.Empty(r.Valuation.Choices);
        Assert.NotEqual("Achieved", Assert.Single(r.Agenda.Goals).Status);
        await r.At(2);
        Assert.True(await r.Send(new("c", 2, "", 0, 0, [])));
        var empty = await r.Open();
        Assert.Equal("Unknown", Assert.Single(r.Valuation.Readings).State);
        Assert.True(await r.Send(See(3, 106)));
        Assert.Equal(empty, await r.Open());
        Assert.Equal(CallStatus.Committed, await r.Say(empty.Turn, "先等等"));
        var confirmed = await r.Open();
        Assert.Contains("已经达到了", confirmed.Text);
        Assert.Equal("Confirmed", Assert.Single(r.Valuation.Readings).Transition);
        Assert.Equal("Achieved", Assert.Single(r.Agenda.Goals).Status);
        Assert.Empty(r.Purpose.Experience);
    }

    /// <summary>目标过期与看到达标同刻时，按原期限收尾。当前指标的状态仍然可以真实为达标。</summary>
    /// <returns>不向旧目标追认成功，也不虚构新的追求。</returns>
    [Fact]
    public async Task DeadlineDoesNotMoveWhenAnObservationArrives()
    {
        await using var r = await Start(Profile with { Planning = new(HorizonDays: 1) });
        Assert.True(await r.Send(See(1, 50)));
        await r.Say((await r.Open()).Turn, "先等等");
        await r.At(TimeSpan.TicksPerDay);
        Assert.True(await r.Send(See(2, 100)));
        await r.Open();
        Assert.Equal("Expired", Assert.Single(r.Agenda.Goals).Status);
        Assert.Equal("Met", Assert.Single(r.Valuation.Readings).State);
        Assert.Empty(r.Agenda.Steps);
        Assert.Equal(0, r.Count);
    }

    /// <summary>非负领域量允许长整型边界。反向追求、上取整和意外程度均不得溢出。</summary>
    /// <param name="decrease">需要朝较小值努力。</param>
    /// <returns>保留完整预计次数而近期安排始终受限。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExtremeUnits(bool decrease)
    {
        long start = decrease ? long.MaxValue : 0;
        long finish = decrease ? 0 : long.MaxValue;
        await using var r = await Start(Profile with { Criteria = [Rule with { Target = finish, Baseline = start }] });
        Assert.True(await r.Send(See(1, start, choices: [Act(amount: decrease ? -1 : 1)])));
        await r.Open();
        Assert.Equal(long.MaxValue, Assert.Single(r.Valuation.Choices).Repetitions);
        Assert.Equal(6, r.Agenda.Steps.Length);
        await Settle(r, See(2, finish, await Attempt(r, start)));
        Assert.Equal(70, r.Valuation.Received!.Relief);
        Assert.Equal(finish - start, r.Valuation.Received.Delta);
        Assert.Equal(99, r.Valuation.Received.Surprise);
        Assert.Equal("Achieved", Assert.Single(r.Agenda.Goals).Status);
    }

    /// <summary>相同总增长拆成小额反馈，取整不会吃掉每一笔微小贡献，也不能重复奖励已经跨过的部分。</summary>
    /// <returns>对比单次和多次实际结算的最后压力。</returns>
    [Fact]
    public async Task SmallChangesAccumulateAtEndpoints()
    {
        foreach (long[] amounts in new long[][] { [10], [1, 2, 3, 4, 5, 6, 7, 8, 9, 10] })
        {
            await using var r = await Start();
            Assert.True(await r.Send(See(1, 0)));
            await r.Open();
            long previous = 0;
            int total = 0;
            foreach (long value in amounts)
            {
                await Settle(r, See(r.Count + 2, value, await Attempt(r, previous)));
                total += r.Valuation.Received!.Relief;
                previous = value;
            }
            Assert.Equal(7, total);
            Assert.Equal(83, Assert.Single(r.Dynamics.Needs).Internal);
        }
    }
}
