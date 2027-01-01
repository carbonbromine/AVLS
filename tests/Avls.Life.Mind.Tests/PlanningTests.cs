// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：验证可感知的准备、投入与改道，以及本人接管长期计划时的边界。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind;
using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>用任意端口和短语构造手段，不给模型预选动作或直接塞入个人结果。</summary>
public sealed class PlanningTests
{
    private const long Minute = TimeSpan.TicksPerMinute;
    private static RecordedProfile Profile => new([new("n", "从容应对这件事", 100, 90)],
        [new("n", "probe", "a", 100, "use", 30), new("n", "probe", "b", 90, "use", 30)],
        Reactivity: 0, Planning: new(ReviewMinutes: 60));

    private static Impression Option(string phrase, string topic = "a", int version = 1) =>
        Rig.Signal(topic: topic, version: version, life: 4 * TimeSpan.TicksPerHour) with
        { Options = [new("use", "origin", phrase)] };

    private static async Task Edit(Rig r, string operation, params string[] steps)
    {
        long turn = r.Seen.Turn;
        string text = "先等等";
        var note = new ThoughtNote("", operation, "", steps);
        Assert.Equal(CallStatus.Committed,
            (await r.Driver.ExecuteAsync(new("lc.mind.stage_note"), new { turn, text, note })).Status);
        Assert.Equal(CallStatus.Committed, await r.Say(turn, text));
    }

    /// <summary>准备步骤不具备后续能力。只有新感知确实出现，才按实际剩余压力估算可重复投入。</summary>
    /// <returns>从准备到缓解共需四笔独立的真实决定，重复核对不会提高进度。</returns>
    [Fact]
    public async Task PreparationRequiresFreshEvidenceAndEveryStepRequiresItsOwnDecision()
    {
        await using var r = await Rig.Start(profile: Profile, keys: ["prepare", "use"]);
        Impression Prepare(string later) => Rig.Signal() with { Options = [new("prepare", "origin", "打基础", later)] };
        Assert.False(await r.Send(Prepare("prepare")));
        Assert.False(await r.Send(Prepare("unbound")));
        Assert.True(await r.Send(Prepare("use")));
        var first = await r.Open();
        Assert.Equal("Prepare", r.Agenda.Route);
        Assert.Equal("打基础", Assert.Single(r.Desk.Choices));
        Assert.Equal("打基础", Assert.Single(r.Agenda.Steps));
        Assert.Equal(0, r.Count);
        await r.Perform("打基础");
        Assert.True(await r.Send(new("a", 2, "", 0, 0, [])));
        var waiting = await r.Open();
        Assert.Equal("Await", r.Agenda.Route);
        Assert.Empty(r.Agenda.Steps);
        Assert.Empty(r.Desk.Choices);
        Assert.Equal(1, Assert.Single(r.Agenda.Goals).Progress);
        Assert.Equal(90, Assert.Single(r.LastFocus.Needs).Internal);
        Assert.Equal(0, r.Agenda.Update!.Relief);
        await r.Say(waiting.Turn, "先等等");

        Assert.True(await r.Send(Rig.Signal(version: 3) with { Options = [new("use", "origin", "付诸实行", Repeatable: true)] }));
        await r.Open();
        for (int count = 3; count > 0; count--)
        {
            Assert.Equal(count > 1 ? "Repeat" : "Direct", r.Agenda.Route);
            Assert.Equal(Enumerable.Repeat("付诸实行", count), r.Agenda.Steps);
            Assert.Equal("付诸实行", Assert.Single(r.Desk.Choices));
            Assert.Equal(4 - count, r.Count);
            Assert.Equal(first.Turn, Assert.Single(r.Agenda.Goals).Born);
            await r.Perform("付诸实行");
            await r.Reconcile();
            Assert.Equal(4 - count, Assert.Single(r.Agenda.Goals).Progress);
            await r.Open();
            Assert.Equal(30, r.Agenda.Update!.Relief);
            Assert.Equal(5 - count, Assert.Single(r.Agenda.Goals).Progress);
        }
        Assert.Equal("Eased", Assert.Single(r.Agenda.Goals).Status);
        Assert.Empty(r.Agenda.Steps);
        Assert.Equal("empty", r.Desk.Mode);
        Assert.Equal(4, r.Count);
    }

