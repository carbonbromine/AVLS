// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：验证跨周调度、角色自主工具、未开始与未知结果，以及经验对情绪的反作用。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Conductor;
using Avls.Life.Mind;
using Avls.MindLab.Archive;
using static Avls.Life.Mind.Tests.ModelQueue;

namespace Avls.Life.Mind.Tests;

/// <summary>不写入任何主观状态，通过完整调用链验收长期行为的作用范围。</summary>
public sealed class PurposeIntegrationTests
{
    private static RecordedProfile Profile => new([new("first", "照顾好眼前的事", 100, 80)],
        [new("first", "probe", "a", 100, "use", 30)], Reactivity: 0, Planning: new());

    /// <summary>没有任何端口送来消息时，既有追求自己安排下一次思考。换驱动、倒序装配与切分均可复现。</summary>
    /// <returns>七天只有二十九个决定，复盘未产生经验或业务调用，且目标寿命未延长。</returns>
    [Fact]
    public async Task SevenDaysOfSelfInitiatedReviewsNeedNoPolling()
    {
        async Task<string> Collect(bool split)
        {
            await using var r = await Rig.Start(profile: Profile, reverse: split);
            var end = TimeSpan.FromDays(7);
            var service = new ServiceClock();
            var role = new Responses();
            List<LifeEvent> events = [];
            for (int n = 0; n < 128; n++)
            {
                await using var s = new MindSession(r.App, role, serviceClock: service);
                var run = await s.RunUntilAsync(end, maxTurns: 16, maxSteps: split ? 1 : 512);
                events.AddRange(run.Events);
                if (run.Stop == LifeStop.Horizon) break;
                Assert.Equal(split ? LifeStop.StepLimit : LifeStop.TurnLimit, run.Stop);
                service.Elapsed += TimeSpan.FromMinutes(1);
            }
            Assert.Equal(end, r.App.Now);
            Assert.Equal(29, events.Count);
            Assert.Equal("Need", events[0].Cause);
            Assert.All(events.Skip(1), e => Assert.Equal("GoalReview", e.Cause));
            Assert.Equal(Enumerable.Range(0, 29).Select(x => TimeSpan.FromHours(6 * x)), events.Select(e => e.At));
            var goal = Assert.Single(r.Agenda.Goals);
            Assert.Equal((1L, 14 * TimeSpan.TicksPerDay, 0, 0), (goal.Born, goal.Until, goal.Progress, goal.Setbacks));
            Assert.Empty(r.Purpose.Experience);
            Assert.Empty(r.Agenda.Steps);
            Assert.Equal(0, r.Count);
            return JsonSerializer.Serialize(new { events, r.Purpose });
        }
        Assert.Equal(await Collect(false), await Collect(true));
    }

