// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：检查真实应用中的模板所有权、窗口回执、模式隔离、重试和工具权限。
// ============================================================================

using Avls.Framework;
using Avls.Life.Agent;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Mind;
using static Avls.Life.Mind.Tests.ModelQueue;

namespace Avls.Life.Mind.Tests;

/// <summary>在真正的认知、语义、活动事务上检查私有历史进入下一次模型请求的条件。</summary>
public sealed class RoleJournalTests
{
    private const string Wait = """{"kind":"wait","pick":0}""";
    private static InterpretingAgent Dm(int turns = 1) =>
        new(new ModelQueue([.. Enumerable.Repeat(Check(Wait), turns)]));

    // 站在不持有应用身份的外层适配器一侧，模拟复用返回值、复制以及更改可变数组。
    private sealed class Wrapper(PlanningCharacter inner, string action) : IPlanningCharacter
    {
        private RoleDecision? _old;

        /// <summary>只操作角色公开返回的表态，不持有私有历史句柄。</summary>
        /// <param name="view">本轮个人视野。</param>
        /// <param name="verifying">核对标志。</param>
        /// <param name="cancellation">当前轮的取消信号。</param>
        /// <returns>被包装的原表态或经刻意改动的副本。</returns>
        public async Task<RoleDecision> DecideAsync(RoleView view, bool verifying, CancellationToken cancellation)
        {
            if (action == "reuse" && _old is not null) return _old;
            var decision = await inner.DecideAsync(view, verifying, cancellation);
            _old = decision;
            if (action == "steps") decision.Note!.Steps[0] = "另一个做法";
            return action == "text" ? decision with { Text = "其他表态" } : decision with { };
        }
    }

