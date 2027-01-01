// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：验证搁置、接回、离岗、丢失工具和误班各自的真实成本与结算归属。
// ============================================================================

using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Mind;
using Avls.Life.World;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.RosterRig;

namespace Avls.Life.Mind.Tests;

/// <summary>原工单的进度只在有资格且仍能按时完成时有效。</summary>
public sealed class ShiftProgressTests
{
    /// <summary>暂停一分钟后接回。最晚新开工线已过，但原工单仍能赶上。</summary>
    /// <param name="reverse">反向注册不改变结果。</param>
    /// <returns>保留原键，只补足剩余三分钟。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResumeAfterNewStartCutoff(bool reverse)
    {
        await using var r = await OpenTown(Town(), [JobAt(end: 546)], reverse, interactive: true);
        Assert.Equal("Running", await Choose(r, Work));
        long original = r.Review.OperationKey;
        var watch = await Control(r, ActionChoice.Pause);
        Assert.Equal(Nine + 6 * Minute, watch.Pulse.FinishBy);
        await r.At(Nine + 2 * Minute + 5 * Second);
        Assert.Equal(Minute, Duty(r).Effective);
        Assert.Equal("OnDuty", Duty(r).Result);
        var view = await See(r, "接着做");
        Assert.Contains("暂停前收到的信息（第1天 09:00:00，条件可能已变）", view.Text);
        Assert.DoesNotContain("练习分装", r.Desk.Choices);
        Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, Work));
        Assert.Equal("Resumed", r.Review.Stage);
        Assert.Equal(original, r.Review.OperationKey);
        await Advance(r, 3 * Minute - 1);
        Assert.Empty(Money(r).Recent);
        await Advance(r, 1);
        Assert.Equal(original, Assert.Single(Money(r).Recent).OperationKey);
        Assert.Equal(4 * Minute, Duty(r).Effective);
        Assert.Equal("Paid", Duty(r).Result);
    }

    /// <summary>中断者与在原地等到过期者都付出过一分钟劳动，均未取得收入。</summary>
    /// <param name="pause">是否先保留工单到截止时刻。</param>
    /// <returns>不同结束原因都不能占掉一份已支付名额。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PaidTimeRequiresCompletion(bool pause)
    {
        await using var r = await OpenTown(Town(), [JobAt(end: 546)], interactive: true);
        Assert.Equal("Running", await Choose(r, Work));
        await Control(r, pause ? ActionChoice.Pause : ActionChoice.Interrupt);
        await Advance(r, Nine + 7 * Minute - r.App.Now.Ticks);
        var last = Duty(r);
        Assert.Equal(pause ? "Expired" : "Interrupted", last.Result);
        Assert.Equal(Minute, last.Effective);
        Assert.Equal(Nine + (pause ? 6 : 1) * Minute, last.EndedAt);
        Assert.Equal(0, Line(r).Units);
        Assert.Empty(Money(r).Recent);
        Assert.Equal(350, Money(r).Balance);
        Assert.Equal(5000, Money(r).Treasury);
    }

    /// <summary>工作期间离场，原班次的已投入部分永久失去资格。重新回来必须新开工。</summary>
    /// <param name="reverse">是否逆序装配。</param>
    /// <returns>同一职位、地点和同一班次都不能把离开的时间算成工作。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeavingAndComingBack(bool reverse)
    {
        await using var r = await OpenTown(Town(), [JobAt()], reverse, true);
        Assert.Equal("Running", await Choose(r, Work));
        var original = r.Review.OperationKey;
        await Control(r, ActionChoice.Pause);
        Assert.Equal("Accepted", await Choose(r, "乘车到屋内"));
        Assert.Equal("Left", Duty(r).Result);
        Assert.Equal(Ride(r)!.BoardedAt, Duty(r).EndedAt);
        Assert.Equal(Minute, Duty(r).Effective);
        await Advance(r, 3 * Minute);
        Assert.Equal("Accepted", await Choose(r, "乘车到庭院"));
        await Advance(r, 2 * Minute);
        Assert.Empty(Money(r).Recent);
        Assert.Equal("Running", await Choose(r, Work));
        Assert.NotEqual(original, Duty(r).OperationKey);
        await Advance(r, 3 * Minute);
        Assert.Empty(Money(r).Recent);
        await Advance(r, Minute);
        Assert.Equal("Paid", Duty(r).Result);
        Assert.Equal(1, Line(r).Units);
        Assert.Single(Money(r).Recent);
    }

    /// <summary>需要特定工具的岗位在暂停时放下工具，即使本人没有离开，也不再具备资格。</summary>
    /// <returns>物件和考勤同根变化，保留已付出时间且没有工资。</returns>
    [Fact]
    public async Task MissingToolEndsAttendance()
    {
        var env = Map(new Goods("kit", "便携扫描仪", "a", 1, 200, Tool: "扫码器")) with { Economy = new(500) };
        var job = JobAt() with { RequiredTool = "扫码器" };
        await using var r = await OpenTown(env, [job], interactive: true);
        await Complete(r, "带上便携扫描仪", 30 * Second);
        Assert.Equal("Running", await Choose(r, Work));
        await Control(r, ActionChoice.Pause);
        await Complete(r, "把便携扫描仪放在这里", 30 * Second);
        Assert.Equal("a", MapOf(r).Here);
        Assert.Equal("MissingTool", Duty(r).Result);
        Assert.Equal(Minute, Duty(r).Effective);
        Assert.Empty(Money(r).Recent);
        Assert.Equal(0, Line(r).Total);
    }

    /// <summary>班次边界和通勤不能撤回一份不需要场地的远程工作。</summary>
    /// <returns>现场岗位变得可选的时刻只影响空闲后新发布的工作。</returns>
    /// <param name="end">短班只剩观察一次的时间，长班留出再看一次的余量。</param>
    [Theory]
    [InlineData(562)]
    [InlineData(580)]
    public async Task RemoteWorkSurvivesAnotherOpening(int end)
    {
        var remote = new Job("layout", "排版", "编排", 0, 3, 5, 650);
        await using var r = await OpenTown(Town(), [remote, JobAt("b", first: 543, end: end)], interactive: true);
        Assert.Equal("Running", await Choose(r, "做一份排版"));
        long key = r.Review.OperationKey;
        await Control(r, ActionChoice.Pause);
        Assert.Equal("Accepted", await Choose(r, "乘车到屋内"));
        await Advance(r, 3 * Minute);
        var view = await See(r, "接着做");
        Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, "做一份排版"));
        Assert.Equal("Resumed", r.Review.Stage);
        await Advance(r, 4 * Minute);
        Assert.Equal(key, Assert.Single(Money(r).Recent).OperationKey);
        Assert.Null(Line(r).Last);
        // 此时正好九点十八，第一眼的注意力落在周围和个人事务。两秒后再看，短班已不够整份投入。
        if (end == 562)
        {
            Assert.Equal(Nine + 18 * Minute, r.App.Now.Ticks);
            var viewBeforeCutoff = await r.Open();
            Assert.DoesNotContain(Work, r.Desk.Choices);
            Assert.Equal(CallStatus.Committed, await r.Say(viewBeforeCutoff.Turn, "先等等"));
            await r.At(r.App.Now.Ticks + 2 * Second);
            await See(r, "已过最晚开工时刻");
            Assert.DoesNotContain(Work, r.Desk.Choices);
            Assert.Null(Line(r).Last);
            return;
        }
        Assert.Equal("Running", await Choose(r, Work));
        Assert.NotEqual(key, Duty(r).OperationKey);
    }
}
