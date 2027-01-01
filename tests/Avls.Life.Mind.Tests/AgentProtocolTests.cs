// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：验证原生工具响应、用量、纠错、未决语境和重启时的服务隔离。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Agent;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Mind;
using static Avls.Life.Mind.Tests.ModelQueue;

namespace Avls.Life.Mind.Tests;

/// <summary>将服务输入、短期记录和业务核对对应到同一组插件事务。</summary>
public sealed class AgentProtocolTests
{
    private const string Now = """{"kind":"now","pick":1}""";
    private const string Wait = """{"kind":"wait","pick":0}""";
    private const string Unsure = """{"kind":"ambiguous","pick":0}""";
    private static RoleView View(string? question = null) =>
        new("人设", "感觉", "", "", "", ["眼前的做法"], "", "", "", "", "empty", question);

    /// <summary>本地工具只许可一次状态纠正，不能利用重复调用覆盖在办目标。</summary>
    /// <param name="correct">第二次提议是否符合实际阶段。</param>
    /// <returns>成功时也只有第二条可随决定提交。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepairHasABudget(bool correct)
    {
        var restart = Note("不应写入", "start", "换一个目标", 1);
        var second = correct ? Note("原地修改", "revise", "", 1) : restart;
        var m = new ModelQueue(restart, Tool("arrange", second.Calls[0].Arguments, "second"), Plain("等一下"));
        var decision = new PlanningCharacter(m).DecideAsync(View() with { Mode = "active" }, false, default);
        if (correct)
        {
            var note = (await decision).Note!;
            Assert.Equal("revise", note.Edit);
            Assert.Equal("原地修改", note.Memo);
        }
        else await Assert.ThrowsAsync<InvalidDataException>(() => decision);
        Assert.Equal(correct ? 3 : 2, m.Seen.Count);
        Assert.Contains("未保存", m.Seen[1].History[0].Answers[0]);
    }

    /// <summary>原生函数调用、代码解释和纯文字三个阶段分开，仅接受完整的有名函数。</summary>
    [Fact]
    public void ToolEnvelope()
    {
        static JsonElement Body(string finish = "tool_calls", string? content = null, string type = "function") =>
            JsonSerializer.SerializeToElement(new { choices = new[] { new { finish_reason = finish,
                message = new { role = "assistant", content, tool_calls = new[] { new { type, id = "once",
                    function = new { name = "read_earlier", arguments = "{}" } } } } } } });
        Assert.Equal(new ToolCall("once", "read_earlier", "{}"), Assert.Single(DeepSeekModel.ReadCalls(Body()).Calls));
        Assert.Throws<InvalidDataException>(() => DeepSeekModel.ReadContent(Body()));
        Assert.Throws<InvalidDataException>(() => DeepSeekModel.ReadCalls(Body("stop")));
        Assert.Throws<InvalidDataException>(() => DeepSeekModel.ReadCalls(Body("length")));
        Assert.Throws<InvalidDataException>(() => DeepSeekModel.ReadCalls(Body(content: "混合内容")));
        Assert.Throws<InvalidDataException>(() => DeepSeekModel.ReadCalls(Body(type: "server")));
        using var bad = JsonDocument.Parse("""{"choices":[],"choices":[{}]}""");
        Assert.Throws<InvalidDataException>(() => DeepSeekModel.ReadCalls(bad.RootElement));
    }