    /// <summary>真正使用 Agent 和 DM 原生工具协议。角色能够主动提出另一个目标，原建议不能堵住编辑入口。</summary>
    /// <returns>本人明确建立的任务保持优先，角色没有读到诊断表或隐含的执行凭证。</returns>
    [Fact]
    public async Task CharacterMayOverrideAnAutomaticSuggestion()
    {
        await using var r = await Rig.Start(profile: Profile, semantic: true);
        await r.Send(Rig.Signal());
        var role = new ModelQueue(Note("改主意了", "start", "做我自己的实验", 1), Plain("等一下"));
        const string wait = """{"kind":"wait","pick":0}""";
        var dm = new ModelQueue(Check(wait), Plain(wait));
        await using var s = new MindSession(r.App, new PlanningCharacter(role), new InterpretingAgent(dm));
        var cycle = await s.ThinkAsync();
        Assert.Equal("Committed", cycle.Status);
        Assert.Equal(2, role.Seen.Count);
        Assert.Equal("Direct", r.Agenda.Route);
        Assert.Contains("照顾好眼前的事", cycle.Experience);
        Assert.DoesNotContain("first", cycle.Experience);
        Assert.DoesNotContain("origin", cycle.Experience);
        await r.At(5 * TimeSpan.TicksPerMinute);
        await r.Open();
        Assert.Equal("Personal", r.Agenda.Route);
        Assert.Equal("active", r.Desk.Mode);
        Assert.Contains("做我自己的实验", r.Desk.Plan);
        Assert.Equal("改主意了", r.Desk.Memos);
        // 放下本人另外提出的任务，不能连带压住原本独立存在的动机。
        var note = new ThoughtNote("", "drop", "", []);
        Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("lc.mind.stage_note"),
            new { turn = r.Seen.Turn, text = "先等等", note })).Status);
        await r.Classify("先等等", "wait", 0);
        await r.At(10 * TimeSpan.TicksPerMinute);
        await r.Open();
        Assert.Equal("suggested", r.Desk.Mode);
        Assert.Equal("Direct", r.Agenda.Route);
        Assert.Empty(r.Agenda.Experience);
        Assert.Equal(0, r.Count);
    }

    /// <summary>Activity 排队可能已有预留键，尚未开始不能算作一次失败或习惯惩罚。</summary>
    /// <returns>真实反馈会影响可行性，但不改变完成预期、目标进度或需要。</returns>
    [Fact]
    public async Task ReservationWithoutClaimIsNotAPracticeTrial()
    {
        await using var r = await Rig.Start(profile: Profile);
        await r.Driver.ExecuteAsync(new("probe.points"), new { amount = 0 });
        await r.Send(Rig.Signal());
        var role = new Responses("碰一下");
        await using var s = new MindSession(r.App, role);
        var run = await s.RunUntilAsync(TimeSpan.FromSeconds(3));
        var blocked = Assert.Single(run.Events, e => e.Latest.Stage == "Blocked");
        Assert.True(blocked.Latest.OperationKey > 0);
        Assert.Equal("NotStarted", r.Agenda.Update!.Kind);
        Assert.Equal(0, r.Agenda.Update.Error);
        Assert.Empty(r.Purpose.Experience);
        var g = Assert.Single(r.Agenda.Goals);
        Assert.Equal((0, 0, 80), (g.Progress, g.Setbacks, g.Current));
        Assert.Equal("RetryLater", r.Agenda.Route);
        Assert.Equal(0, r.Count);
    }

    /// <summary>口头宣布成功和实际尝试但终态不明，都不能改变个人可信度与习惯。</summary>
    /// <param name="uncertain">是否真的发出一次没有可靠终态的操作。</param>
    /// <returns>没有虚假的学会、获益、受挫或自动补发。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoLearningFromUnconfirmedResultsOrClaims(bool uncertain)
    {
        await using var r = await Rig.Start("Unknown", profile: Profile);
        await r.Send(Rig.Signal());
        var view = await r.Open();
        await r.Say(view.Turn, uncertain ? "碰一下" : "我已经做好了，得到了一切。");
        await r.At();
        for (int i = 0; i < 3; i++)
        {
            await r.Reconcile();
            await r.Open();
            Assert.Empty(r.Purpose.Experience);
            Assert.Null(r.Agenda.Update);
            Assert.Equal(80, Assert.Single(r.Dynamics.Needs).Internal);
            Assert.Equal(0, Assert.Single(r.Agenda.Goals).Progress);
        }
        Assert.Equal(uncertain ? 1 : 0, r.Count);
    }

    /// <summary>放下某一目标的临时计划不应妨碍同时存在的另一目标。</summary>
    /// <returns>保留两个目标，重心切换到仍可考虑的方向，未生成真实操作。</returns>
    [Fact]
    public async Task DropOnlySuspendsTheIntendedGoal()
    {
        var profile = Profile with { Needs = [.. Profile.Needs, new("other", "多了解一些", 100, 65)],
            Links = [.. Profile.Links, new("other", "probe", "b", 90, "use")] };
        await using var r = await Rig.Start(profile: profile);
        await r.Send(Rig.Signal());
        await r.Send(Rig.Signal(topic: "b") with { Options = [new("use", "origin", "试着看看")] });
        long turn = (await r.Open()).Turn;
        Assert.Equal("first", r.Agenda.Focus);
        string text = "先等等";
        var note = new ThoughtNote("", "drop", "", []);
        Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("lc.mind.stage_note"), new { turn, text, note })).Status);
        await r.Say(turn, text);
        await r.Send(Rig.Signal(version: 2));
        await r.Open();
        Assert.Equal(2, r.Agenda.Goals.Length);
        Assert.Equal("other", r.Agenda.Focus);
        Assert.Equal("试着看看", Assert.Single(r.Agenda.Steps));
        Assert.Equal(0, r.Count);
    }

    /// <summary>真实成功的惊喜程度只适应亲自做过的同一做法，同主题的新做法不继承这种适应。</summary>
    /// <returns>第一轮情感与压力一致，同一做法再次成功时情绪增量更小。</returns>
    [Fact]
    public async Task SurpriseUsesTheSpecificMethodRatherThanTheWholeTopic()
    {
        async Task<int> Gain(string next)
        {
            var profile = Profile with { Reactivity = 100, Links = [new("first", "probe", "a", 100, "use")] };
            await using var r = await Rig.Start(profile: profile);
            await r.Send(Rig.Signal());
            await r.Open();
            await r.Perform("碰一下");
            await r.Open();
            int initial = r.Dynamics.Feeling.Valence;
            await r.Send(Rig.Signal(version: 2) with { Options = [new("use", "origin", next)] });
            await r.Open();
            await r.Perform(next);
            await r.Open();
            return r.Dynamics.Feeling.Valence - initial;
        }
        Assert.True(await Gain("碰一下") < await Gain("另试一次"));
    }
}