    /// <summary>相同内容的副本可以转交。改动决定或便签后，原始消息与消费回执无法对应，不能提交。</summary>
    /// <param name="action">适配器对原始决定的处理。</param>
    /// <returns>校验失败不调用独立语义通道。</returns>
    [Theory]
    [InlineData("copy")]
    [InlineData("text")]
    [InlineData("steps")]
    public async Task BoundToFinalDecision(string action)
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        var role = new ModelQueue(Note("提醒", "start", "任务", 1), Plain("等待"));
        var wrapped = new Wrapper(new PlanningCharacter(role), action);
        var dm = new ModelQueue(Check(Wait));
        await using var session = new MindSession(r.App, wrapped, new InterpretingAgent(dm));
        Assert.Equal(action == "copy" ? "Committed" : "InvalidReply", (await session.ThinkAsync()).Status);
        Assert.Equal(action == "copy" ? 1 : 0, dm.Seen.Count);
    }

    /// <summary>即便调用者故意复用公开的决定对象，也不能把前一个角色的原始输入和续接字段带进另一应用。</summary>
    /// <returns>两个世界都能消费同一条普通文字，只有真正产生对话的一方拥有其历史。</returns>
    [Fact]
    public async Task ReusedValueCannotCarryAnotherSubjectsHistory()
    {
        await using var first = await Rig.Start(semantic: true);
        await using var second = await Rig.Start(semantic: true);
        var role = new ModelQueue(Note(), Plain("等待"));
        var wrapped = new Wrapper(new PlanningCharacter(role), "reuse");
        foreach (var r in new[] { first, second })
        {
            await r.Send(Rig.Signal(r == first ? "仅角色甲曾看到" : "仅角色乙曾看到"));
            await using var session = new MindSession(r.App, wrapped, Dm());
            Assert.Equal("Committed", (await session.ThinkAsync()).Status);
        }
        Assert.Equal(2, role.Seen.Count);
        await second.At(5 * TimeSpan.TicksPerMinute);
        var later = new ModelQueue(Note(), Plain("继续等待"));
        await using var next = new MindSession(second.App, new PlanningCharacter(later), Dm());
        Assert.Equal("Committed", (await next.ThinkAsync()).Status);
        Assert.Equal(0, later.Seen[0].Prior!.Count);
        Assert.DoesNotContain("仅角色甲", later.Seen[0].Content);
    }

    /// <summary>解释方的分类要求和核对反馈单独装配。动态选项不能嵌入其他槽。</summary>
    /// <returns>同一个通用对话引擎严格区分两份材料及工具。</returns>
    [Fact]
    public async Task IndependentMeaningPrompts()
    {
        var definition = MeaningPrompts.Default with
        {
            Instruction = "独立解释输入。", Review = "复核一次。", Description = "核对候选",
            Selected = "这一项是{{phrase}}。"
        };
        var dm = new ModelQueue(Check("""{"kind":"now","pick":1}"""), Plain(Wait));
        var agent = new InterpretingAgent(dm, reviewAll: true, prompts: definition);
        var meaning = await agent.InterpretAsync(new("先等等", false, [new("候选{{persona}}", false)]), default);
        Assert.Equal("wait", meaning.Kind);
        Assert.All(dm.Seen, p =>
        {
            Assert.Equal("独立解释输入。复核一次。", p.Instruction);
            Assert.Equal(definition.Description, Assert.Single(p.Tools).Description);
            Assert.Null(p.Prior);
        });
        Assert.Equal("这一项是候选{{persona}}。", Assert.Single(Assert.Single(dm.Seen[1].History).Answers));
    }

    /// <summary>布局、系统指示、工具说明和本地工具回复均由这一实例的 Mind 注入。</summary>
    /// <returns>填入的资料不再被解释为模板，故意省略的栏目不泄露给角色，也不能改变 DM。</returns>
    [Fact]
    public async Task MindSuppliesPrompts()
    {
        var template = MindPrompts.Default with
        {
            Instruction = "本例的角色要求",
            Layout = "{{senses}}\n{{stage}}\n{{choices}}", Decide = "自己选择", ArrangeDescription = "自定义便签",
            StagedResult = "本人暂存{{next}}", FirstStep = "首项{{first}}"
        };
        await using var r = await Rig.Start(semantic: true, prompts: template);
        Assert.Equal(template, r.Driver.Query(new("lc.mind.prompts")).Result.ReadAs<MindPrompts>());
        Assert.Equal(CallStatus.Unauthorized, r.Actor.Query(new("lc.mind.prompts")).Status);
        Assert.Equal(CallStatus.Unauthorized, r.Actor.Query(new("lc.dm.was_accepted"),
            new { turn = 1L, text = "等待" }).Status);
        await r.Send(Rig.Signal("有字样{{persona}}"));
        var role = new ModelQueue(Note("待办", "start", "验证目标", 1), Plain("等待"));
        var dm = new ModelQueue(Check(Wait));
        await using var session = new MindSession(r.App, new PlanningCharacter(role), new InterpretingAgent(dm));
        var cycle = await session.ThinkAsync();
        Assert.Equal("Committed", cycle.Status);
        Assert.All(role.Seen, p =>
        {
            Assert.Equal(template.Instruction, p.Instruction);
            Assert.Contains("有字样{{persona}}", p.Content);
            Assert.DoesNotContain("我习惯", p.Content);
            Assert.Contains("自己选择", p.Content);
            Assert.Equal("自定义便签", p.Tools.Single(t => t.Name == "arrange").Description);
        });
        Assert.Equal("本人暂存首项碰一下", Assert.Single(Assert.Single(role.Seen[1].History).Answers));
        Assert.DoesNotContain(template.Instruction, Assert.Single(dm.Seen).Instruction);
        Assert.True(r.Driver.Query(new("lc.dm.was_accepted"), new { turn = cycle.Turn, text = "等待" }).Result.GetBoolean());
        Assert.False(r.Driver.Query(new("lc.dm.was_accepted"), new { turn = cycle.Turn, text = "等" }).Result.GetBoolean());
        Assert.Equal(0, r.Count);
    }

    /// <summary>模板配置错误在首次请求前停止。实际上可见的历史工具不应成为任意可读取的模板列。</summary>
    /// <returns>不存在的槽、敏感槽和缺陷模板都不触发网络。</returns>
    [Fact]
    public async Task UnknownSlotsAreClosed()
    {
        foreach (string field in new[] { "{{earlier}}", "{{turn}}", "{{thought}}", "{{choices" })
        {
            await using var r = await Rig.Start(semantic: true, prompts: MindPrompts.Default with { Layout = field });
            await r.Send(Rig.Signal());
            var model = new ModelQueue();
            await using var session = new MindSession(r.App, new PlanningCharacter(model), Dm());
            Assert.Equal("InvalidReply", (await session.ThinkAsync()).Status);
            Assert.Empty(model.Seen);
        }
    }

    /// <summary>相同角色跨连接延续原始消息。DM、另一个应用、关闭历史和更换思考模式都不能继承。</summary>
    /// <param name="change">切换运行设置或创建新的应用。</param>
    /// <returns>只有同主体且同策略才带入完整的上一轮。</returns>
    [Theory]
    [InlineData("same")]
    [InlineData("other")]
    [InlineData("disabled")]
    [InlineData("policy")]
    [InlineData("thinking")]
    [InlineData("expired")]
    public async Task PrivateAndScoped(string change)
    {
        const string marker = "private_signal_xyz";
        await using var first = await Rig.Start(semantic: true);
        await first.Send(Rig.Signal());
        var role = new ModelQueue(Note("私有备忘") with { ReasoningContent = marker },
            Plain("  等待。  ") with { ReasoningContent = "" });
        var dm = new ModelQueue(Check(Wait));
        await using (var original = new MindSession(first.App, new PlanningCharacter(role),
            new InterpretingAgent(dm), thinking: true))
            Assert.Equal("Committed", (await original.ThinkAsync()).Status);
        Assert.All(role.Seen, p =>
        {
            Assert.Equal(0, p.Prior!.Count);
            Assert.Equal("auto", DeepSeekModel.BuildPayload(p).GetProperty("tool_choice").GetString());
        });
        var semantic = Assert.Single(dm.Seen);
        Assert.False(semantic.Thinking);
        Assert.Null(semantic.Prior);
        Assert.DoesNotContain(marker, DeepSeekModel.BuildPayload(semantic).GetRawText());
        await using var second = await Rig.Start(semantic: true);
        var rig = change == "other" ? second : first;
        await rig.At(change == "expired" ? 6 * TimeSpan.TicksPerHour : 5 * TimeSpan.TicksPerMinute);
        await rig.Send(Rig.Signal("换一个观察", version: 2));
        bool native = change != "thinking";
        var next = new ModelQueue(Note() with { ReasoningContent = native ? "" : null },
            Plain("暂时等等。") with { ReasoningContent = native ? "" : null });
        await using var resumed = new MindSession(rig.App, new PlanningCharacter(next), Dm(),
            change == "policy" ? new(3) : null, native, change != "disabled");
        Assert.Equal("Committed", (await resumed.ThinkAsync()).Status);
        var prompt = next.Seen[0];
        var messages = DeepSeekModel.BuildPayload(prompt).GetProperty("messages");
        if (change == "same")
        {
            Assert.Equal(1, prompt.Prior!.Count);
            Assert.Equal(marker, messages[2].GetProperty("reasoning_content").GetString());
            Assert.Equal("  等待。  ", messages[4].GetProperty("content").GetString());
            Assert.DoesNotContain(marker, prompt.Content);
        }
        else
        {
            Assert.Equal(2, messages.GetArrayLength());
            Assert.DoesNotContain(marker, messages.GetRawText());
            if (change == "expired") Assert.Equal(1, prompt.Prior!.Dropped);
            if (change == "disabled") Assert.Null(prompt.Prior);
        }
    }

    /// <summary>解释失败后重试沿用原句，只有最终被消费的一份模型对话能进入下一轮。</summary>
    /// <returns>失败期间没有消费回执，不再调用规划模型，成功续交后也只有一份历史。</returns>
    [Fact]
    public async Task CommitAfterMeaningRetryOnce()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        var role = new ModelQueue(Note("先做打算"), Plain("等等"), Note(), Plain("继续等"));
        var dm = new ModelQueue(Check("bad"), Check(Wait), Check(Wait));
        await using var session = new MindSession(r.App, new PlanningCharacter(role), new InterpretingAgent(dm));
        var first = await session.ThinkAsync();
        Assert.Equal("InvalidMeaning", first.Status);
        bool Accepted() => r.Driver.Query(new("lc.dm.was_accepted"), new { turn = first.Turn, text = "等等" }).Result.GetBoolean();
        Assert.False(Accepted());
        Assert.Equal("Committed", (await session.ThinkAsync()).Status);
        Assert.True(Accepted());
        Assert.Equal(2, role.Seen.Count);
        await r.At(5 * TimeSpan.TicksPerMinute);
        Assert.Equal("Committed", (await session.ThinkAsync()).Status);
        Assert.Equal(4, role.Seen.Count);
        Assert.Equal(1, role.Seen[2].Prior!.Count);
        Assert.Same(role.Seen[2].Prior, role.Seen[3].Prior);
    }

    /// <summary>构造空闲会话不能抹掉在用前缀。实际切换到无历史策略后切回旧连接也不会恢复旧私有内容。</summary>
    /// <returns>核对跨会话驱动启动顺序与历史轮数。</returns>
    [Fact]
    public async Task JournalFollowsActualDriver()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        var firstRole = new ModelQueue(Note(), Plain("暂且等等"), Note(), Plain("再想想"));
        await using var first = new MindSession(r.App, new PlanningCharacter(firstRole), Dm(2));
        Assert.Equal(LifeStop.Horizon, (await first.RunUntilAsync(TimeSpan.Zero)).Stop);
        await using var idle = new MindSession(r.App, new Responses());
        var secondRole = new ModelQueue(Note(), Plain("再等等"));
        await using var second = new MindSession(r.App, new PlanningCharacter(secondRole), Dm());
        Assert.Equal(LifeStop.Horizon, (await second.RunUntilAsync(TimeSpan.FromMinutes(5))).Stop);
        Assert.Equal(1, secondRole.Seen[0].Prior!.Count);
        var noHistory = new ModelQueue(Note(), Plain("等等"));
        await using var pause = new MindSession(r.App, new PlanningCharacter(noHistory), Dm(), keepHistory: false);
        Assert.Equal(LifeStop.Horizon, (await pause.RunUntilAsync(TimeSpan.FromMinutes(10))).Stop);
        Assert.Null(noHistory.Seen[0].Prior);
        Assert.Equal(LifeStop.Horizon, (await first.RunUntilAsync(TimeSpan.FromMinutes(15))).Stop);
        Assert.Equal(0, firstRole.Seen[2].Prior!.Count);
    }

    private sealed class Invalidate(Rig rig) : IAgentModel
    {
        /// <summary>在定稿送回宿主之前撤换原始观察。</summary>
        /// <param name="prompt">实际请求。</param>
        /// <param name="cancellation">当前等待时限。</param>
        /// <returns>完整但已经失去原依据的表态。</returns>
        public async Task<AgentReply> RespondAsync(AgentPrompt prompt, CancellationToken cancellation)
        {
            if (prompt.Choice != "none") return Note("已经作废的便签");
            await rig.Send(Rig.Signal("已经换版的外界", version: 2));
            return Plain("不应带往下轮");
        }
    }

    /// <summary>窗口被撤换时看似完整的旧记录也不能成为下轮前缀。</summary>
    /// <returns>旧窗口和本轮记录都没有被误认成另一份历史。</returns>
    [Fact]
    public async Task RejectedWindowHasNoHistory()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        await using (var first = new MindSession(r.App, new PlanningCharacter(new Invalidate(r)), Dm()))
            Assert.NotEqual("Committed", (await first.ThinkAsync()).Status);
        var role = new ModelQueue(Note(), Plain("等等"));
        await using var next = new MindSession(r.App, new PlanningCharacter(role), Dm());
        Assert.Equal("Committed", (await next.ThinkAsync()).Status);
        Assert.Equal(0, role.Seen[0].Prior!.Count);
        Assert.DoesNotContain("作废", role.Seen[0].Content);
    }

    /// <summary>自动工具选择只影响服务的声明方式，收束时追加工具和其他阶段越权均须拒绝。</summary>
    /// <param name="last">是否在请求最终正文时插入工具。</param>
    /// <returns>没有发生提交，也不能积累这样的工具历史。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalPolicyStillWins(bool last)
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        var other = Tool("express", """{"intention":"等待","words":""}""", "wrong");
        var role = last ? new ModelQueue(Note(), other) : new ModelQueue(other);
        await using var session = new MindSession(r.App, new PlanningCharacter(role), Dm());
        Assert.Equal("InvalidReply", (await session.ThinkAsync()).Status);
        Assert.All(role.Seen, p =>
        {
            Assert.True(p.StableTools);
            Assert.DoesNotContain(p.Tools, t => t.Name == "express");
        });
        Assert.Equal(0, r.Count);
        Assert.Empty(r.Driver.Query(new("lc.mind.desk")).Result.ReadAs<MindDesk>().Memos);
    }
}
