// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：复核到岗、同刻结薪、资格复验、过期与工作名额的反例。
// ============================================================================

using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Mind;
using Avls.Life.World;
using Avls.MindLab;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.RosterRig;

namespace Avls.Life.Mind.Tests;

/// <summary>有工作信息不等于已经在场。用真实生理、通行和分配确定能否赚到这笔工资。</summary>
public sealed class ShiftTests
{
    /// <summary>同一份工先要买到工具、取得技能，再到场。买完工具差一分钱时不能赊票。</summary>
    /// <param name="cash">两份初始条件仅改变一分钱。</param>
    /// <param name="canBoard">买工具之后能否再付清车费。</param>
    /// <returns>拒付保留已购的物品和技能，但改坐慢车来不及领工资。</returns>
    [Theory]
    [InlineData(300, true)]
    [InlineData(299, false)]
    public async Task ToolsAndFareDrawOnTheSameCash(int cash, bool canBoard)
    {
        var equipment = new Goods("scanner", "扫描笔", "a", 1, 180, Tool: "扫码器",
            Price: new("pen", "设备行", 100), PickupSeconds: 30);
        var env = Map(equipment) with { Links = Hub().Links, Economy = new(cash, 1300) };
        var job = JobAt("b", end: 555) with { Minimum = 1, RequiredTool = "扫码器" };
        await using var r = await OpenTown(env, [job]);
        await Complete(r, "花1.00元买一份扫描笔", 30 * Second);
        await Complete(r, "练习分装", 2 * Minute);
        Assert.Equal(1, Assert.Single(Money(r).Skills).Level);
        Assert.Equal(180, Space(r).Grams);
        Assert.Null(Line(r).Last);
        Assert.Empty(Money(r).Recent);
        await r.At(Nine + 3 * Minute);
        Assert.Equal(canBoard ? "Accepted" : "Declined", await Choose(r, Bus));
        var account = Money(r);
        var payments = account.Market!.Recent;
        Assert.Equal(2, payments.Length);
        Assert.True(payments[0].Paid);
        Assert.Equal(canBoard, payments[1].Paid);
        Assert.Equal(canBoard ? 300 : 100, account.Market.Spent);
        Assert.Equal(canBoard ? 0 : 199, account.Balance);
        if (canBoard)
        {
            Assert.Equal(payments[1].OperationKey, Ride(r)!.OperationKey);
            await r.At(Ride(r)!.Due);
            await Complete(r, Work, 4 * Minute);
            Assert.Equal(1300, Money(r).Balance);
            Assert.Equal(0, Money(r).Treasury);
            Assert.Equal(Duty(r).OperationKey, Assert.Single(Money(r).Recent).OperationKey);
        }
        else
        {
            Assert.Equal("a", MapOf(r).Here);
            Assert.Null(Ride(r));
            Assert.Equal("Accepted", await Choose(r, "坐慢车到屋内"));
            await Advance(r, 14 * Minute);
            await See(r, "未开班");
            Assert.DoesNotContain(Work, r.Desk.Choices);
            Assert.Null(Line(r).Last);
            Assert.Empty(Money(r).Recent);
            Assert.Equal(1300, Money(r).Treasury);
            Assert.Equal(199, Money(r).Balance);
        }
        Assert.Equal("b", MapOf(r).Here);
        Assert.Equal("bag", Item(r, "scanner").Location);
        Assert.Equal(1, Item(r, "scanner").Left);
        Assert.Equal(1, Assert.Single(Money(r).Skills).Level);
        Assert.Equal(2, Money(r).Market!.Recent.Length);
    }

    /// <summary>同样的工作资格和资金，两条通行路径只有实际来得及的一条能够接单。</summary>
    /// <param name="reverse">是否反向安装插件。</param>
    /// <returns>等待和票款发生在不同的根，工资与原考勤核对。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommuteHasAnOpportunityCost(bool reverse)
    {
        Job[] jobs = [JobAt("b", end: 555)];
        await using var fast = await OpenTown(Hub(), jobs, reverse);
        await using var slow = await OpenTown(Hub(), jobs, reverse);
        var view = await See(fast, "分拣");
        Assert.Contains("屋内", view.Text);
        Assert.Contains("未到场", view.Text);
        Assert.DoesNotContain(Work, fast.Desk.Choices);
        Assert.Equal("Running", await Choose(fast, Queue));
        Assert.Equal("Accepted", await Choose(slow, "坐慢车到屋内"));
        await Advance(fast, Nine + 3 * Minute - fast.App.Now.Ticks);
        Assert.Equal("Completed", fast.Review.Stage);
        Assert.Equal("a", MapOf(fast).Here);
        Assert.Equal(350, Money(fast).Balance);
        Assert.Equal("Accepted", await Choose(fast, Bus));
        Assert.Equal("enroute", MapOf(fast).Here);
        Assert.Equal(150, Money(fast).Balance);
        await Advance(fast, Nine + 9 * Minute - fast.App.Now.Ticks);
        await Advance(slow, 14 * Minute);
        Assert.Equal("b", MapOf(fast).Here);
        Assert.Equal("b", MapOf(slow).Here);
        await See(slow, "已过最晚开工时刻");
        Assert.DoesNotContain(Work, slow.Desk.Choices);
        Assert.Null(Line(slow).Last);
        Assert.Empty(Money(slow).Recent);
        await Complete(fast, Work, 4 * Minute);
        Assert.Equal("Paid", Duty(fast).Result);
        Assert.Equal(1450, Money(fast).Balance);
        Assert.Equal(350, Money(slow).Balance);
        Assert.Equal(Duty(fast).OperationKey, Assert.Single(Money(fast).Recent).OperationKey);
    }

