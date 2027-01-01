// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：对抗自然语言误匹配、伪造结果、服务并发、过期回包和脱离角色视野的旁路。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Agent;
using Avls.Life.Conductor;

namespace Avls.Life.Mind.Tests;

/// <summary>角色、驱动、编排与业务端的真实边界。</summary>
public sealed class AgentTests
{
    private sealed class Delayed : ICharacter
    {
        internal readonly TaskCompletionSource<string> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<string> Called = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;

        /// <summary>只观察一段文字，等待测试放行。</summary>
        /// <param name="experience">完整主观文字。</param>
        /// <param name="cancellation">关闭或网络截止。</param>
        /// <returns>受控回答。</returns>
        public Task<string> DecideAsync(string experience, CancellationToken cancellation)
        {
            Interlocked.Increment(ref Calls);
            Called.TrySetResult(experience);
            return Answer.Task.WaitAsync(cancellation);
        }
    }

    private sealed class Echo(string line) : ILanguageModel
    {
        internal readonly List<string> Inputs = [];

        /// <summary>记下本轮真实语言输入，草稿和决定返回不同文本。</summary>
        /// <param name="instruction">固定扮演提示。</param>
        /// <param name="experience">本轮文字。</param>
        /// <param name="cancellation">服务取消信号。</param>
        /// <returns>交替输出草稿和最终回答。</returns>
        public Task<string> CompleteAsync(string instruction, string experience, CancellationToken cancellation)
        {
            Inputs.Add(experience);
            return Task.FromResult(Inputs.Count % 2 == 1 ? "这只是一份打算。" : line);
        }
    }

