// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：逐刻验证站台候车、登车付款、同名下一班、跨午夜发车和到站位置。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind;
using Avls.Life.Transit;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.RosterRig;

namespace Avls.Life.Mind.Tests;

/// <summary>候车只消耗实际时间，付费只在所选车次允许上车时发生。</summary>
public sealed class ServiceTests
{
    /// <summary>候车到点仍在原处，等待期间身体消耗，提前上车没有提前到达。</summary>
    /// <param name="reverse">站台和交通均与时刻预测相关，反装后仍须一致。</param>
    /// <param name="split">是否把时间切割成数个推进调用。</param>
    /// <returns>候车和乘车使用不同原键，整趟只有一张车票。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task WaitBoardAndArrive(bool reverse, bool split)
    {
        await using var r = await OpenTown(Hub(200), reverse: reverse);
        var before = VitalsOf(r).State;
        var cue = await See(r, Queue);
        Assert.Contains("09:00:00", cue.Text);
        Assert.Contains("09:03开放登车", cue.Text);
        Assert.DoesNotContain(Bus, r.Desk.Choices);
        Assert.Equal("Running", await Choose(r, Queue));
        long waiting = r.Review.OperationKey;
        if (split) await Advance(r, Minute);
        await Advance(r, Nine + 3 * Minute - r.App.Now.Ticks - 1);
        Assert.Equal("Running", r.Review.Stage);
        Assert.Null(Ride(r));
        await Advance(r, 1);
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Equal("a", MapOf(r).Here);
        Assert.Null(Ride(r));
        Assert.Empty(Money(r).Market!.Recent);
        Assert.True(VitalsOf(r).State.Water < before.Water);
        Assert.Equal("Accepted", await Choose(r, Bus));
        var ticket = Assert.Single(Money(r).Market!.Recent);
        var ride = Assert.IsType<RideRecord>(Ride(r));
        Assert.NotEqual(waiting, ride.OperationKey);
        Assert.Equal(ticket.OperationKey, ride.OperationKey);
        Assert.Equal(ride.BoardedAt, ticket.At);
        Assert.Equal(Nine + 6 * Minute, ride.Departure);
        Assert.Equal(Nine + 9 * Minute, ride.Due);
        Assert.Equal("enroute", MapOf(r).Here);
        Assert.Equal(0, Money(r).Balance);
        if (split) await Advance(r, ride.Departure - r.App.Now.Ticks);
        await Advance(r, ride.Due - r.App.Now.Ticks - 1);
        Assert.Null(Ride(r)!.ArrivedAt);
        Assert.Equal("enroute", MapOf(r).Here);
        await Advance(r, 1);
        Assert.Equal(ride.Due, Ride(r)!.ArrivedAt);
        Assert.Equal("b", MapOf(r).Here);
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Single(Money(r).Market!.Recent);
    }

    /// <summary>仅提前一个刻度仍能登车，恰到发车时点就只能等下一班。</summary>
    /// <param name="offset">相对发车的时间偏移。</param>
    /// <returns>票款和行程都只能归给实际登上的一班。</returns>
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task DepartureIsExclusive(int offset)
    {
        await using var r = await OpenTown(Hub());
        await r.At(Nine + 6 * Minute + offset);
        var view = await See(r, "乘快车");
        if (offset < 0)
        {
            Assert.Contains(Bus, r.Desk.Choices);
            Assert.Equal("Accepted", await Choose(r, Bus));
            Assert.Equal(Nine + 6 * Minute, Ride(r)!.Departure);
            Assert.Equal(150, Money(r).Balance);
        }
        else
        {
            Assert.Contains("09:16发车", view.Text);
            Assert.DoesNotContain(Bus, r.Desk.Choices);
            Assert.Contains(Queue, r.Desk.Choices);
            Assert.Empty(Money(r).Market!.Recent);
            Assert.Null(Ride(r));
        }
    }

    /// <summary>开门时段紧邻的下一班也不能继承上一班的本人许可。</summary>
    /// <returns>同一句话和同一票价在下一次发车前仍须使用新窗口。</returns>
    [Fact]
    public async Task AdjacentServicesRevokeTheOldChoice()
    {
        var env = Hub() with { Links = [Express with { Service = new([543, 546], 3) }] };
        await using var r = await OpenTown(env);
        await r.At(Nine + 3 * Minute - 1);
        var before = await See(r, Bus);
        Assert.Contains("09:03发车", before.Text);
        await r.At(Nine + 3 * Minute);
        Assert.Equal(0, r.Seen.Turn);
        Assert.NotEqual(CallStatus.Committed, await r.Say(before.Turn, Bus));
        Assert.Empty(Money(r).Market!.Recent);
        Assert.Contains("09:06发车", (await See(r, Bus)).Text);
        Assert.Equal("Accepted", await Choose(r, Bus));
        Assert.Equal(Nine + 6 * Minute, Ride(r)!.Departure);
    }

    /// <summary>发车日跨过零点，不能把午夜一班错算为当天已过的时刻。</summary>
    /// <returns>发车前一天上车，抵达仍以行驶时间计算。</returns>
    [Fact]
    public async Task TomorrowServiceOpensTonight()
    {
        var env = Hub() with { StartHour = 23, Links = [Express with { Service = new([1], 4) }] };
        await using var r = await OpenTown(env);
        await r.At(24 * Hour - 3 * Minute);
        Assert.Equal("Accepted", await Choose(r, Bus));
        Assert.Equal(24 * Hour + Minute, Ride(r)!.Departure);
        await Advance(r, 7 * Minute);
        Assert.Equal(24 * Hour + 4 * Minute, Ride(r)!.ArrivedAt);
    }

    /// <summary>余额不足会得到真实差额，但不会改乘免费路线或从起点离开。</summary>
    /// <returns>等车期间没有预扣和自动改签。</returns>
    [Fact]
    public async Task NoTicketWithoutFunds()
    {
        await using var r = await OpenTown(Hub(199));
        await Complete(r, Queue, 3 * Minute);
        Assert.Empty(Money(r).Market!.Recent);
        Assert.Equal("Declined", await Choose(r, Bus));
        Assert.False(Assert.Single(Money(r).Market!.Recent).Paid);
        await Advance(r, 7 * Minute);
        Assert.Null(Ride(r));
        Assert.Equal(199, Money(r).Balance);
        Assert.Equal("a", MapOf(r).Here);
    }

    /// <summary>候车中途离开。车次本身不受角色决定影响。</summary>
    /// <returns>来车后没有自动接续，也没有收费。</returns>
    [Fact]
    public async Task AbandonWaiting()
    {
        await using var r = await OpenTown(Hub(), interactive: true);
        Assert.Equal("Running", await Choose(r, Queue));
        await Control(r, ActionChoice.Interrupt);
        await Advance(r, 6 * Minute);
        Assert.Empty(Money(r).Market!.Recent);
        Assert.Null(Ride(r));
        Assert.Equal("a", MapOf(r).Here);
        Assert.Contains("09:16发车", (await See(r, Queue)).Text);
    }
}