    /// <summary>最晚开工点包含最后一个有效刻度。已经受理的原工单在闭班同刻足额结清。</summary>
    /// <param name="reverse">两种安装顺序必须相同。</param>
    /// <param name="split">是否逐分钟推进。</param>
    /// <returns>任何不足一刻的投入都还不能结算。</returns>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ExactFinish(bool reverse, bool split)
    {
        await using var r = await OpenTown(Town(), [JobAt(end: 544)], reverse);
        Assert.Equal("Running", await Choose(r, Work));
        Assert.Equal(Nine, Duty(r).StartedAt);
        Assert.Equal(Nine + 4 * Minute, Duty(r).FinishBy);
        if (split)
            for (int i = 0; i < 3; i++) await Advance(r, Minute);
        await Advance(r, Nine + 4 * Minute - 1 - r.App.Now.Ticks);
        Assert.Empty(Money(r).Recent);
        Assert.Equal(4 * Minute - 1, Duty(r).Effective);
        await Advance(r, 1);
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Equal(Duty(r).ClosesAt, Duty(r).EndedAt);
        Assert.Equal("Paid", Duty(r).Result);
        Assert.Equal(1, Line(r).Units);
        Assert.Equal(1, Line(r).Total);
        await Advance(r, Minute);
        Assert.Single(Money(r).Recent);
    }

    /// <summary>晚一个刻度到达，就算手里还拿着刚才的观察也不能拿到工作。</summary>
    /// <returns>原窗口失效，业务上没有任何开工和发薪。</returns>
    [Fact]
    public async Task MissedByOneTick()
    {
        await using var r = await OpenTown(Town(), [JobAt(end: 544)]);
        var seen = await See(r, Work);
        Assert.Contains(Work, r.Desk.Choices);
        await r.At(Nine + 1);
        Assert.Equal(0, r.Seen.Turn);
        Assert.NotEqual(CallStatus.Committed, await r.Say(seen.Turn, Work));
        await See(r, "已过最晚开工时刻");
        Assert.DoesNotContain(Work, r.Desk.Choices);
        Assert.Null(Line(r).Last);
        Assert.Empty(Money(r).Recent);
    }

    /// <summary>同一班只能完成规定份数，午夜不重置。下一个开班独立给出机会。</summary>
    /// <param name="reverse">调换注册顺序。</param>
    /// <returns>只在真实开始的一班归集付款。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MidnightHasOneQuota(bool reverse)
    {
        await using var r = await OpenTown(Town() with { StartHour = 23 },
            [JobAt(first: 1380, end: 90, limit: 2)], reverse);
        await Complete(r, Work, 4 * Minute);
        await Advance(r, Hour);
        Assert.Equal(1, Line(r).Units);
        await Complete(r, Work, 4 * Minute);
        Assert.Equal(23 * Hour, Line(r).Window);
        Assert.Equal(2, Line(r).Units);
        await See(r, "本班已满");
        Assert.DoesNotContain(Work, r.Desk.Choices);
        Assert.Equal(2, Money(r).Recent.Length);
    }

    /// <summary>跨日开班前身处同一地点，正确计算前一日开班产生的负起点。</summary>
    /// <returns>工资只所属一个班次。</returns>
    [Fact]
    public async Task PreviousNight()
    {
        await using var r = await OpenTown(Town() with { StartHour = 0 }, [JobAt(first: 1380, end: 30)]);
        await Complete(r, Work, 4 * Minute);
        Assert.Equal(-Hour, Line(r).Window);
        Assert.Equal(30 * Minute, Duty(r).ClosesAt);
    }

    /// <summary>在开班前学到的技能改变同一班次的可接取范围，不提前发钱。</summary>
    /// <returns>熟练一级比尚未练习者晚一分钟仍可开工。</returns>
    [Fact]
    public async Task LearningChangesLatestStart()
    {
        var job = JobAt(first: 543, end: 548);
        await using var quick = await OpenTown(Town(), [job]);
        await using var slow = await OpenTown(Town(), [job]);
        await Complete(quick, "练习分装", 2 * Minute);
        Assert.Empty(Money(quick).Recent);
        await quick.At(Nine + 4 * Minute + 5 * Second);
        await slow.At(quick.App.Now.Ticks);
        await See(slow, "已过最晚开工时刻");
        Assert.DoesNotContain(Work, slow.Desk.Choices);
        await Complete(quick, Work, 3 * Minute);
        Assert.Equal(3 * Minute, Duty(quick).Effective);
        Assert.Equal("Paid", Duty(quick).Result);
    }
}
