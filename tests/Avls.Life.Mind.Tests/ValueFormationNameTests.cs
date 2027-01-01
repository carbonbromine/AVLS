// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：检查本人命名的机会、事务归属、工具校正和方向改变后的连续性。
// ============================================================================

using Avls.Framework;
using System.Text.Json;
using Avls.Life.Agent;
using Avls.Life.Conductor;
using static Avls.Life.Mind.Tests.ModelQueue;
using static Avls.Life.Mind.Tests.IdentityRig;
using static Avls.Life.Mind.Tests.ValueFormationRig;

namespace Avls.Life.Mind.Tests;


/// <summary>名称只表述已经形成的原则，不能凭一句话写入新偏好。</summary>
public sealed class ValueFormationNameTests
{
    private const string Label = "留有余地";

    private static AgentReply Named(string title, string id = "one") => Tool("arrange",
        JsonSerializer.Serialize(new { memo = "", edit = "keep", goal = "", steps = Array.Empty<int>(), title }), id);

    private sealed class Alter(PlanningCharacter actor) : IPlanningCharacter
    {
        /// <summary>在模型完成私有工具后篡改原有名字。</summary>
        /// <param name="view">原始视野。</param>
        /// <param name="verifying">核对标志。</param>
        /// <param name="cancellation">本次期限。</param>
        /// <returns>一份与原始工具记录不一致的表态。</returns>
        public async Task<RoleDecision> DecideAsync(RoleView view, bool verifying, CancellationToken cancellation)
        {
            var result = await actor.DecideAsync(view, verifying, cancellation);
            return result with { Note = result.Note! with { Title = "换个名字" } };
        }
    }

    /// <summary>只有本人可以在既有工具内命名，不另开一轮模型调用。</summary>
    /// <param name="tamper">代理是否改写已签出的结果。</param>
    /// <returns>核对原文、受信状态与未受影响的真实行动计数。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANameMustMatchTheActualToolExchange(bool tamper)
    {
        await using var r = await Two(CreateProfile());
        await r.Practice(true);
        var prior = r.Rule();
        await r.Offer(5);
        Assert.Null(r.Desk.PriorityToName);
        Assert.True(r.Desk.CanName);
        var model = new ModelQueue(Named(Label), Plain("先等等"));
        var role = new PlanningCharacter(model);
        IPlanningCharacter planner = tamper ? new Alter(role) : role;
        await using var session = new MindSession(r.App, planner, new InterpretingAgent(new ModelQueue()));
        Assert.Equal(tamper ? "InvalidReply" : "Committed", (await session.ThinkAsync()).Status);
        Assert.Equal(2, model.Seen.Count);
        Assert.Equal(tamper ? prior : prior with { Title = Label, Asked = r.App.Now.Ticks }, r.Rule());
        Assert.Equal(4, r.Count);
    }

    /// <summary>无邀请、错误轮次、超长或带有指令格式的名称均不能暂存。</summary>
    /// <returns>同一轮重送幂等，实际消费时才生效，过了短期记忆仍保留。</returns>
    [Fact]
    public async Task BoundToASingleOpportunity()
    {
        await using var r = await Two(CreateProfile());
        var first = await r.Offer(1);
        Assert.False(r.Desk.CanName);
        Assert.Equal(CallStatus.Rejected, await r.Submit(first.Turn, "先等等", Label));
        await r.Perform(Path("try", 1).Phrase);
        await r.At(Day);
        await r.Pick(2);
        await r.At(2 * Day);
        var o = await r.Offer(3);
        Assert.True(r.Desk.CanName);
        var original = r.Rule();
        string preference = Assert.IsType<string>(r.Desk.PriorityToName);
        Assert.Contains("优先“完成第二件事”", preference);
        Assert.Contains("照管第一件事", preference);
        Assert.DoesNotContain("alpha", preference);
        Assert.Equal(CallStatus.Rejected, await r.Submit(first.Turn, "先等等", Label));
        foreach (string bad in new[] { "", "甲", "两  边", " 外来", "外来 ", "换\n行", "甲“乙”", "甲:乙", "a1", new string('乙', 19) })
            Assert.Equal(CallStatus.Rejected, await r.Submit(o.Turn, "先等等", bad));
        for (int i = 0; i < 2; i++)
            Assert.Equal(CallStatus.Committed, await r.Submit(o.Turn, "先等等", Label));
        Assert.Equal(CallStatus.Rejected, await r.Submit(o.Turn, "先等等", "另一个名字"));
        Assert.Equal(original, r.Rule());
        Assert.Equal(CallStatus.Committed, await r.Say(o.Turn, "先等等"));
        Assert.Equal(original with { Title = Label, Asked = 2 * Day }, r.Rule());
        Assert.Null(r.Decision().Principles.Single().Title);
        Assert.Equal(original.Origin!.Last, r.Decision().Naming);
        await r.At(100 * Day);
        Assert.Empty(r.Values().Recent);
        var later = await r.Offer(4);
        Assert.Contains(Label, later.Text);
        Assert.False(r.Desk.CanName);
        Assert.Equal(original.Origin, r.Rule().Origin);
        Assert.Equal(CallStatus.Rejected, await r.Submit(later.Turn, "先等等", "别的称呼"));
    }

