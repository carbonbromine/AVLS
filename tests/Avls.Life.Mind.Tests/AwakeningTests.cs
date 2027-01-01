// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：以抽象投影验证认知动因、半开寿命、失能、主动回顾和独立的将来打算。
// ============================================================================

using Avls.Framework;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Mind;

namespace Avls.Life.Mind.Tests;

internal sealed class Responses(params string[] lines) : ICharacter
{
    internal List<string> Heard { get; } = [];

    /// <summary>按测试给出的决定表态，未提供更多决定时只等待。</summary>
    /// <param name="experience">受检的真实主观叙述。</param>
    /// <param name="cancellation">驱动的取消通知。</param>
    /// <returns>单句角色决定。</returns>
    public Task<string> DecideAsync(string experience, CancellationToken cancellation)
    {
        Heard.Add(experience);
        return Task.FromResult(Heard.Count <= lines.Length ? lines[Heard.Count - 1] : "先等等");
    }
}

/// <summary>自主认知不能通过探测完成观察、延长证据或取回权限。</summary>
public sealed class AwakeningTests
{
    private static Direction Next(Rig rig) => rig.Driver.Query(new("lc.dm.next")).Result.ReadAs<Direction>();

    internal static async Task Schedule(Rig rig, TimeSpan at, Impression item, bool abort = false) =>
        Assert.Equal(CallStatus.Accepted,
            (await rig.Driver.ScheduleAsync("probe.inject", at, new { item, abort })).Status);

    /// <summary>驱动只看见判断理由。重复询问不改动轮次、版本、记忆或候选。</summary>
    /// <returns>在同一根上检查授权、回滚和零预算停靠。</returns>
    [Fact]
    public async Task PredictionNeverOpensOrDiscloses()
    {
        await using var r = await Rig.Start();
        Assert.Equal(CallStatus.Unauthorized, r.Actor.Query(new("lc.dm.next")).Status);
        Assert.Equal(CallStatus.Unauthorized, r.Driver.Query(new("lc.mind.wake")).Status);
        Assert.Equal(CallStatus.Unauthorized, r.Actor.Query(new("lc.mind.wake")).Status);
        Assert.Equal("Quiet", Next(r).Cause);
        await r.Send(Rig.Signal("暂时的线索。", score: 85));
        long revision = r.App.Revision;
        var next = Next(r);
        Assert.Equal(DriveMode.Mind, next.Mode);
        Assert.Equal("Urgent", next.Cause);
        Assert.Equal(0, next.At);
        Assert.DoesNotContain("暂时的线索", next.ToString());
        Assert.Equal(next, Next(r));
        await using var s = new MindSession(r.App, new Responses());
        var stop = await s.RunUntilAsync(r.App.Now, maxTurns: 0);
        Assert.Equal(LifeStop.TurnLimit, stop.Stop);
        Assert.Equal(revision, r.App.Revision);
        Assert.Equal(0, r.Seen.Turn);
        Assert.Equal(1, (await r.Open()).Turn);
        Assert.Equal("Window", Next(r).Cause);
        Assert.Equal(1, Assert.Single((await s.RunUntilAsync(TimeSpan.Zero)).Events).Decision!.Turn);
    }

    /// <summary>极短刺激在实际排期点被看到。同刻后到的替换先结清，回滚的强刺激从未进入观察。</summary>
    /// <param name="reverse">是否逆序装配提供者和认知插件。</param>
    /// <returns>核对逻辑刻度、同刻顺序和唯一表态。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExactBoundaryAndSameInstantBatch(bool reverse)
    {
        await using var r = await Rig.Start(reverse: reverse);
        var at = TimeSpan.FromTicks(123456789);
        await Schedule(r, at, Rig.Signal("先来的旧版。"));
        await Schedule(r, at, Rig.Signal("同时刻的新版。", version: 2, life: 1));
        await Schedule(r, at, Rig.Signal("已经回滚。", "c", score: 100), abort: true);
        var role = new Responses();
        await using var s = new MindSession(r.App, role);
        var run = await s.RunUntilAsync(TimeSpan.FromDays(3));
        Assert.Equal(LifeStop.Horizon, run.Stop);
        Assert.Equal(at, Assert.Single(run.Events).At);
        Assert.Equal("Quiet", run.Next!.Cause);
        string heard = Assert.Single(role.Heard);
        Assert.Contains("同时刻的新版", heard);
        Assert.DoesNotContain("旧版", heard);
        Assert.DoesNotContain("已经回滚", heard);
        Assert.Equal(0, r.Count);
    }

