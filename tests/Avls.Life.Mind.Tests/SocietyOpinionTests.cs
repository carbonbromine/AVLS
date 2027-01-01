// ============================================================================
// 模块分层：Tests - Avls.Life.Mind.Tests
// 文件职责：验证同一人改称呼、独立判断、重复观察去重、履约证据和工具边界。
// ============================================================================

using Avls.Framework;
using Avls.Life.Conductor;
using Avls.Life.Mind;
using static Avls.Life.Mind.Tests.CommunityRig;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.ModelQueue;
using static Avls.Life.Mind.Tests.SocietyRig;

namespace Avls.Life.Mind.Tests;

/// <summary>评价不由场景或对白关键词决定，只允许本人基于本轮所见作出可修订的判断。</summary>
public sealed class SocietyOpinionTests
{
    private static async Task<CallStatus> Judge(Rig r, string about, string view, int trust, int warmth)
    {
        var note = new ThoughtNote("", "keep", "", [], Judgment: new(about, view, trust, warmth));
        return (await r.Driver.ExecuteAsync(new("lc.mind.stage_note"), new
        {
            turn = r.Seen.Turn, text = "先等等", note
        })).Status;
    }

    /// <summary>相同的话可以带来相反印象。只暂存不生效，不能用原话直接声明已经合作成功。</summary>
    [Theory]
    [InlineData(1, -1)]
    [InlineData(-1, 1)]
    public async Task OnlyAttendedNewEvidenceCanChangeAnOpinion(int trust, int warmth)
    {
        await using var app = await OpenWorld(Village());
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        await Find(b, "对戴帽的人说");
        Assert.Null(b.Desk.Person);
        Assert.Equal(CallStatus.Rejected, await Judge(b, "戴帽的人", "先入为主", 1, 1));
        await Act(a, "对穿白衣的人说", 5, "咱们已经完工");
        var observed = await Find(b, "对戴帽的人说");
        Assert.Equal("戴帽的人", b.Desk.Person);
        Assert.Equal(CallStatus.Rejected, await Judge(b, "林一", "猜测", trust, warmth));
        Assert.Equal(CallStatus.Rejected, await Judge(b, "戴帽的人", "越界", 2, 1));
        Assert.Equal(CallStatus.Committed, await Judge(b, "戴帽的人", "先听听这位的解释", trust, warmth));
        Assert.Empty(Beliefs(b));
        Assert.Equal(CallStatus.Rejected, await Judge(b, "戴帽的人", "偷换原判断", 0, 0));
        Assert.Equal(CallStatus.Committed, await b.Say(observed.Turn, "先等等"));
        var impression = Assert.Single(Beliefs(b));
        Assert.Equal(trust, impression.Trust);
        Assert.Equal(warmth, impression.Warmth);
        Assert.Empty(Beliefs(a));
        Assert.Equal(0, Audit(app).Orders[0].Done);
        Assert.Equal(400, Funds(b).Balance);
        await Pass(app, 2 * Second);
        await Find(b, "对戴帽的人说");
        Assert.Null(b.Desk.Person);
        Assert.Equal(CallStatus.Rejected, await Judge(b, "戴帽的人", "再记一次", trust, warmth));
        await Act(a, "向穿白衣的人自我介绍并说", 6, "是我");
        var next = await Find(b, "对林一说");
        Assert.Contains("先听听这位的解释", next.Text);
        Assert.DoesNotContain("person_", next.Text);
        Assert.Equal("林一", b.Desk.Person);
        Assert.Equal(CallStatus.Committed, await Judge(b, "林一", "现在知道怎么称呼了", -trust, 0));
        Assert.Equal(CallStatus.Committed, await b.Say(next.Turn, "先等等"));
        var revised = Assert.Single(Beliefs(b));
        Assert.Equal(2, revised.Count);
        Assert.Equal(0, revised.Trust);
        Assert.Equal(warmth, revised.Warmth);
        Assert.Equal(2, revised.Recent.Select(x => x.Number).Distinct().Count());
        Assert.DoesNotContain("先听听这位的解释", (await Find(a, "对穿白衣的人说")).Text);
    }

    /// <summary>一份付款与交付同时可核的履约经历分量更大，反复查询不会继续加深看法。</summary>
    [Fact]
    public async Task DeliveryIsDifferentEvidenceFromASuggestion()
    {
        await using var app = await OpenWorld(Village(goods: [Drink()]));
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        await Meet(app);
        await Act(a, "花1.60元买一份果汁", 10);
        await Act(a, "向于二报价卖一份果汁", 6, "1.80");
        await Act(b, "向林一买果汁付1.80元", 6);
        var view = await Find(b, "对林一说");
        Assert.Equal(CallStatus.Committed, await Judge(b, "林一", "交货及时，以后可以再来往", 1, 0));
        Assert.Equal(CallStatus.Committed, await b.Say(view.Turn, "先等等"));
        var opinion = Assert.Single(Beliefs(b));
        Assert.Equal(3, opinion.Trust);
        Assert.Equal(0, opinion.Warmth);
        Assert.Contains("拿到一份果汁", opinion.Recent[0].Basis);
        Assert.Equal(opinion.Count, Assert.Single(Beliefs(b)).Count);
        Assert.Empty(Beliefs(a));
    }