    /// <summary>缓存按真实 token 汇总，缺失和冲突的字段不能假装命中或未命中。</summary>
    [Fact]
    public void MeterRequiresBothSides()
    {
        static ServiceUsage Parse(string json) => DeepSeekModel.ReadUsage(JsonSerializer.Deserialize<JsonElement>(json));
        var valid = Parse("""{"usage":{"total_tokens":120,"prompt_tokens":100,"completion_tokens":20,"prompt_cache_hit_tokens":80,"prompt_cache_miss_tokens":20}}""");
        Assert.Equal(new ServiceUsage(1, 120, 100, 20, 80, 20, 1), valid);
        var partial = Parse("""{"usage":{"total_tokens":130,"prompt_tokens":110,"completion_tokens":20,"prompt_cache_hit_tokens":80}}""");
        Assert.Equal(new ServiceUsage(2, 250, 210, 40, 80, 20, 1), valid.Add(partial));
        Assert.Equal(0, Parse("""{"usage":{"prompt_tokens":100,"prompt_cache_hit_tokens":80,"prompt_cache_miss_tokens":22}}""").Reported);
        Assert.Equal(0, Parse("""{"usage":{"prompt_tokens":100,"prompt_cache_hit_tokens":80,"prompt_cache_miss_tokens":20,"prompt_tokens_details":{"cached_tokens":3}}}""").Reported);
        Assert.Equal(0, Parse("""{"usage":{"prompt_tokens":100,"prompt_cache_hit_tokens":0,"prompt_cache_hit_tokens":80,"prompt_cache_miss_tokens":20}}""").Reported);
        Assert.Equal(0, Parse("""{"usage":{"prompt_tokens":100,"prompt_cache_hit_tokens":80,"prompt_cache_miss_tokens":20,"prompt_tokens_details":{"cached_tokens":"80"}}}""").Reported);
        Assert.Equal(new ServiceUsage(1), Parse("{}"));
    }

    /// <summary>目标没有步骤时工具允许一次核对。选择继续等待也永远不能算成走完所有步骤。</summary>
    /// <param name="choose">补问时是否已找到具体做法。</param>
    /// <returns>新建后的真实计划状态。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlanWithoutStepsIsOpen(bool choose)
    {
        await using var r = await Rig.Start(semantic: true, prompts: MindPrompts.Default);
        await r.Send(Rig.Signal());
        var first = Note("暂时考虑", "start", "先定目标");
        var second = Note("确认的备忘", "start", "先定目标", choose ? [1] : []);
        var role = new ModelQueue(first, Tool("arrange", second.Calls[0].Arguments, "two"), Plain("等一下"));
        var dm = new ModelQueue(Check(Wait), Plain(Wait));
        await using var session = new MindSession(r.App, new PlanningCharacter(role), new InterpretingAgent(dm));
        Assert.Equal("Committed", (await session.ThinkAsync()).Status);
        Assert.Contains("没有选出步骤", role.Seen[1].History[0].Answers[0]);
        Assert.Equal(3, role.Seen.Count);
        await r.At(TimeSpan.TicksPerMinute * 5);
        await r.Open();
        var panel = r.Driver.Query(new("lc.mind.desk")).Result.ReadAs<MindDesk>();
        Assert.Equal(choose ? "active" : "waiting", panel.Mode);
        Assert.Equal("确认的备忘", panel.Memos);
        Assert.DoesNotContain("已走完", panel.Plan);
        Assert.Equal(0, r.Count);
        if (choose) return;
        var later = new ModelQueue(Note("终于看清了", "revise", "", 1), Plain("碰一下"));
        await using var next = new MindSession(r.App, new PlanningCharacter(later), new InterpretingAgent(new ModelQueue(Check(Now), Plain(Now))));
        Assert.Equal("Committed", (await next.ThinkAsync()).Status);
        await r.At(r.App.Now.Ticks);
        await next.ReconcileAsync();
        await r.Open();
        Assert.Equal("finished", r.Driver.Query(new("lc.mind.desk")).Result.ReadAs<MindDesk>().Mode);
    }

    /// <summary>新表述中的原话和做法来自角色本身，不允许工具返回旧句或代替确认。</summary>
    /// <param name="args">待检查的重新表态工具参数。</param>
    /// <returns>相同表态与越过核对流程的尝试均失败。</returns>
    [Theory]
    [InlineData("""{"intention":"上次含糊的原话。","words":""}""")]
    [InlineData("""{"intention":"确认这样做","words":""}""")]
    [InlineData("""{"intention":"我说「这样」","words":"那样"}""")]
    [InlineData("""{"intention":"我要说话","words":"这句话」然后继续"}""")]
    public async Task CannotRepeatOrInventConfirmation(string args)
    {
        var role = new ModelQueue(Tool("express", args));
        await Assert.ThrowsAsync<InvalidDataException>(() => new PlanningCharacter(role).DecideAsync(
            View("上次含糊的原话"), false, default));
        Assert.Equal("express", Assert.Single(role.Seen).Choice);
    }

