// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：覆盖独立解释者的记忆范围、核对补正、工具取消和分段提交预算恢复。
// ============================================================================

using Avls.Framework;
using Avls.Life.Agent;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using static Avls.Life.Mind.Tests.ModelQueue;

namespace Avls.Life.Mind.Tests;

/// <summary>通过独立模型通道与真实事务检查语言服务不具备事实写权。</summary>
public sealed class AgentBoundaryTests
{
    private const string Wait = """{"kind":"wait","pick":0}""";
    private const string Choose = """{"kind":"now","pick":1}""";

    /// <summary>DM 只得到相邻的待澄清原话。同名换版、跨时距、正文和非澄清意图都不能带入。</summary>
    /// <param name="condition">语境变更类型。</param>
    /// <returns>只在条件全部保持不变时留下上下文。</returns>
    [Theory]
    [InlineData("same")]
    [InlineData("replaced")]
    [InlineData("timeout")]
    [InlineData("words")]
    [InlineData("other")]
    public async Task DmContextIsOneQuestion(string condition)
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal("仅角色知道的感受"));
        string previous = condition == "words" ? "这件事「正文保密」" : "那件事";
        await r.Classify(previous, condition == "other" ? "unsupported" : "ambiguous", 0);
        if (condition == "replaced") await r.Send(Rig.Signal("仅角色知道的感受", version: 2));
        if (condition == "timeout") await r.At(2 * TimeSpan.TicksPerMinute);
        var role = condition == "other" ? new ModelQueue(Note("私有提醒"), Plain("等一下")) :
            new ModelQueue(Tool("express", """{"intention":"等一下","words":""}"""));
        var dm = new ModelQueue(Check(Choose), Plain(Wait));
        await using var s = new MindSession(r.App, new PlanningCharacter(role), new InterpretingAgent(dm, reviewAll: true));
        var cycle = await s.ThinkAsync();
        Assert.Equal("Committed", cycle.Status);
        Assert.Equal(condition == "same" ? previous : null, cycle.Interpretation!.Input.Clarifying);
        Assert.All(dm.Seen, p =>
        {
            Assert.DoesNotContain("仅角色知道", p.Content);
            Assert.DoesNotContain("正文保密", p.Content);
            Assert.DoesNotContain("私有提醒", p.Content);
            Assert.DoesNotContain("origin", p.Content);
            Assert.Equal("check_reading", Assert.Single(p.Tools).Name);
        });
        Assert.Equal("Wait", r.Review.Stage);
        Assert.Equal(0, r.Count);
        Assert.Contains("碰一下", dm.Seen[1].History[0].Answers[0]);
        await r.At(r.App.Now.Ticks + 5 * TimeSpan.TicksPerMinute);
        await r.Say((await r.Open()).Turn, "换个决定");
        Assert.Null(r.Request.Previous);
    }

    /// <summary>重复步骤、半对序号、主题越界会得到一次格式提示。第二次仍非法则拒绝，不更改业务事实。</summary>
    /// <param name="category">需要确认的语义类别。</param>
    /// <param name="bad">第一份越界或不完整的核对。</param>
    /// <param name="corrected">第二份回答。</param>
    /// <param name="accept">第二次回答是否合规。</param>
    /// <returns>第一次建议与修订之间不互相泄露工具历史。</returns>
    [Theory]
    [InlineData("multiple", """{"first":1,"then":1}""", """{"first":0,"then":0}""", true)]
    [InlineData("multiple", """{"first":1,"then":0}""", """{"first":2,"then":1}""", true)]
    [InlineData("multiple", """{"first":1,"then":3}""", """{"first":1,"then":1}""", false)]
    [InlineData("recall", """{"cue":3}""", """{"cue":2}""", true)]
    [InlineData("recall", """{"cue":-1}""", """{"cue":3}""", false)]
    public async Task BoundedCorrection(string category, string bad, string corrected, bool accept)
    {
        string first = System.Text.Json.JsonSerializer.Serialize(new { kind = category, pick = 0 });
        var m = new ModelQueue(Check(first), Plain(first), Plain(bad), Plain(corrected));
        var read = new InterpretingAgent(m, reviewAll: true).InterpretAsync(new("原句", false, [new("甲", false), new("乙", false)]), default);
        if (accept) Assert.Equal(MeaningInterpreter.Refine(new(category, 0), corrected, 2), await read);
        else await Assert.ThrowsAsync<InvalidDataException>(() => read);
        Assert.Equal(4, m.Seen.Count);
        Assert.All(m.Seen.Skip(2), prompt =>
        {
            Assert.Empty(prompt.History);
            Assert.Empty(prompt.Tools);
            Assert.Equal(m.Seen[0].Content, prompt.Content);
            Assert.DoesNotContain(bad, prompt.Instruction);
        });
    }

    /// <summary>预算卡在便签、原话或解释提交时，恢复只完成原工作。不会凭便签自行执行。</summary>
    /// <param name="budget">分别卡在三个不同的提交点。</param>
    /// <returns>核对网络请求次数和实际业务写入次数。</returns>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task RecoverOneDecision(int budget)
    {
        await using var r = await Rig.Start(semantic: true, budget: budget);
        await r.Send(Rig.Signal());
        var actor = new ModelQueue(Note("用自己的话"), Plain("碰一下"));
        var dm = new ModelQueue(Check(Choose), Plain(Choose));
        await using var session = new MindSession(r.App, new PlanningCharacter(actor), new InterpretingAgent(dm));
        Assert.Equal("BudgetExhausted", (await session.ThinkAsync()).Status);
        Assert.Equal("Unsettled", (await session.ThinkAsync()).Status);
        Assert.NotNull(r.App.Blocked);
        Assert.Equal(CallStatus.Succeeded, (await r.App.RecoverAsync(r.App.Blocked, 64))?.Status);
        if (budget < 4) Assert.Equal("Committed", (await session.ThinkAsync()).Status);
        await r.At();
        Assert.Equal("Completed", (await session.ReconcileAsync()).Stage);
        Assert.Equal(1, r.Count);
        Assert.Equal(2, actor.Seen.Count);
        Assert.Equal(2, dm.Seen.Count);
    }

    /// <summary>解释补交时直接复用先前已登记的原话，短期备忘仅出现一次。</summary>
    /// <returns>确认试探读和解释失败都不发布便签。</returns>
    [Fact]
    public async Task FailedMeaningDoesNotCommitNotes()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        var actor = new ModelQueue(Note("来日再看"), Plain("碰一下"));
        var dm = new ModelQueue(Check(Choose), Plain("{bad}"), Check(Choose), Plain(Choose));
        await using var session = new MindSession(r.App, new PlanningCharacter(actor), new InterpretingAgent(dm));
        Assert.Equal("InvalidMeaning", (await session.ThinkAsync()).Status);
        Assert.Empty(r.Driver.Query(new("lc.mind.desk")).Result.ReadAs<MindDesk>().Memos);
        Assert.Equal("Committed", (await session.ThinkAsync()).Status);
        await r.At();
        await session.ReconcileAsync();
        await r.Open();
        Assert.Equal("来日再看", r.Driver.Query(new("lc.mind.desk")).Result.ReadAs<MindDesk>().Memos);
        Assert.Equal(2, actor.Seen.Count);
        Assert.Equal(4, dm.Seen.Count);
        Assert.Equal(1, r.Count);
    }
}
