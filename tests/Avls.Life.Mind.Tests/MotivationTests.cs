// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：用抽象感知验证需要曲线、竞争、信号权限、半开时间和独立的服务时钟。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Mind;

namespace Avls.Life.Mind.Tests;

/// <summary>用相同投影、不同人格和时间切分检验因果关系，角色没有读取需要表的能力。</summary>
public sealed class MotivationTests
{
    private static Direction Next(Rig r) => r.Driver.Query(new("lc.dm.next")).Result.ReadAs<Direction>();
    private static MindProfile Pair(int left, int right) => new(
        [new("first", "安静片刻", 100, left), new("second", "听到回应", 100, right)],
        [new("first", "probe", "a", 100), new("second", "probe", "b", 100)], Breadth: 1);

    /// <summary>需要表对称交换时，文字与强度不变的两条线索改变顺位，注册和投递顺序不变更该结果。</summary>
    /// <param name="reverse">倒序安装、关联与输入。</param>
    /// <param name="left">第一需要的初始压力。</param>
    /// <param name="right">第二需要的初始压力。</param>
    /// <param name="winner">本人应当先注意的线路。</param>
    /// <returns>仅一项入选，未入选者不可读或执行。</returns>
    [Theory]
    [InlineData(false, 82, 70, "a")]
    [InlineData(true, 82, 70, "a")]
    [InlineData(false, 82, 96, "b")]
    [InlineData(true, 82, 96, "b")]
    [InlineData(false, 70, 82, "b")]
    [InlineData(true, 70, 82, "b")]
    public async Task SameEvidenceDifferentPriorities(bool reverse, int left, int right, string winner)
    {
        var profile = Pair(left, right);
        if (reverse)
        {
            Array.Reverse(profile.Needs);
            Array.Reverse(profile.Links);
        }
        await using var r = await Rig.Start(reverse: reverse, profile: profile);
        profile.Needs[0] = new("unbound", "被篡改的愿望", 100, 100);
        profile.Links[0] = new("unknown", "probe", "b", 100);
        foreach (string id in reverse ? new[] { "b", "a" } : new[] { "a", "b" })
            Assert.True(await r.Send(Rig.Signal("完全相同的感觉。", id, actionable: false)));
        Assert.Equal(CallStatus.Unauthorized, r.Actor.Query(new("lc.mind.dynamics")).Status);
        var before = r.App.Revision;
        Assert.Equal(Next(r), Next(r));
        Assert.Null(r.Dynamics.Last);
        Assert.Equal(before, r.App.Revision);
        var view = await r.Open();
        var focus = r.LastFocus;
        Assert.Equal(winner, Assert.Single(focus.Selected).Topic);
        Assert.Equal(winner == "a" ? "first" : "second", focus.Lead);
        Assert.NotEmpty(focus.Rival);
        Assert.Contains("拿不定主意", focus.Voice);
        Assert.Contains(focus.Voice, view.Text);
        Assert.Contains(focus.Voice, r.Driver.Query(new("lc.mind.desk")).Result.ReadAs<MindDesk>().Senses);
        foreach (var hidden in new[] { "first", "second", "probe", "被篡改", "82", "70", "碰一下" })
            Assert.DoesNotContain(hidden, view.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, "碰一下"));
        Assert.Equal(0, r.Count);
    }

    /// <summary>安静环境下两次内生跨档独立唤醒，取整前一刻不触发，持续高压不会反复调用服务。</summary>
    /// <param name="split">是否切分大量不整齐的逻辑区间。</param>
    /// <returns>验证实际唤醒刻度、压力、无动作和永久安静状态。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NeedAloneWakesAtExactBoundaries(bool split)
    {
        const long period = 10 * TimeSpan.TicksPerMinute + 3;
        var profile = new MindProfile([new("inner", "让思绪安顿下来", 90, Rise: TimeSpan.FromTicks(period))], []);
        await using var r = await Rig.Start(profile: profile);
        var role = new Responses();
        await using var session = new MindSession(r.App, role);
        long low = (56 * period + 99) / 100, high = (89 * period + 99) / 100;
        Assert.Equal(low, Next(r).At);
        if (split)
        {
            for (int i = 1; i < 21; i++)
            {
                await r.At(i * 123456789L);
                Assert.Equal(low, Next(r).At);
                Assert.Null(r.Dynamics.Last);
            }
        }
        foreach (long boundary in new[] { low, high })
        {
            Assert.Equal(boundary, Next(r).At);
            var earlier = await session.RunUntilAsync(TimeSpan.FromTicks(boundary - 1));
            Assert.Equal(LifeStop.Horizon, earlier.Stop);
            Assert.Empty(earlier.Events);
            var reached = await session.RunUntilAsync(TimeSpan.FromTicks(boundary));
            var decision = Assert.Single(reached.Events);
            Assert.Equal("Need", decision.Cause);
            Assert.Equal(boundary, decision.At.Ticks);
            Assert.Empty(r.LastFocus.Selected);
            Assert.Contains("让思绪安顿下来", decision.Decision!.Experience);
            Assert.DoesNotContain("此刻我想得到的做法", decision.Decision.Experience);
        }
        var quiet = await session.RunUntilAsync(TimeSpan.FromDays(3));
        Assert.Equal("Quiet", quiet.Next!.Cause);
        Assert.Empty(quiet.Events);
        Assert.Equal(2, role.Heard.Count);
        Assert.Equal(100, Assert.Single(r.Dynamics.Needs).Internal);
        Assert.Equal(0, r.Count);
    }

    /// <summary>开窗后无人回答不算接受了提醒。跨档必须按消费的原观察核销，不能把等待期间的增长一并抹平。</summary>
    /// <returns>过期的观察可再唤醒，真正消费后同档不再打扰。</returns>
    [Fact]
    public async Task LostWindowDoesNotConsumeANeed()
    {
        var profile = new MindProfile([new("inner", "理清思绪", 100, 50, TimeSpan.FromMinutes(10))], []);
        await using var r = await Rig.Start(profile: profile);
        var lost = await r.Open();
        Assert.True(lost.Turn > 0);
        await r.At(2 * TimeSpan.TicksPerMinute);
        Assert.Equal(0, r.Seen.Turn);
        Assert.Equal("Need", Next(r).Cause);
        Assert.Equal(r.App.Now.Ticks, Next(r).At);
        var again = await r.Open();
        Assert.True(again.Turn > lost.Turn);
        Assert.Equal(70, Assert.Single(r.LastFocus.Needs).Strength);
        await r.At(3 * TimeSpan.TicksPerMinute);
        Assert.Equal(CallStatus.Committed, await r.Say(again.Turn, "先等等"));
        Assert.Equal("Need", Next(r).Cause);
        Assert.Equal(r.App.Now.Ticks + 2 * TimeSpan.TicksPerSecond, Next(r).At);
        await r.At(Next(r).At!.Value);
        var high = await r.Open();
        Assert.Equal(80, Assert.Single(r.LastFocus.Needs).Strength);
        Assert.Equal(CallStatus.Committed, await r.Say(high.Turn, "先等等"));
        Assert.Equal("Quiet", Next(r).Cause);
        Assert.Null(Next(r).At);
    }

    /// <summary>不适只能从已经注意的授权感觉形成，不能通过模型、隐藏主题或回滚的感知根写入。</summary>
    /// <returns>核查年龄边界、同一窗口幂等和情绪余波。</returns>
    [Fact]
    public async Task OnlyAttendedAndAuthorizedToneAffectsThePerson()
    {
        var profile = Pair(80, 0);
        await using var r = await Rig.Start(profile: profile);
        var signal = Rig.Signal("第二条感受。", "b", score: 58, life: TimeSpan.TicksPerMinute) with { Tone = -58 };
        Assert.False(await r.Send(signal with { Tone = 59 }));
        Assert.False(await r.Send(signal with { Tone = int.MinValue }));
        Assert.False(await r.Send(signal with { Topic = "f" }));
        Assert.False(await r.Send(signal with { Salience = 0, Text = "", Options = [], Lifetime = 0 }));
        Assert.Equal(CallStatus.Rejected, (await r.Driver.ExecuteAsync(new("probe.inject"),
            new { item = signal, abort = true })).Status);
        Assert.True(await r.Send(signal));
        Assert.True(await r.Send(Rig.Signal("先进入注意。", "a", score: 55, actionable: false)));
        var first = await r.Open();
        Assert.DoesNotContain("第二条", first.Text);
        Assert.Equal(0, r.LastFocus.Needs.Single(n => n.Key == "second").Felt);
        Assert.Equal(new Affect(0, 0, 0), r.Dynamics.Feeling);
        Assert.Equal(CallStatus.Committed, await r.Say(first.Turn, "先等等"));
        Assert.Equal("Reorient", Next(r).Cause);
        await r.At(30 * TimeSpan.TicksPerSecond);
        var next = await r.Open();
        Assert.Contains("第二条感受", next.Text);
        Assert.Equal(58, r.Dynamics.Needs.Single(n => n.Key == "second").Felt);
        var original = JsonSerializer.Serialize(r.Dynamics);
        Assert.True(r.Dynamics.Feeling.Valence < 0);
        Assert.Equal(next, await r.Open());
        Assert.Equal(original, JsonSerializer.Serialize(r.Dynamics));
        await r.At(TimeSpan.TicksPerMinute);
        Assert.Equal(0, r.Seen.Turn);
        Assert.Equal(0, r.Dynamics.Needs.Single(n => n.Key == "second").Felt);
        Assert.True(r.Dynamics.Feeling.Valence < 0);
        await r.At(31 * TimeSpan.TicksPerMinute);
        Assert.Equal(new Affect(0, 0, 0), r.Dynamics.Feeling);
    }

    /// <summary>不合法的关联、重复绑定、缺省值溢出和不可承载的增长速度在装配前拒绝。</summary>
    [Fact]
    public void InvalidLinksCannotWriteDrives()
    {
        var p = Pair(60, 60);
        var need = p.Needs[0];
        var link = p.Links[0];
        void Reject(MindProfile profile) => Assert.Throws<ArgumentException>(() => new MindPlugin(
            [new("probe", "a", 100, ["use"]), new("probe", "b", 100, ["use"])], "probe", "本人", profile: profile));
        Reject(p with { Needs = [need, need] });
        Reject(p with { Needs = [need with { Initial = -1 }] });
        Reject(p with { Needs = [need with { Rise = TimeSpan.Zero }] });
        Reject(p with { Links = [link, link] });
        Reject(p with { Links = [link with { Source = "elsewhere" }] });
        Reject(p with { Links = [link with { Need = "other" }] });
        Reject(p with { Links = [link with { Relief = 10 }] });
        Reject(p with { Links = [link with { Option = "unknown" }] });
        Reject(p with { Reactivity = 101 });
        Reject(p with { Persistence = 31 });
        Reject(p with { Breadth = 5 });
    }
}