    /// <summary>有多个可能的指代时继续权衡，但等本人只面对这一组取舍再邀请命名。</summary>
    /// <returns>竞争时不占用命名机会，竞争消退后仍能在当天起名。</returns>
    [Fact]
    public async Task DeferNamingUntilOnlyOneDilemmaRemains()
    {
        var p = CreateProfile();
        await using var r = await Two(p with
        {
            Needs = [.. p.Needs, p.Needs[0] with { Key = "extra", Wish = "还得留意别的" }],
            Links = [.. p.Links, p.Links[0] with { Option = "third", Need = "extra" }]
        });
        await r.Practice(false);
        var crowded = await r.Offer(3, "use", "try", "third");
        Assert.False(r.Desk.CanName);
        Assert.Null(r.Desk.PriorityToName);
        Assert.Equal(CallStatus.Rejected, await r.Submit(crowded.Turn, "先等等", Label));
        Assert.Equal(CallStatus.Committed, await r.Say(crowded.Turn, "先等等"));
        Assert.Equal(3, r.Decision().Conflicts.Length);
        Assert.Contains(r.Decision().Adjustments, a => a.Points != 0);
        Assert.Null(r.Rule().Asked);
        await r.At(2 * Day + Gap);
        var clear = await r.Offer(4);
        Assert.True(r.Desk.CanName);
        Assert.Equal(CallStatus.Committed, await r.Submit(clear.Turn, "先等等", Label));
        Assert.Equal(CallStatus.Committed, await r.Say(clear.Turn, "先等等"));
        Assert.Equal(Label, r.Rule().Title);
        Assert.Single(r.Decision().Conflicts);
    }

    /// <summary>没有同意起名就不替本人命名，同一天也不反复催问。</summary>
    /// <returns>消费另一句原话时不携带暂存的内容。</returns>
    [Fact]
    public async Task ADeclinedInvitationIsNotReopenedImmediately()
    {
        await using var r = await Two(CreateProfile());
        await r.Practice(false);
        var o = await r.Offer(3);
        Assert.Equal(CallStatus.Committed, await r.Submit(o.Turn, "先等等", Label));
        Assert.Equal(CallStatus.Committed, await r.Say(o.Turn, "等一等"));
        Assert.Null(r.Rule().Title);
        await r.At(2 * Day + Gap);
        var again = await r.Offer(4);
        Assert.False(r.Desk.CanName);
        Assert.Equal(CallStatus.Committed, await r.Say(again.Turn, "先等等"));
        await r.At(3 * Day);
        await r.Offer(5);
        Assert.True(r.Desk.CanName);
    }

