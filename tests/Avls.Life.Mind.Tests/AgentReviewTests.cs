// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：逐项验证复核策略、真实分类记录及取消边界，防止性能优化扩大执行权。
// ============================================================================


using System.Text.Json;
using Avls.Framework;
using Avls.Life.Agent;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Mind;
using static Avls.Life.Mind.Tests.ModelQueue;

namespace Avls.Life.Mind.Tests;

/// <summary>仅用预先留存的模型提议，走真实协议和与线上相同的复核逻辑。</summary>
public sealed class AgentReviewTests
{
    private const string Choose = """{"kind":"now","pick":1}""";
    private const string Wait = """{"kind":"wait","pick":0}""";

    /// <summary>有可能直接执行、需要澄清、带正文、重名或多项的提议保留一次语义复核。</summary>
    /// <param name="condition">影响复核的语境或初判。</param>
    /// <param name="review">是否预期再向解释者核对一次。</param>
    /// <returns>特意让复核答案不同，验证最终采用的是正确阶段的输出。</returns>
    [Theory]
    [InlineData("exact", true)]
    [InlineData("phrase", false)]
    [InlineData("always", true)]
    [InlineData("duplicate", true)]
    [InlineData("has_body", true)]
    [InlineData("can_speak", true)]
    [InlineData("question", true)]
    [InlineData("ambiguous", true)]
    [InlineData("multiple", true)]
    [InlineData("later", false)]
    [InlineData("negative", false)]
    public async Task ReviewFollowsScope(string condition, bool review)
    {
        var input = new MeaningInput(condition is "exact" or "later" ? "移到窗边 。" : "我想去窗边",
            condition == "has_body", [new("移到窗边", false),
                new(condition == "duplicate" ? "移到窗边" : "告诉身边的人", condition == "can_speak")],
            condition == "question" ? "刚才那件事" : null);
        string first = condition switch
        {
            "ambiguous" or "multiple" or "negative" => JsonSerializer.Serialize(new { kind = condition, pick = 0 }),
            "later" => """{"kind":"later","pick":1}""",
            _ => Choose
        };
        var model = new ModelQueue(Check(first), Plain(Wait));
        var result = await new InterpretingAgent(model, refine: false, reviewAll: condition == "always")
            .InterpretAsync(input, default);
        Assert.Equal(MeaningInterpreter.Parse(review ? Wait : first, 2), result);
        Assert.Equal(review ? 2 : 1, model.Seen.Count);
        Assert.Equal("check_reading", model.Seen[0].Choice);
        if (!review) return;
        Assert.Equal("none", model.Seen[1].Choice);
        Assert.Equal(first, Assert.Single(Assert.Single(model.Seen[1].History).Calls).Arguments);
    }

    /// <summary>初判不合法时不允许通过第二次猜测重新取得权限，连不带正文的普通转述也得检查。</summary>
    /// <returns>只调用一次，直接拒绝。</returns>
    [Fact]
    public async Task InvalidPickNeverRetried()
    {
        var m = new ModelQueue(Check("""{"kind":"now","pick":2}"""), Plain(Choose));
        await Assert.ThrowsAsync<InvalidDataException>(() => new InterpretingAgent(m)
            .InterpretAsync(new("我想去窗边", false, [new("移到窗边", false)]), default));
        Assert.Single(m.Seen);
    }