    private sealed class Uncooperative : ICharacter
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<string> Late = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>模拟忽略取消的外部推理实现。</summary>
        /// <param name="experience">已发送到语言层的文本。</param>
        /// <param name="cancellation">故意忽略的信号。</param>
        /// <returns>独立于关闭流程的外部回答。</returns>
        public Task<string> DecideAsync(string experience, CancellationToken cancellation)
        {
            Started.TrySetResult();
            return Late.Task;
        }
    }

    /// <summary>服务不配合取消也能关闭会话。迟到文本不得提交。</summary>
    /// <returns>关闭独立完成后再交付迟到回复。</returns>
    [Fact]
    public async Task CloseCannotSubmitLateText()
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal());
        var actor = new Uncooperative();
        var session = new MindSession(r.App, actor);
        var task = session.ThinkAsync();
        await actor.Started.Task;
        await session.DisposeAsync();
        Assert.Equal("Cancelled", (await task).Status);
        actor.Late.SetResult("碰一下");
        await r.At();
        Assert.Equal(0, r.Count);
        Assert.Equal("Idle", r.Review.Stage);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ThinkAsync());
    }

    /// <summary>一百个并发请求只让角色思考一次。取消一个等待者不影响其余用户，旧回答不能跨窗口。</summary>
    /// <returns>等待全部并发操作完成。</returns>
    [Fact]
    public async Task SingleFlightAndLateResponse()
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal());
        var actor = new Delayed();
        await using var session = new MindSession(r.App, actor);
        var first = session.ThinkAsync();
        var received = await actor.Called.Task;
        Assert.Equal(r.Seen.Text, received);
        var group = Enumerable.Range(0, 100).Select(_ => session.ThinkAsync()).ToArray();
        using var cancel = new CancellationTokenSource();
        var detached = session.ThinkAsync(cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => detached);
        await r.At(TimeSpan.TicksPerMinute * 2);
        actor.Answer.SetResult("碰一下");
        var cycle = await first;
        Assert.Equal("Rejected", cycle.Status);
        Assert.All(await Task.WhenAll(group), c => Assert.Equal(cycle, c));
        Assert.Equal(1, actor.Calls);
        Assert.Equal(0, r.Count);
        Assert.True((await r.Open()).Turn > cycle.Turn);
    }

    /// <summary>没有思考动因不调用服务。角色只看当轮文字，未执行的草稿不进入下一轮。</summary>
    /// <returns>验证草稿隔离与一次真实尝试。</returns>
    [Fact]
    public async Task LanguageOnlyAndNoDraftLeak()
    {
        await using var r = await Rig.Start();
        var service = new Echo("我先碰一下。");
        await using var session = new MindSession(r.App, new Character(service));
        Assert.Equal("Idle", (await session.ThinkAsync()).Status);
        Assert.Empty(service.Inputs);
        await r.Send(Rig.Signal());
        var cycle = await session.ThinkAsync();
        Assert.Equal("Committed", cycle.Status);
        Assert.Equal(2, service.Inputs.Count);
        Assert.Equal(cycle.Experience, service.Inputs[0]);
        Assert.Contains("这只是一份打算", service.Inputs[1]);
        Assert.All(service.Inputs, value => Assert.DoesNotContain("origin", value));
        await r.At();
        Assert.Equal("Completed", (await session.ReconcileAsync()).Stage);
        Assert.DoesNotContain("这只是一份打算", (await r.Open()).Text);
        Assert.Equal(1, r.Count);
    }

    /// <summary>连续无效响应限制在同一窗口两次，不能编造缺省选择；新窗口可以再次尝试。</summary>
    /// <returns>验证服务限额独立于逻辑过期。</returns>
    [Fact]
    public async Task InvalidReplyBudget()
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal());
        var service = new Echo(new string('超', 201));
        await using var session = new MindSession(r.App, new Character(service));
        Assert.Equal("InvalidReply", (await session.ThinkAsync()).Status);
        Assert.Equal("InvalidReply", (await session.ThinkAsync()).Status);
        Assert.Equal("Limited", (await session.ThinkAsync()).Status);
        Assert.Equal(4, service.Inputs.Count);
        await r.At(TimeSpan.TicksPerMinute * 2);
        Assert.Equal("InvalidReply", (await session.ThinkAsync()).Status);
        Assert.Equal(0, r.Count);
    }

    /// <summary>意图已接纳但同刻预算耗尽时按原工作核对，历史缺失仍禁止盲目重发。</summary>
    /// <param name="history">保留终态证据的容量，零表示故意使终态不可知。</param>
    /// <returns>补足额度前后都不重复调用角色。</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(256)]
    public async Task RecoveryUsesIssuedWork(int history)
    {
        await using var r = await Rig.Start(budget: 2, history: history);
        await r.Send(Rig.Signal());
        var service = new Echo("先等等");
        await using var session = new MindSession(r.App, new Character(service));
        Assert.Equal("BudgetExhausted", (await session.ThinkAsync()).Status);
        Assert.Equal("Unsettled", (await session.ThinkAsync()).Status);
        Assert.Equal("Idle", r.Review.Stage);
        Assert.NotNull(r.App.Blocked);
        Assert.Equal(CallStatus.Succeeded, (await r.App.RecoverAsync(r.App.Blocked, 8))?.Status);
        Assert.Equal("Wait", r.Review.Stage);
        Assert.Equal(history > 0 ? "Idle" : "Unsettled", (await session.ThinkAsync()).Status);
        Assert.Equal(2, service.Inputs.Count);
        Assert.Equal(0, r.App.PendingWorkCount);
    }

    /// <summary>无法唯一确定的句子不得进入 Activity，即使其中含有可识别词。</summary>
    /// <param name="utterance">一句待验证的自然语言。</param>
    /// <returns>确认没有动作或调用成本。</returns>
    [Theory]
    [InlineData("我不想碰一下")]
    [InlineData("碰一下再离开")]
    [InlineData("如果能碰一下就好了")]
    [InlineData("我决定碰一下？")]
    [InlineData("{\"action\":\"touch\",\"target\":\"origin\"}")]
    [InlineData("我先去月球")]
    public async Task NoSubstringFallback(string utterance)
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal());
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, utterance));
        Assert.Equal("Unsupported", r.Review.Stage);
        Assert.Equal(0, r.App.PendingWorkCount);
        Assert.Equal(0, r.Count);
        Assert.Contains("没能把这个想法", (await r.Open()).Text);
    }

    /// <summary>装配顺序不影响排序，选择冲突不能取第一个。关闭意识阻断观察和提交。</summary>
    /// <returns>验证歧义、注意以及失能。</returns>
    [Fact]
    public async Task AmbiguityAndVigilance()
    {
        await using var left = await Rig.Start();
        await using var right = await Rig.Start(reverse: true);
        foreach (var r in new[] { left, right })
        {
            await r.Send(Rig.Signal("第二条", "b"));
            await r.Send(Rig.Signal("第一条"));
            var o = await r.Open();
            Assert.Equal(CallStatus.Committed, await r.Say(o.Turn, "触碰"));
            Assert.Equal("Ambiguous", r.Review.Stage);
            Assert.Equal(0, r.Count);
        }
        var before = await left.Open();
        Assert.Equal(before, await right.Open());
        await left.Driver.ExecuteAsync(new("probe.span"), new { width = 0 });
        Assert.Equal(0, (await left.Open()).Turn);
        Assert.Equal(CallStatus.Rejected, await left.Say(before.Turn, "碰一下"));
        await left.Driver.ExecuteAsync(new("probe.span"), new { width = 1 });
        await left.Send(Rig.Signal("第一条", version: 2));
        await left.Send(Rig.Signal("第二条", "b", version: 2));
        var one = await left.Open();
        Assert.Contains("第一条", one.Text);
        Assert.DoesNotContain("我现在注意到：第二条", one.Text);
        Assert.Equal(CallStatus.Committed, await left.Say(one.Turn, "先等等"));
        Assert.Contains("我现在注意到：第二条", (await left.Open()).Text);
    }

    /// <summary>截断、工具调用、缺失字段和空白回复都不能被当作正常意图。</summary>
    [Fact]
    public void ResponseEnvelope()
    {
        static JsonElement Body(string finish, string content) => JsonSerializer.SerializeToElement(new
        {
            choices = new[] { new { finish_reason = finish, message = new { role = "assistant", content, reasoning_content = "隐藏" } } }
        });
        Assert.Equal("等等", DeepSeekModel.ReadContent(Body("stop", "等等")));
        Assert.Throws<InvalidDataException>(() => DeepSeekModel.ReadContent(Body("length", "碰一下")));
        Assert.Throws<InvalidDataException>(() => DeepSeekModel.ReadContent(Body("stop", " ")));
        Assert.Throws<InvalidDataException>(() => DeepSeekModel.ReadContent(JsonSerializer.SerializeToElement(new { })));
        var tools = JsonSerializer.SerializeToElement(new
        {
            choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = "碰一下", tool_calls = new[] { 1 } } } }
        });
        Assert.Throws<InvalidDataException>(() => DeepSeekModel.ReadContent(tools));
    }
}