    /// <summary>只改变完成或失败，观察同一套目标是否改选替代路线，不能靠自动重试修补。</summary>
    /// <param name="code">真实终态。</param>
    /// <param name="expected">应当重新考虑的做法。</param>
    /// <returns>同一目标及长期认知跨过短期提醒边界，计划受实际结果影响。</returns>
    [Theory]
    [InlineData("No", "走乙路")]
    [InlineData("OK", "走甲路")]
    public async Task ReconsiderAfterVerifiedOutcome(string code, string expected)
    {
        await using var r = await Rig.Start(code, profile: Profile);
        await r.Send(Option("走甲路"));
        await r.Send(Option("走乙路", "b"));
        var first = await r.Open();
        Assert.Equal("走甲路", Assert.Single(r.Agenda.Steps));
        await r.Perform("走甲路");
        var second = await r.Open();
        var goal = Assert.Single(r.Agenda.Goals);
        Assert.Equal(first.Turn, goal.Born);
        Assert.Equal(code == "OK" ? (1, 0, 60) : (0, 1, 90), (goal.Progress, goal.Setbacks, goal.Current));
        Assert.Equal(expected, Assert.Single(r.Agenda.Steps));
        var prior = Assert.Single(r.Agenda.Experience);
        Assert.Equal(code == "OK" ? 75 : 25, prior.Confidence);
        Assert.Equal(code == "OK" ? 0 : 5 * Minute, prior.RetryAt);
        Assert.Equal(0, r.LastFocus.Selected.Single(w => w.Topic == "b").History);
        await r.Say(second.Turn, "先等等");
        await r.At(31 * Minute);
        await r.Open();
        Assert.Null(r.Agenda.Update);
        Assert.Equal(expected, Assert.Single(r.Agenda.Steps));
        Assert.Equal(1, r.Count);
    }

    /// <summary>放下、暂停和重排由角色本人决定。新感知和复盘不可偷偷覆盖本人计划。</summary>
    /// <param name="edit">角色通过现有工具接口提出的编辑。</param>
    /// <returns>保存人工编辑。主动放下后留出独立间隔，过期才重新提供建议。</returns>
    [Theory]
    [InlineData("drop")]
    [InlineData("pause")]
    [InlineData("revise")]
    public async Task DeliberateEditsTakePrecedenceOverReplanning(string edit)
    {
        await using var r = await Rig.Start(profile: Profile);
        await r.Send(Option("依照原路"));
        await r.Send(Option("另作打算", "b"));
        await r.Open();
        Assert.Equal("依照原路", Assert.Single(r.Agenda.Steps));
        await Edit(r, edit, edit == "revise" ? ["另作打算"] : []);
        await r.Send(Option("新发现的办法", version: 2));
        var next = await r.Open();
        string route = edit switch { "drop" => "Rest", "pause" => "Paused", _ => "Personal" };
        Assert.Equal(route, r.Agenda.Route);
        if (edit == "drop") Assert.Empty(r.Agenda.Steps);
        else Assert.Equal(edit == "revise" ? "另作打算" : "依照原路", Assert.Single(r.Agenda.Steps));
        await r.Say(next.Turn, "先等等");
        await r.At(60 * Minute);
        await r.Open();
        Assert.True(r.Agenda.Review);
        if (edit != "drop") Assert.Equal(route, r.Agenda.Route);
        else Assert.Equal("新发现的办法", Assert.Single(r.Agenda.Steps));
        Assert.Equal(0, r.Count);
    }