    /// <summary>失约会留下可重估的私人经历，重新遇到同一人时，即使有保留也能选择再次合作。</summary>
    [Fact]
    public async Task ASecondMeetingCanRepairTrustWithoutErasingADisappointment()
    {
        await using var app = await OpenWorld(Village());
        var a = AtHome(app, "a");
        var b = AtHome(app, "b");
        await Meet(app);
        await Act(a, "邀请于二合做编织", 7);
        await Act(b, "和林一接下编织我分4.51元", 6);
        await Act(a, "为和于二约好的编织出力", 35);
        await Act(b, "退出和林一的编织合作", 6);
        var first = await Find(a, "对于二说");
        const string view = "上次做了一半对方退出，但相处并不讨厌";
        Assert.Equal(CallStatus.Committed, await Judge(a, "于二", view, -1, 1));
        Assert.Equal(CallStatus.Committed, await a.Say(first.Turn, "先等等"));
        await Pass(app, 2 * Second);
        var before = Assert.Single(Beliefs(a));
        Assert.Equal((-2, 2), (before.Trust, before.Warmth));
        Assert.Contains("于二退出", Assert.Single(before.Recent).Basis);
        Assert.Equal(0, Funds(a).Peers!.Shares + Funds(b).Peers!.Shares);

        await StartAction(b, "乘车到屋内");
        await Pass(app, 3 * Minute);
        await StartAction(b, "乘车到庭院");
        await Pass(app, 2 * Minute);
        var again = await Find(a, "邀请于二合做编织");
        Assert.Equal(2, Assert.Single(People(a)).Visits);
        Assert.Contains(view, again.Text);
        Assert.Contains("有些保留", again.Text);
        Assert.DoesNotContain(view, (await Find(b, "对林一说")).Text);
        await Act(a, "邀请于二合做编织", 7);
        await Act(b, "和林一接下编织我分4.51元", 6);
        await Act(b, "为和林一约好的编织出力", 35);
        await Act(a, "为和于二约好的编织出力", 35);
        Assert.Equal(901, Funds(a).Peers!.Shares + Funds(b).Peers!.Shares);
        var settled = await Find(a, "对于二说");
        Assert.Equal(CallStatus.Committed, await Judge(a, "于二", "这次守约了，愿意再试试", 1, 0));
        Assert.Equal(CallStatus.Committed, await a.Say(settled.Turn, "先等等"));
        var repaired = Assert.Single(Beliefs(a));
        Assert.Equal((1, 2, 2L), (repaired.Trust, repaired.Warmth, repaired.Count));
        Assert.Equal(before.Recent[0], repaired.Recent[0]);
        Assert.Contains("实际收到", repaired.Recent[1].Basis);
        Assert.Empty(Beliefs(b));
    }

    /// <summary>只能提交窗口里的称呼。工具不能把对别人的评价偷偷改到另一人名下。</summary>
    [Fact]
    public async Task ToolNeedsTheRealSubjectAndAcceptsIndependentNeutralChanges()
    {
        const string wrong = """
            {"memo":"","edit":"keep","goal":"","steps":[],"impression":{"about":"路人","view":"很亲切","trust":"不变","warmth":"增加"}}
            """;
        var view = new RoleView("我", "甲和我寒暄", "", "", "", ["对甲说"], "", "", "", "", "empty")
            { Person = "甲", Prompts = MindPrompts.Social };
        var model = new ModelQueue(Tool("arrange", wrong), Tool("arrange", wrong.Replace("路人", "甲"), "retry"), Plain("先等等"));
        var decision = await new PlanningCharacter(model).DecideAsync(view, false, default);
        Assert.Equal(new PersonalJudgment("甲", "很亲切", 0, 1), decision.Note!.Judgment);
        Assert.Equal(3, model.Seen.Count);
        var forged = new ModelQueue(Tool("arrange", wrong));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new PlanningCharacter(forged).DecideAsync(view with { Person = null }, false, default));
    }

    /// <summary>原话退去后仍保留可质疑的个人判断，跨周衰减由真实时间决定，连续查询不会制造遗忘。</summary>
    [Fact]
    public async Task PrivateMemoryOutlivesDialogueAndCoolsWithoutRepeatedReads()
    {
        await using var r = await Rig.Start(personal: true);
        var cue = new PersonCue("来客", 9, 0, "来客刚刚按约交付。", 3, "来客曾说过「天快亮了」。");
        Assert.False(await r.Send(Rig.Signal(topic: "c") with { Person = cue }));
        Assert.False(await r.Send(Rig.Signal() with { Person = cue with { At = Second } }));
        Assert.True(await r.Send(Rig.Signal("来客仍在。", life: 24 * Hour) with { Person = cue }));
        var seen = await r.Open();
        Assert.Contains("天快亮了", seen.Text);
        Assert.Equal(CallStatus.Committed, await Judge(r, "来客", "这人守约，仍要观察", 1, -1));
        Assert.Equal(CallStatus.Committed, await r.Say(seen.Turn, "先等等"));
        Assert.False(await r.Send(Rig.Signal(version: 2) with { Person = cue with { Basis = "改掉原始事实" } }));
        await r.At(7 * Hour);
        Assert.DoesNotContain("天快亮了", (await r.Open()).Text);
        Assert.Equal(3, Assert.Single(Beliefs(r)).Trust);
        await r.At(7 * 24 * Hour);
        Assert.Equal(2, Assert.Single(Beliefs(r)).Trust);
        Assert.Equal(-2, Assert.Single(Beliefs(r)).Warmth);
        await r.At(3 * 7 * 24 * Hour);
        Assert.True(await r.Send(Rig.Signal("来客回来了。", version: 2) with { Person = cue }));
        var returnVisit = await r.Open();
        Assert.Contains("这人守约，仍要观察", returnVisit.Text);
        Assert.DoesNotContain("天快亮了", returnVisit.Text);
        Assert.Null(r.Desk.Person);
        var distant = Assert.Single(Beliefs(r));
        Assert.Equal(1, distant.Count);
        Assert.Equal(0, distant.Trust);
        Assert.Equal(0, distant.Warmth);
    }
}
