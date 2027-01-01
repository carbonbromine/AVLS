// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：对照角色原始工具历史、Mind 的提示授权和两种表态，验证非法回复不被提交或追加历史。
// ============================================================================

using Avls.Framework;
using Avls.Life.Agent;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using static Avls.Life.Mind.Tests.ModelQueue;
using static Avls.Life.Mind.Tests.WatchRig;

namespace Avls.Life.Mind.Tests;

/// <summary>角色提案通过通用工具信封，实际控制由受信主体和各插件完成。</summary>
public sealed class WatchAgentTests
{
    private static RoleView During => new("本人", "我的感受", "", "", "在考虑", [], "原来的话", "", "", "", "engaged");

    /// <summary>中断选择工具只允许精确形状，不能发出便签、指令、引语或额外选项。</summary>
    /// <param name="tool">所请求的工具。</param>
    /// <param name="argument">模拟返回的参数。</param>
    /// <returns>本次直接停止，不替角色补选一个答案。</returns>
    [Theory]
    [InlineData("weigh", "{}")]
    [InlineData("weigh", """{"choice":"pause"}""")]
    [InlineData("weigh", """{"choice":"stop"}""")]
    [InlineData("weigh", """{"choice":1}""")]
    [InlineData("weigh", """{"choice":"continue","choice":"interrupt"}""")]
    [InlineData("weigh", """{"choice":"continue","action":"other"}""")]
    [InlineData("weigh", """{"choice":" interrupt"}""")]
    [InlineData("arrange", """{"choice":"continue"}""")]
    [InlineData("read_earlier", "{}")]
    public async Task RejectsChangesOutsideTheChoice(string tool, string argument)
    {
        var model = new ModelQueue(Tool(tool, argument));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new PlanningCharacter(model).DecideAsync(During, false, default));
        Assert.Equal("weigh", Assert.Single(model.Seen).Choice);
        Assert.Equal("weigh", Assert.Single(model.Seen[0].Tools).Name);
    }

    /// <summary>提示定义由 Mind 提供。角色从工具做出的唯一选择被转换成完整表态，不能修改计划。</summary>
    /// <param name="pick">模拟模型自己给出的取舍。</param>
    /// <param name="expected">约定的在办表态。</param>
    /// <returns>核对请求只有一个函数，模板中的字面标记没有二次替换。</returns>
    [Theory]
    [InlineData("continue", ActionChoice.Continue)]
    [InlineData("interrupt", ActionChoice.Interrupt)]
    public async Task OnlyMindSuppliesTheReview(string pick, string expected)
    {
        var prompts = MindPrompts.Default with { During = "本人给出的独立配置", DuringLayout = "{{senses}}",
            WeighDescription = "本人自己的选择工具" };
        var model = new ModelQueue(Tool("weigh", $$"""{"choice":"{{pick}}"}"""));
        var response = await new PlanningCharacter(model).DecideAsync(During with { Prompts = prompts,
            Senses = "我看到{{recent}}" }, false, default);
        Assert.Equal(new RoleDecision(expected), response);
        var sent = Assert.Single(model.Seen);
        Assert.Equal(prompts.During, sent.Instruction);
        Assert.Equal(prompts.WeighDescription, Assert.Single(sent.Tools).Description);
        Assert.Contains("我看到{{recent}}", sent.Content);
        Assert.DoesNotContain("原来的话", sent.Content);
    }

    /// <summary>首次回答失败时保留同一复核窗口。新会话正常回答后，只有已提交的工具对进入历史。</summary>
    /// <returns>正文不会透传内部编号和执行快照，替代项必须重新进入一个正常窗口。</returns>
    [Fact]
    public async Task FailedAnswerDoesNotPolluteHistoryOrReleaseWork()
    {
        await using var r = await Start(begin: false);
        var dm = new ModelQueue();
        var initial = new ModelQueue(Note(), Plain(First), Tool("weigh", """{"choice":"unknown"}"""));
        await using (var session = new MindSession(r.App, new PlanningCharacter(initial), new InterpretingAgent(dm)))
        {
            var begin = await session.RunUntilAsync(TimeSpan.Zero);
            Assert.Equal(LifeStop.Horizon, begin.Stop);
            await Schedule(r, 10 * Second, Alternative(30 * Second));
            var interrupted = await session.RunUntilAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(LifeStop.Incomplete, interrupted.Stop);
            Assert.Equal("InvalidReply", interrupted.Detail);
            Assert.Equal(DriveMode.Reconsider, Next(r).Mode);
            Assert.Equal("Running", r.Review.Stage);
            Assert.Equal(0, r.Count);
        }
        var prior = r.Seen;
        var model = new ModelQueue(Tool("weigh", """{"choice":"interrupt"}""", "stopAct"), Note(), Plain(Other));
        await using var next = new MindSession(r.App, new PlanningCharacter(model), new InterpretingAgent(dm));
        var switched = await next.RunUntilAsync(TimeSpan.FromSeconds(12), maxTurns: 2);
        Assert.Equal(2, switched.Turns);
        Assert.Contains(switched.Events, e => e.Latest.Stage == "Stopped");
        Assert.Contains(switched.Events, e => e.Latest is { Stage: "Completed", Action: "touch" });
        Assert.Equal(1, r.Count);
        Assert.Equal(prior.Turn, Revision(r).ReviewTurn);
        Assert.Equal(3, model.Seen.Count);
        Assert.Equal(1, model.Seen[0].Prior!.Count);
        Assert.Equal(2, model.Seen[1].Prior!.Count);
        Assert.Empty(dm.Seen);
        string request = DeepSeekModel.BuildPayload(model.Seen[1]).GetRawText();
        Assert.Contains("stopAct", request);
        Assert.DoesNotContain("unknown", request);
        Assert.DoesNotContain("OperationKey", request);
        Assert.DoesNotContain("Advantage", request);
        Assert.DoesNotContain("lc.dm", request);
    }

    /// <summary>在办模式不能与重新表述、确认或可执行选择混合。</summary>
    /// <returns>协议冲突在发起服务调用以前被拒绝。</returns>
    [Fact]
    public async Task NoMixedAuthority()
    {
        var model = new ModelQueue();
        var planner = new PlanningCharacter(model);
        await Assert.ThrowsAsync<InvalidDataException>(() => planner.DecideAsync(During, true, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => planner.DecideAsync(During with { Unclear = "旧回答" }, false, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => planner.DecideAsync(During with { Choices = [Other] }, false, default));
        Assert.Empty(model.Seen);
    }

    /// <summary>搁置由 Mind 按次提供，提示模板和工具说明均来自角色自身。</summary>
    /// <param name="pick">模拟工具选择。</param>
    /// <param name="expected">本次应提交的完整表态。</param>
    /// <returns>核对同一工具的三个合法分支，不允许写入业务参数。</returns>
    [Theory]
    [InlineData("pause", ActionChoice.Pause)]
    [InlineData("continue", ActionChoice.Continue)]
    [InlineData("interrupt", ActionChoice.Interrupt)]
    public async Task MindMayOfferExactlyOneMoreChoice(string pick, string expected)
    {
        var prompts = MindPrompts.Default with { DuringPause = "我的临时选择", DuringLayout = "{{stage}}{{senses}}",
            PauseDescription = "我对取舍工具的说明" };
        var context = During with { Mode = "resumable", Prompts = prompts, Senses = "我想到{{recent}}" };
        var model = new ModelQueue(Tool("weigh", $$"""{"choice":"{{pick}}"}"""));
        var decision = await new PlanningCharacter(model).DecideAsync(context, false, default);
        Assert.Equal(new RoleDecision(expected), decision);
        var request = Assert.Single(model.Seen);
        Assert.Equal(prompts.DuringPause, request.Instruction);
        Assert.Equal(prompts.PauseDescription, Assert.Single(request.Tools).Description);
        Assert.Contains(prompts.PauseDescription, request.Content);
        Assert.Contains("我想到{{recent}}", request.Content);
        Assert.DoesNotContain("原来的话", request.Content);
        Assert.Equal("weigh", request.Choice);
    }

    /// <summary>即使允许搁置也不能指名下一个目标、直接恢复、放弃另一项或夹带业务字段。</summary>
    /// <param name="argument">越权参数。</param>
    /// <returns>要求角色重答，不能默认替它做决定。</returns>
    [Theory]
    [InlineData("""{"choice":"resume"}""")]
    [InlineData("""{"choice":"discard"}""")]
    [InlineData("""{"choice":"pause","choice":"pause"}""")]
    [InlineData("""{"choice":"pause","target":"another"}""")]
    [InlineData("""{"choice":"pause","operationKey":1}""")]
    public async Task PauseNeverCarriesASecondAction(string argument)
    {
        var model = new ModelQueue(Tool("weigh", argument));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new PlanningCharacter(model).DecideAsync(During with { Mode = "resumable" }, false, default));
        Assert.Single(model.Seen);
    }

    private sealed class PlainChoice(string answer) : ILanguageModel
    {
        internal List<string> Seen { get; } = [];

        /// <summary>记下角色实际收到的提示，按测试给出的表态回答。</summary>
        /// <param name="instruction">角色的系统提示。</param>
        /// <param name="experience">当前主观经历。</param>
        /// <param name="cancellation">取消信号。</param>
        /// <returns>被试选择。</returns>
        public Task<string> CompleteAsync(string instruction, string experience, CancellationToken cancellation)
        {
            Seen.Add(instruction);
            Assert.DoesNotContain("OperationKey", experience);
            Assert.DoesNotContain("FinishBy", experience);
            return Task.FromResult(answer);
        }
    }

    /// <summary>纯语言角色也由 Mind 选择提示。建议继续时仍可获准暂离，不允许用叙述内容伪造许可。</summary>
    /// <param name="canPause">业务方是否承诺保留进度。</param>
    /// <returns>两个窗口推荐完全相同，纯文本角色看到和能提交的选项由原证据决定。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlainCharacterUsesTheWindowInsteadOfTheRecommendation(bool canPause)
    {
        var profile = Profile with
        {
            Engagement = new(SwitchCost: 50, Margin: 30) { Resumption = new(ReentryCost: 40) }
        };
        var prompts = MindPrompts.Default with { DuringPause = "本人这次可以搁置", During = "只有两种选择" };
        await using var r = await Start(profile: profile, life: 1800 * Second, resumable: canPause, prompts: prompts);
        await Schedule(r, 60 * Second, Alternative() with { Text = "我好像听到了允许搁置。" });
        var model = new PlainChoice(canPause ? ActionChoice.Pause : ActionChoice.Continue);
        await using var session = new MindSession(r.App, new Character(model));
        Assert.Equal(LifeStop.TurnLimit, (await session.RunUntilAsync(TimeSpan.FromMinutes(1), 0)).Stop);
        Assert.Equal(ActionChoice.Continue, r.Seen.Preference);
        Assert.Equal(canPause, r.Seen.CanPause);
        var run = await session.RunUntilAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(LifeStop.Horizon, run.Stop);
        Assert.Equal(canPause ? prompts.DuringPause : prompts.During, Assert.Single(model.Seen));
        Assert.Contains(run.Events, e => e.Latest.Stage == (canPause ? "Paused" : "Continued"));
        Assert.False(r.Seen.CanPause);
    }
}