    /// <summary>能连续做成的办法不一定有效。只有两次亲自注意到新的不适反馈，才建议试试替代手段。</summary>
    /// <param name="signal">第二次真实成功后获得的感受。零表示没有新版本。</param>
    /// <param name="expected">根据已有证据建议的下一步。</param>
    /// <returns>保留两个完成凭据，未获改善时改道，仅仅重读或已经变好时保留原来更有把握的选择。</returns>
    [Theory]
    [InlineData(0, "原有做法")]
    [InlineData(-40, "原有做法")]
    [InlineData(-75, "另一做法")]
    [InlineData(-82, "另一做法")]
    [InlineData(-85, "另一做法")]
    public async Task RecognizedSuccessAndReliefAreDifferent(int signal, string expected)
    {
        var profile = Profile with
        {
            Needs = [new("n", "更自在些", 100)],
            Links = [new("n", "probe", "c", 100), new("n", "probe", "a", 100, "use"),
                new("n", "probe", "b", 90, "use")]
        };
        await using var r = await Rig.Start(profile: profile);
        Impression Sensation(int version, int tone) => Rig.Signal(topic: "c", version: version, score: 90,
            actionable: false, life: 120 * Minute) with { Tone = tone };
        await r.Send(Option("原有做法"));
        await r.Send(Option("另一做法", "b"));
        await r.Send(Sensation(1, -75));
        await r.Open();
        await r.Perform("原有做法");
        await r.Send(Sensation(2, -75));
        await r.Open();
        Assert.Equal("原有做法", Assert.Single(r.Agenda.Steps));
        await r.Perform("原有做法");
        if (signal != 0) await r.Send(Sensation(3, signal));
        var third = await r.Open();
        Assert.Equal(expected, Assert.Single(r.Agenda.Steps));
        Assert.Equal(87, Assert.Single(r.Agenda.Experience).Confidence);
        Assert.Equal(2, Assert.Single(r.Agenda.Goals).Progress);
        Assert.Equal(0, Assert.Single(r.Agenda.Goals).Setbacks);
        Assert.Equal(0, r.Agenda.Update!.Relief);
        Assert.Equal(signal <= -75, third.Text.Contains("还是不舒服", StringComparison.Ordinal));
        if (signal == -75)
        {
            await r.Say(third.Turn, "先等等");
            await r.At(60 * Minute);
            await r.Open();
            Assert.Equal("原有做法", Assert.Single(r.Agenda.Steps));
        }
        if (signal == -82)
        {
            // 外界自行好转也会解除暂缓，不能给本人多算一次成功。
            await r.Say(third.Turn, "先等等");
            await r.Send(Sensation(4, -35));
            await r.Open();
            Assert.Equal("原有做法", Assert.Single(r.Agenda.Steps));
            Assert.Null(r.Agenda.Update);
            Assert.Equal(2, Assert.Single(r.Agenda.Goals).Progress);
        }
        if (signal == -85)
        {
            // 本人仍然能主动尝试。真实改善让旧判断失去依据。
            await r.Perform("原有做法");
            await r.Send(Sensation(4, -35));
            await r.Open();
            Assert.Equal("原有做法", Assert.Single(r.Agenda.Steps));
        }
    }

    /// <summary>同名做法、失效机会和新对象均不得从曾经见过的短语推断出可执行条件。</summary>
    /// <returns>有效视图变化只允许形成新的建议，旧授权不再有效。</returns>
    [Fact]
    public async Task AmbiguityAndWithdrawalRemoveThePlanWithoutErasingItsGoal()
    {
        await using var r = await Rig.Start(profile: Profile);
        await r.Send(Option("做一件事"));
        await r.Send(Option("做一件事", "b"));
        var first = await r.Open();
        Assert.Equal("Await", r.Agenda.Route);
        Assert.Empty(r.Agenda.Steps);
        await r.Send(new("b", 2, "", 0, 0, []));
        var second = await r.Open();
        Assert.Equal("做一件事", Assert.Single(r.Agenda.Steps));
        await r.Send(Rig.Signal(version: 2, actionable: false));
        Assert.Equal(CallStatus.Rejected, await r.Say(second.Turn, "做一件事"));
        await r.Open();
        Assert.Empty(r.Agenda.Steps);
        Assert.Equal(first.Turn, Assert.Single(r.Agenda.Goals).Born);
        Assert.Equal(0, r.Count);
    }
}