    /// <summary>意识门关闭后，短线索不能在醒来时复活。仍有效的弱投影等到真正醒来才被编入经历。</summary>
    /// <returns>核对睡眠全程和苏醒边界。</returns>
    [Fact]
    public async Task NoAwarenessUntilProviderRestoresWidth()
    {
        await using var r = await Rig.Start();
        await r.Driver.ExecuteAsync(new("probe.span"), new { width = 0 });
        var wake = TimeSpan.FromHours(7);
        await Schedule(r, TimeSpan.FromHours(1), Rig.Signal("短暂强刺激。", score: 99));
        await Schedule(r, TimeSpan.FromHours(6), Rig.Signal("醒来还能看到。", "b", score: 1,
            life: TimeSpan.TicksPerHour + 1));
        Assert.Equal(CallStatus.Accepted, (await r.Driver.ScheduleAsync("probe.span", wake, new { width = 1 })).Status);
        var role = new Responses();
        await using var s = new MindSession(r.App, role);
        Assert.Equal("Unconscious", (await s.RunUntilAsync(wake - TimeSpan.FromTicks(1))).Next!.Cause);
        Assert.Empty(role.Heard);
        var run = await s.RunUntilAsync(wake);
        Assert.Equal(wake, Assert.Single(run.Events).At);
        Assert.Contains("醒来还能看到", Assert.Single(role.Heard));
        Assert.DoesNotContain("短暂强刺激", role.Heard[0]);
    }

    /// <summary>已见投影必须在回顾当刻仍有效，新投影也得撑过两次决定间隔。到期的同刻排除。</summary>
    /// <param name="extra">比最早可见时刻多活的刻度。</param>
    /// <returns>核对可见次数及时间。</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task HalfOpenLifetimesCoverPacingAndRevisit(int extra)
    {
        var gap = TimeSpan.FromTicks(11);
        var revisit = TimeSpan.FromTicks(115);
        await using var r = await Rig.Start(rhythm: new(gap, revisit));
        await r.Send(Rig.Signal(life: revisit.Ticks + extra));
        await Schedule(r, TimeSpan.FromTicks(1), Rig.Signal("几乎看不到。", "c", score: 99, life: 10 + extra));
        await using var s = new MindSession(r.App, new Responses());
        var run = await s.RunUntilAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(LifeStop.Horizon, run.Stop);
        Assert.Equal(1 + extra, run.Turns);
        if (extra > 0)
        {
            Assert.Equal(gap, run.Events[1].At);
            Assert.Equal("Urgent", run.Events[1].Cause);
        }
        Assert.Null(run.Next!.At);
        Assert.Equal(0, r.App.PendingWorkCount);
    }

    /// <summary>熟悉环境只在五分钟整重新审视，到期恰好等于十分钟时不再触发。</summary>
    /// <returns>连续运行一整日只有两次实际思考。</returns>
    [Fact]
    public async Task RevisitStopsExactlyAtExpiry()
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal(life: 10 * TimeSpan.TicksPerMinute));
        await using var s = new MindSession(r.App, new Responses());
        var run = await s.RunUntilAsync(TimeSpan.FromDays(1));
        Assert.Equal([TimeSpan.Zero, TimeSpan.FromMinutes(5)], run.Events.Select(x => x.At));
        Assert.Equal("Revisit", run.Events.Last().Cause);
        Assert.Equal(4, run.Steps);
    }

    /// <summary>挂心事项即使已失去证据也能在半小时后唤醒角色。提醒不增加当前可选项或自动执行。</summary>
    /// <returns>核对延后、提醒、放下和静默。</returns>
    [Fact]
    public async Task ReminderNeedsNoLiveEvidenceAndConfersNoAuthority()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal(life: TimeSpan.TicksPerMinute));
        await r.Classify("等会儿再碰一下", "later", 1);
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, "确认这样做"));
        Assert.Equal("Deferred", r.Review.Stage);
        var role = new Responses("等等", "放下这件事", "等等");
        var interpreter = new MeaningInterpreter((_, _, _) => Task.FromResult("""{"kind":"wait","pick":0}"""));
        await using var s = new MindSession(r.App, role, interpreter);
        var run = await s.RunUntilAsync(TimeSpan.FromDays(2));
        Assert.Equal(LifeStop.Horizon, run.Stop);
        var reminder = Assert.Single(run.Events, x => x.Cause == "Reminder");
        Assert.Equal(TimeSpan.FromMinutes(30), reminder.At);
        Assert.Contains("能不能做还不清楚", reminder.Decision!.Experience);
        Assert.DoesNotContain("此刻我想得到的做法", reminder.Decision.Experience);
        Assert.Equal("Released", reminder.Latest.Stage);
        Assert.Null(run.Next!.At);
        Assert.Equal(0, r.Count);
    }
}