    /// <summary>一次补问只保留新表态的决定权，原始提议与格式反馈都留在工具对话中。</summary>
    /// <param name="correct">第二次是否符合要求。</param>
    /// <returns>连续错误在第二次终止，不合成原话，不越过核对。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryOnlyForTheSpeaker(bool correct)
    {
        const string rejected = """{"intention":"我要说：旧引语","words":"不应转交"}""";
        const string chosen = """{"intention":"我想给他回话","words":"改天再说"}""";
        var m = new ModelQueue(Tool("express", rejected), Tool("express", correct ? chosen : rejected, "second"));
        var view = View("我想说") with { Prompts = MindPrompts.WithRestatementRepair with { RestateRepair = "请重新提交" } };
        var decision = new PlanningCharacter(m).DecideAsync(view, false, default);
        if (correct) Assert.Equal(new RoleDecision("我想给他回话「改天再说」"), await decision);
        else await Assert.ThrowsAsync<InvalidDataException>(() => decision);
        Assert.Equal(2, m.Seen.Count);
        Assert.All(m.Seen, sent => Assert.Equal("express", sent.Choice));
        var previous = Assert.Single(m.Seen[1].History);
        Assert.Equal("请重新提交", Assert.Single(previous.Answers));
        Assert.Equal(rejected, Assert.Single(previous.Calls).Arguments);
    }

    /// <summary>提议工具和字段形状必须一次满足，不能借补问扩展权限。</summary>
    /// <param name="tool">模型选择的工具。</param>
    /// <param name="args">模型提交的完整参数。</param>
    /// <returns>错误响应不会获准第二次请求。</returns>
    [Theory]
    [InlineData("arrange", "{}")]
    [InlineData("express", """{"words":"缺失"}""")]
    [InlineData("express", """{"intention":"等一下","words":null}""")]
    [InlineData("express", """{"intention":"等一下","words":"","extra":true}""")]
    public async Task NoRetryForUnexpectedCalls(string tool, string args)
    {
        var m = new ModelQueue(Tool(tool, args));
        var view = View("我想说") with { Prompts = MindPrompts.WithRestatementRepair };
        await Assert.ThrowsAsync<InvalidDataException>(() => new PlanningCharacter(m).DecideAsync(view, false, default));
        Assert.Single(m.Seen);
    }

    /// <summary>同一窗口的消息没有原话时进入重新表达，真正的正文只向本人核对，解释者始终无法读到它。</summary>
    /// <returns>使用完整的模拟阅读和发信流程，确定知情和提交的先后顺序。</returns>
    [Fact]
    public async Task SpeakerSuppliesMissingWords()
    {
        await using var r = new Rig(Avls.MindLab.LifeAssembly.Build(semantic: true));
        await r.App.StartAsync();
        await Avls.MindLab.LifeAssembly.OrientAsync(r.App);
        var inbox = r.App.Client("inbox");
        long id = (await inbox.ExecuteAsync(new("im.deliver"), new { text = "仅在读完后可见" })).Result.GetInt64();
        var read = await r.Open();
        await r.Say(read.Turn, "查看手机消息");
        var options = r.Request.Input.Options;
        int reader = Array.FindIndex(options, o => o.Phrase == "查看手机消息") + 1;
        Assert.True(reader > 0);
        await r.Resolve(r.Request, "now", reader);
        await r.At(r.App.Now.Ticks);
        await r.At(r.App.Now.Ticks + 5 * TimeSpan.TicksPerSecond);
        await r.Reconcile();
        var panel = await r.Open();
        Assert.Contains("仅在读完后可见", panel.Text);
        await r.Say(panel.Turn, "跟对方说清我的想法");
        int position = Array.FindIndex(r.Request.Input.Options, o => o.NeedsWords) + 1;
        await r.Resolve(r.Request, "ambiguous", 0);
        string encoded = JsonSerializer.Serialize(new { kind = "now", pick = position });
        var role = new ModelQueue(Tool("express", """{"intention":"回复这条消息","words":"这是本人说的原话"}"""), Plain("确认这样做"));
        var dm = new ModelQueue(Check(encoded), Plain(encoded));
        await using var session = new MindSession(r.App, new PlanningCharacter(role), new InterpretingAgent(dm));
        var q = await session.ThinkAsync();
        Assert.Equal("express", Assert.Single(role.Seen).Choice);
        Assert.Equal("回复这条消息「这是本人说的原话」", q.Intention);
        Assert.Equal("Proposed", r.Review.Stage);
        Assert.All(dm.Seen, prompt =>
        {
            Assert.DoesNotContain("这是本人说的原话", prompt.Content);
            Assert.DoesNotContain("仅在读完后可见", prompt.Content);
        });
        var confirm = await session.ThinkAsync();
        Assert.True(confirm.Verifying);
        Assert.Contains("这是本人说的原话", role.Seen[1].Content);
        await r.At(r.App.Now.Ticks);
        Assert.Equal("Completed", (await session.ReconcileAsync()).Stage);
        Assert.Equal("这是本人说的原话", inbox.Query(new("im.receipt"), new { id })
            .Result.ReadAs<Avls.Life.Messenger.MessageReceipt>().Answer);
    }