    /// <summary>即使方向暂时动摇也不丢弃称呼，真的改变价值内涵后才重新开放。</summary>
    /// <returns>保留最初的本人经历，清除与旧方向绑定的名称。</returns>
    [Fact]
    public async Task ChangedMeaningRetiresAnOldTitle()
    {
        await using var r = await Two(CreateProfile());
        await r.Practice(false);
        var initial = r.Rule().Origin;
        var o = await r.Offer(3);
        Assert.Equal(CallStatus.Committed, await r.Submit(o.Turn, Path("use", 3).Phrase, Label));
        await r.Perform(Path("use", 3).Phrase);
        Assert.Equal(Label, r.Rule().Title);
        await r.At(3 * Day);
        Assert.True(r.Rule().Reconsidering);
        Assert.Equal(Label, r.Rule().Title);
        await r.Pick(4, "use");
        await r.At(4 * Day);
        Assert.Equal(0, r.Rule().Priority);
        Assert.Null(r.Rule().Title);
        await r.Pick(5, "use");
        Assert.Null(r.Decision().Naming);
        await r.At(5 * Day);
        var next = await r.Offer(6);
        Assert.DoesNotContain(Label, r.Decision().Voice);
        Assert.DoesNotContain(Label, next.Text);
        Assert.True(r.Desk.CanName);
        Assert.Equal(1, r.Rule().Priority);
        Assert.Contains("优先“照管第一件事”", r.Desk.PriorityToName);
        Assert.Equal(initial, r.Rule().Origin);
    }

    /// <summary>照搬上一轮的空字段也要整份退回，禁止在本地替模型悄悄更正。</summary>
    /// <param name="correct">本人是否在唯一的补正机会内重填正确格式。</param>
    /// <returns>核对工具次数、未保存的原提议和最终有效便签。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpiredEmptyFieldRequiresFreshSubmission(bool correct)
    {
        var view = new RoleView("这是我。", "重新考虑。", "", "", "", ["甲"], "", "", "", "", "empty");
        var stale = Tool("arrange", """{"memo":"这段不得提交","edit":"keep","goal":"","steps":[],"title":""}""");
        var next = correct ? Tool("arrange", Note("另想一步").Calls[0].Arguments, "two") : Named("", "two");
        var model = new ModelQueue(stale, next, Plain("先等等"));
        var call = new PlanningCharacter(model).DecideAsync(view, false, default);
        if (correct)
        {
            var note = (await call).Note!;
            Assert.Equal("另想一步", note.Memo);
            Assert.Null(note.Title);
        }
        else await Assert.ThrowsAsync<InvalidDataException>(() => call);
        Assert.Equal(correct ? 3 : 2, model.Seen.Count);
        string message = model.Seen[1].History[0].Answers[0];
        Assert.Contains(view.Prompts.ExpiredName, message);
        Assert.DoesNotContain("这段不得提交", message);
    }

    /// <summary>工具只在相应窗口增加必填字段，允许空串、允许一次直接纠正。</summary>
    /// <returns>拒绝跨窗口注入、多余和缺失字段。</returns>
    [Fact]
    public async Task ToolIsConditionalAndAllowsRefusal()
    {
        var view = new RoleView("这是我。", "想起自己以前的取舍。", "", "", "", ["甲", "乙"],
            "", "", "", "", "empty", null) { CanName = true };
        var scoped = view with { PriorityToName = "只概括这个取舍" };
        Assert.Contains(scoped.PriorityToName, PlanningCharacter.Compose(scoped, false));
        Assert.DoesNotContain(scoped.PriorityToName, PlanningCharacter.Compose(scoped, true));
        Assert.DoesNotContain(scoped.PriorityToName, PlanningCharacter.Compose(scoped with { CanName = false }, false));
        var model = new ModelQueue(Named("误：填"), Named("", "two"), Plain("先等等"));
        var actor = new PlanningCharacter(model);
        var answer = await actor.DecideAsync(view, false, default);
        Assert.Null(answer.Note!.Title);
        Assert.Contains(view.Prompts.NameIssue, model.Seen[1].History[0].Answers[0]);
        Assert.Equal(3, model.Seen.Count);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new PlanningCharacter(new ModelQueue(Note())).DecideAsync(view, false, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new PlanningCharacter(new ModelQueue(Named(Label))).DecideAsync(view with { CanName = false }, false, default));
    }
}