    /// <summary>以真实的二十四份初判和复核回包验证两套策略。输入与正确标签由独立脚本比对。</summary>
    /// <returns>对照每项正式结论，统计节省的复核次数，不假设一律需要或一律省略。</returns>
    [Fact]
    public async Task CompareRealPrimaryReadings()
    {
        using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(
            Path.Combine(AppContext.BaseDirectory, "evidence", "agent-evaluation.json")));
        var rows = doc.RootElement.GetProperty("Results");
        Assert.Equal(24, rows.GetArrayLength());
        int reviews = 0;
        foreach (var row in rows.EnumerateArray())
        {
            var input = row.GetProperty("Example").GetProperty("Input").Deserialize<MeaningInput>()!;
            var recorded = row.GetProperty("Actual").Deserialize<Meaning>()!;
            var calls = row.GetProperty("Calls");
            string first = calls[0].GetProperty("Tools")[0].GetProperty("Arguments").GetString()!;
            string second = calls[1].GetProperty("Text").GetString()!;
            Assert.Equal(row.GetProperty("Initial").Deserialize<Meaning>(), MeaningInterpreter.Parse(first, input.Options.Length));
            foreach (bool all in new[] { true, false })
            {
                var model = new ModelQueue(Check(first), Plain(second));
                var actual = await new InterpretingAgent(model, refine: false, reviewAll: all).InterpretAsync(input, default);
                Assert.Equal(recorded, actual);
                if (all) Assert.Equal(2, model.Seen.Count);
                else reviews += model.Seen.Count - 1;
                Assert.All(model.Seen, p => Assert.DoesNotContain("Expected", p.Content));
            }
        }
        Assert.Equal(6, reviews);
    }

    /// <summary>重复正文、无效转义或同时夹带其他调用的回复都不能被当作角色最后一句话。</summary>
    /// <param name="message">模拟外部返回的助手消息。</param>
    [Theory]
    [InlineData("""{"role":"assistant","content":"撤回","content":"继续"}""")]
    [InlineData("""{"role":"assistant","content":"继续","server_tool_calls":[]}""")]
    [InlineData("""{"role":"assistant","content":"继续","function_call":{}}""")]
    [InlineData("""{"role":"assistant","content":"\udfff"}""")]
    public void RejectMalformedText(string message)
    {
        using var response = JsonDocument.Parse("""{"choices":[{"finish_reason":"stop","message":""" + message + "}]}");
        Assert.Throws<InvalidDataException>(() => DeepSeekModel.ReadContent(response.RootElement));
    }

    /// <summary>换行归一化仅用于代码生成的系统前缀。角色自己的材料按原样保存。</summary>
    /// <returns>不同操作系统签出源码时使用相同的系统文字。</returns>
    [Fact]
    public async Task PortableInstructions()
    {
        var model = new ModelQueue(Plain("等等"));
        var dialog = new ToolDialog(model, "上\r\n下", "甲\r\n乙");
        await dialog.FinishAsync(false, default);
        Assert.Equal("上\n下", model.Seen[0].Instruction);
        Assert.Equal("甲\r\n乙", model.Seen[0].Content);
    }

    private sealed class LateModel : IAgentModel
    {
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<AgentReply> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>工具提议已到，最终定稿故意忽略取消并迟到。</summary>
        /// <param name="prompt">同一轮提议或定稿。</param>
        /// <param name="cancellation">上层已取消的信号。</param>
        /// <returns>受测试控制的最终一句话。</returns>
        public Task<AgentReply> RespondAsync(AgentPrompt prompt, CancellationToken cancellation)
        {
            if (prompt.Choice == "arrange") return Task.FromResult(Note("没有定稿", "start", "未提交", 1));
            Waiting.SetResult();
            return Answer.Task;
        }
    }

    /// <summary>一个在途对话只允许一个推进者。重叠请求不能关闭原对话或使原回复失效。</summary>
    /// <returns>先挂起定稿，再竞争请求工具及第二次定稿，最后只允许原请求完成一次。</returns>
    [Fact]
    public async Task DialogRejectsConcurrentAdvancement()
    {
        var model = new LateModel();
        var dialog = new ToolDialog(model, "角色", "眼下的事", new AgentTool("read_earlier", "回看", "{}"));
        var final = dialog.FinishAsync(false, default);
        await model.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => dialog.FinishAsync(false, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => dialog.UseAsync("required", _ => "越界", default));
        model.Answer.SetResult(Plain("先等一等。"));
        Assert.Equal("先等一等。", await final);
        await Assert.ThrowsAsync<InvalidOperationException>(() => dialog.FinishAsync(false, default));
    }

    /// <summary>工具已返回，定稿前关闭会话。迟到的回复不得创建下一次可恢复的提议。</summary>
    /// <returns>会话关闭后读取原窗口，原始计划和备忘都不应改变。</returns>
    [Fact]
    public async Task ClosingDuringFinalReplyLeavesNoPreparedNote()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        var role = new LateModel();
        var dm = new ModelQueue();
        var session = new MindSession(r.App, new PlanningCharacter(role), new InterpretingAgent(dm));
        var flight = session.ThinkAsync();
        await role.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await session.DisposeAsync();
        Assert.Equal("Cancelled", (await flight).Status);
        role.Answer.SetResult(Plain("碰一下"));
        var desk = r.Driver.Query(new("lc.mind.desk")).Result.ReadAs<MindDesk>();
        Assert.True(desk.Turn > 0);
        Assert.Null(desk.Prepared);
        Assert.Empty(desk.Memos);
        Assert.Equal("empty", desk.Mode);
        Assert.Empty(dm.Seen);
        Assert.Equal(0, r.Count);
    }
}