    /// <summary>计划引用了观察外的序号，原提议整体作废。只有本人完整重提才允许继续。</summary>
    /// <param name="count">当下剩余的可见项数。</param>
    /// <param name="correct">本人第二次提交是否合法。</param>
    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(0, false)]
    public async Task RepairExpiredChoice(int count, bool correct)
    {
        var first = Note("不要采用", "revise", "", 1, 2);
        var second = !correct ? first : count == 0 ? Note("我再考虑") : Note("重拟", "revise", "", 1);
        var m = new ModelQueue(first, Tool("arrange", second.Calls[0].Arguments, "fresh"), Plain("稍等"));
        var view = View() with
        {
            Choices = count == 0 ? [] : ["现在看得见的"],
            Prompts = MindPrompts.WithChoiceRepair with { ChoiceIssue = "还可见{{count}}项。" },
            Mode = "active"
        };
        var decision = new PlanningCharacter(m).DecideAsync(view, false, default);
        if (correct)
        {
            var note = (await decision).Note!;
            Assert.Equal(count == 0 ? "我再考虑" : "重拟", note.Memo);
            Assert.Equal(view.Choices, note.Steps);
        }
        else await Assert.ThrowsAsync<InvalidDataException>(() => decision);
        Assert.Equal(correct ? 3 : 2, m.Seen.Count);
        var rejected = Assert.Single(m.Seen[1].History);
        Assert.Equal(first.Calls[0].Arguments, Assert.Single(rejected.Calls).Arguments);
        Assert.Contains($"还可见{count}项。", Assert.Single(rejected.Answers));
    }

    /// <summary>畸形输入、错误权限和未启用补正的协议均不会获得额外服务调用。</summary>
    [Theory]
    [InlineData(false, """{"memo":"","edit":"start","goal":"原计划","steps":[2]}""")]
    [InlineData(true, """{"memo":"","edit":"start","goal":"原计划","steps":[2,"1"]}""")]
    [InlineData(true, """{"memo":"","edit":"start","goal":"原计划","steps":[2],"extra":"x"}""")]
    [InlineData(true, """{"memo":"","edit":"unknown","goal":"","steps":[2]}""")]
    public async Task MalformedOrLegacyChoicesAreRejected(bool repair, string submitted)
    {
        var m = new ModelQueue(Tool("arrange", submitted));
        var view = View() with { Prompts = repair ? MindPrompts.WithChoiceRepair : MindPrompts.WithRestatementRepair };
        await Assert.ThrowsAsync<InvalidDataException>(() => new PlanningCharacter(m).DecideAsync(view, false, default));
        Assert.Single(m.Seen);
    }
}
