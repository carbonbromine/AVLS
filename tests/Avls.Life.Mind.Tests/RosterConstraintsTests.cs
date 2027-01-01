// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：核查无效班表、冻结输入、翌日名额、同刻到达和现金不足等装配与执行边界。
// ============================================================================

using Avls.Life.Commerce;
using Avls.Life.Transit;
using Avls.MindLab;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.RosterRig;

namespace Avls.Life.Mind.Tests;

/// <summary>所有参数来自宿主，不允许配置失配变成模拟器内的部分交付。</summary>
public sealed class RosterConstraintsTests
{
    /// <summary>地点不存在、期限不可能或份额越界不得开放工位。</summary>
    /// <param name="site">测试地点。</param>
    /// <param name="open">测试开班时刻。</param>
    /// <param name="close">测试结束时刻。</param>
    /// <param name="limit">测试限额。</param>
    [Theory]
    [InlineData("missing", 540, 550, 1)]
    [InlineData("a", -1, 550, 1)]
    [InlineData("a", 540, 1440, 1)]
    [InlineData("a", 540, 540, 1)]
    [InlineData("a", 540, 543, 1)]
    [InlineData("a", 1438, 1, 1)]
    [InlineData("a", 540, 550, 0)]
    [InlineData("a", 540, 550, 101)]
    public void InvalidShift(string site, int open, int close, int limit) =>
        Assert.Throws<ArgumentException>(() =>
            LifeAssembly.Build(environment: Town(), jobs: [JobAt(site, open, close, limit)]));

    /// <summary>不允许重叠车次、空表、越界、过长和含混的候车机会。</summary>
    /// <param name="variant">配置变体。</param>
    [Theory]
    [InlineData("empty")]
    [InlineData("negative")]
    [InlineData("outside")]
    [InlineData("duplicate")]
    [InlineData("overlap")]
    [InlineData("overnight")]
    [InlineData("lead")]
    [InlineData("day")]
    [InlineData("long")]
    [InlineData("names")]
    public void InvalidTimetable(string variant)
    {
        var schedule = variant switch
        {
            "empty" => new Departures([]),
            "negative" => new([-1]),
            "outside" => new([1440]),
            "duplicate" => new([601, 601]),
            "overlap" => new([602, 601]),
            "overnight" => new([1, 1439]),
            "lead" => new([640], 0),
            "long" => new(Enumerable.Range(1, 25).Select(i => i * 5).ToArray()),
            _ => new([580])
        };
        Link[] links = variant == "names" ? [Express, Express with { Fare = null }] :
            [Express with { Service = schedule, Minutes = variant == "day" ? 1440 : 3 }];
        Assert.Throws<ArgumentException>(() => new TransitPlugin(links));
    }

    /// <summary>受理后的事实以冻结的班表为准，即使调用者保留原数组也不能改发车时间。</summary>
    /// <returns>候车和行程仍使用原先较早的一班。</returns>
    [Fact]
    public async Task FreezesUnsortedService()
    {
        int[] times = [571, 546];
        var env = Hub() with { Links = [Express with { Service = new(times, 3) }] };
        await using var r = await OpenTown(env);
        times[1] = 545;
        env.Links[0] = Express with { Minutes = 80 };
        await Complete(r, Queue, 3 * Minute);
        Assert.Equal("Accepted", await Choose(r, Bus));
        Assert.Equal(Nine + 6 * Minute, Ride(r)!.Departure);
        Assert.Equal(Nine + 9 * Minute, Ride(r)!.Due);
    }

    /// <summary>上一个夜班满额后，新的日班到来即可接单，雇主预算不会随日历恢复。</summary>
    /// <param name="reverse">反向装配验证同时刻预测。</param>
    /// <returns>两班各一份，第二班之后雇主不能再支付。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NextWindowDoesNotCreateCash(bool reverse)
    {
        var env = Town() with { StartHour = 0, Economy = new(0, 2600) };
        await using var r = await OpenTown(env, [JobAt(first: 20, end: 10)], reverse);
        await Complete(r, Work, 4 * Minute);
        Assert.Equal(-24 * Hour + 20 * Minute, Line(r).Window);
        await See(r, "本班已满");
        await r.At(15 * Minute);
        await See(r, "未开班");
        await r.At(20 * Minute);
        await Complete(r, Work, 4 * Minute);
        Assert.Equal(20 * Minute, Line(r).Window);
        Assert.Equal(1, Line(r).Units);
        Assert.Equal(2, Line(r).Total);
        Assert.Equal(2600, Money(r).Balance);
        Assert.Equal(0, Money(r).Treasury);
        await See(r, "暂无单");
        Assert.DoesNotContain(Work, r.Desk.Choices);
    }

    /// <summary>到站与开班同一刻，既不能提前拿到资格，也不能漏发可做的现场岗位。</summary>
    /// <param name="reverse">场地和工作按相反顺序注册。</param>
    /// <returns>成功抵达后可按本人意愿接单。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArrivalAtOpening(bool reverse)
    {
        await using var r = await OpenTown(Town(), [JobAt("b", first: 543)], reverse);
        Assert.Equal("Accepted", await Choose(r, "乘车到屋内"));
        await Advance(r, 3 * Minute - 1);
        Assert.Equal("enroute", MapOf(r).Here);
        Assert.Null(Line(r).Last);
        await Advance(r, 1);
        Assert.Equal(Nine + 3 * Minute, Ride(r)!.ArrivedAt);
        await Complete(r, Work, 4 * Minute);
        Assert.Equal("Paid", Duty(r).Result);
    }

    /// <summary>另一处的工具和工位都不能在本地使用，技能可通过远程练习满足。</summary>
    /// <returns>缺级时不能开始，练习本身没有报酬。</returns>
    [Fact]
    public async Task TrainingAloneIsNotAttendance()
    {
        var j = JobAt() with { Minimum = 1, EstimatedPayFen = 1475 };
        await using var r = await OpenTown(Town(), [j]);
        var first = await See(r, "练习分装");
        Assert.DoesNotContain(Work, r.Desk.Choices);
        Assert.Contains("约14.75元", first.Text);
        Assert.DoesNotContain("13.00元", first.Text);
        await Complete(r, "练习分装", 2 * Minute);
        Assert.Null(Line(r).Last);
        Assert.Empty(Money(r).Recent);
        await Complete(r, Work, 4 * Minute);
        Assert.Equal(1300, Assert.Single(Money(r).Recent).Fen);
    }
}
