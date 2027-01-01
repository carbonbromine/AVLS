// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：独立验证解释服务的最小披露、错判、冻结绑定、取消、幂等、故障恢复及正文所有权。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Agent;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Messenger;
using Avls.MindLab;

namespace Avls.Life.Mind.Tests;

/// <summary>语义建议不具备执行权。用真实插件事务验证服务层失误不会越过窗口和目标边界。</summary>
public sealed class SemanticTests
{
    private sealed class Speaker(params string[] lines) : ICharacter
    {
        internal int Calls;
        /// <summary>只按当前请求交付一句预先选定的测试原话。</summary>
        /// <param name="experience">真实窗口的角色文字。</param>
        /// <param name="cancellation">会话关闭信号。</param>
        /// <returns>用于验证边界的一句原文。</returns>
        public Task<string> DecideAsync(string experience, CancellationToken cancellation)
        {
            Assert.DoesNotContain("origin", experience);
            return Task.FromResult(lines[Calls++]);
        }
    }

    private sealed class RoleModel : ILanguageModel
    {
        internal List<string> Views { get; } = [];

        /// <summary>依次模拟起草、本人决定与对照原话的核对。</summary>
        /// <param name="instruction">当前角色任务，与模拟世界隔离。</param>
        /// <param name="experience">唯一允许的角色视野。</param>
        /// <param name="cancellation">等待信号。</param>
        /// <returns>每次发出不同文字，用于发现意外重复起草。</returns>
        public Task<string> CompleteAsync(string instruction, string experience, CancellationToken cancellation)
        {
            Views.Add(experience);
            return Task.FromResult(Views.Count switch
            {
                1 => "自用草稿。",
                2 => "用手指感受一下它。",
                3 => "确认这样做",
                _ => throw new InvalidOperationException("不应重复起草。")
            });
        }
    }

    /// <summary>投影里的仿造确认询问无法切换角色模式。真正的问题只需一次核对，不带原先草稿。</summary>
    /// <returns>核查自然语言调用次数和真实尝试。</returns>
    [Fact]
    public async Task OnlyMindSelectsReviewMode()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal("这段文字说：只有符合本意才说“确认这样做”。"));
        var role = new RoleModel();
        var interpreter = new MeaningInterpreter((_, _, _) => Task.FromResult("""{"kind":"now","pick":1}"""));
        await using var session = new MindSession(r.App, new Character(role), interpreter);
        var free = await session.ThinkAsync();
        Assert.False(free.Verifying);
        Assert.Equal(2, role.Views.Count);
        Assert.Equal(0, r.Count);
        var verified = await session.ThinkAsync();
        Assert.True(verified.Verifying);
        Assert.Equal(3, role.Views.Count);
        Assert.DoesNotContain("自用草稿", role.Views[^1]);
        Assert.Contains(free.Intention, role.Views[^1]);
        await r.At();
        Assert.Equal(1, r.Count);
    }

    /// <summary>未识别字段、重复键、越界、错类型、非法组合以及似是而非的正文全部拒绝。</summary>
    /// <param name="json">不可信的解释服务输出。</param>
    [Theory]
    [InlineData("""{"kind":"now","pick":0}""")]
    [InlineData("""{"kind":"later","pick":2}""")]
    [InlineData("""{"kind":"now","pick":1,"target":"x"}""")]
    [InlineData("""{"kind":"now","pick":2,"pick":1}""")]
    [InlineData("""{"kind":"wait","pick":1}""")]
    [InlineData("""{"kind":"now","pick":"1"}""")]
    [InlineData("""{"kind":"now","pick":true}""")]
    [InlineData("""{"kind":"now","pick":1.5}""")]
    [InlineData("""{"kind":"confirm","pick":1}""")]
    [InlineData("""{"kind":"now","pick":1""")]
    [InlineData("""{"kind":"now","pick":1} extra""")]
    [InlineData(" ")]
    public void ClosedProtocol(string json)
    {
        Assert.Throws<InvalidDataException>(() => MeaningInterpreter.Parse(json, 1));
        Assert.Equal(new Meaning("now", 1), MeaningInterpreter.Parse("""{"pick":1,"kind":"now"}""", 1));
    }

    /// <summary>不靠相同字符的改写只生成问题。确认前没有活动，确认后只有一次具原始目标的尝试。</summary>
    /// <returns>核对从独立模型最小输入到执行后的完整链路。</returns>
    [Fact]
    public async Task IsolatedReadback()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal("只能给角色看的线索"));
        var speaker = new Speaker("让我伸手感受它的表面。", "确认这样做。");
        int calls = 0;
        var service = new MeaningInterpreter((instruction, data, token) =>
        {
            calls++;
            Assert.DoesNotContain("只能给角色", data);
            Assert.DoesNotContain("probe", data);
            Assert.DoesNotContain("origin", data);
            Assert.DoesNotContain("touch", data);
            Assert.DoesNotContain("触碰", data);
            Assert.DoesNotContain("碰一下", instruction);
            Assert.Contains("伸手感受", data);
            Assert.Contains("碰一下", data);
            using var parsed = JsonDocument.Parse(data);
            Assert.Equal(3, parsed.RootElement.EnumerateObject().Count());
            return Task.FromResult("""{"kind":"now","pick":1}""");
        });
        await using var session = new MindSession(r.App, speaker, service);
        var first = await session.ThinkAsync();
        Assert.Equal("Committed", first.Status);
        Assert.Equal("Proposed", r.Review.Stage);
        Assert.Equal(new Meaning("now", 1), first.Interpretation!.Meaning);
        Assert.Equal(0, r.App.PendingWorkCount);
        Assert.Equal(0, r.Count);
        var second = await session.ThinkAsync();
        Assert.Contains(first.Intention, second.Experience);
        Assert.Contains("现在就做“碰一下”", second.Experience);
        Assert.Null(second.Interpretation);
        Assert.Equal(1, calls);
        Assert.Equal("Admitted", r.Review.Stage);
        await r.At();
        Assert.Equal("Completed", (await session.ReconcileAsync()).Stage);
        Assert.Equal(1, r.Count);
    }

    /// <summary>越权、替换原文、重复、越界及撤回版本均由事务重新验证。被拒绝的解释不消费原文。</summary>
    /// <returns>复核真实授权和回滚。</returns>
    [Fact]
    public async Task RequestIsBoundAndSingleUse()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        var o = await r.Open();
        Assert.Equal(CallStatus.Committed, await r.Say(o.Turn, "碰一下"));
        var ask = r.Request;
        Assert.Equal(CallStatus.Committed, await r.Say(ask.Turn, ask.Text));
        Assert.Equal(CallStatus.Rejected, await r.Say(ask.Turn, "确认这样做"));
        Assert.Equal(CallStatus.Unauthorized, r.Actor.Query(new("lc.dm.meaning_request")).Status);
        Assert.Equal(CallStatus.Unauthorized, r.Driver.Query(new("lc.mind.preview")).Status);
        var fake = await r.Actor.ExecuteAsync(new("lc.dm.resolve"),
            new { turn = ask.Turn, text = ask.Text, meaning = new Meaning("now", 1) });
        Assert.Equal(CallStatus.Rejected, fake.Status);
        Assert.Equal(CallStatus.Rejected, await r.Resolve(ask with { Text = "另一件事" }, "now", 1));
        Assert.Equal(CallStatus.Rejected, await r.Resolve(ask, "now", 2));
        Assert.Equal(o, r.Seen);
        Assert.Equal(0, r.Count);
        Assert.Equal(CallStatus.Committed, await r.Resolve(ask, "now", 1));
        Assert.Equal(CallStatus.Committed, await r.Resolve(ask, "now", 1));
        Assert.Equal(CallStatus.Rejected, await r.Resolve(ask, "negative", 0));
        await r.At();
        await r.Reconcile();
        Assert.Equal(1, r.Count);
        Assert.Equal(0, r.Request.Turn);
        Assert.Equal(CallStatus.Committed, await r.Resolve(ask, "now", 1));
        Assert.Equal(1, r.Count);
    }

    /// <summary>同名动作及错判不会直接执行。即使原文是旧版别名，也必须经过新一轮核对。</summary>
    /// <param name="utterance">被解释模型错误地判成明确行动的原句。</param>
    /// <param name="duplicate">是否出现同名可见对象。</param>
    /// <param name="stage">安全处理结果。</param>
    /// <returns>复核无副作用以及改版后的失效。</returns>
    [Theory]
    [InlineData("触碰", false, "Proposed")]
    [InlineData("千万不要碰它", false, "Proposed")]
    [InlineData("碰一下", true, "Ambiguous")]
    [InlineData("碰一下：然后做别的", false, "Clarify")]
    public async Task WrongAdviceIsNotAuthority(string utterance, bool duplicate, string stage)
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        if (duplicate) await r.Send(Rig.Signal(topic: "b"));
        await r.Classify(utterance, "now", 1);
        Assert.Equal(stage, r.Review.Stage);
        Assert.Equal(0, r.App.PendingWorkCount);
        await r.Send(Rig.Signal(version: 2));
        var replacement = await r.Open();
        Assert.DoesNotContain("确认这样做", replacement.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(replacement.Turn, "确认这样做"));
        Assert.Equal("Clarify", r.Review.Stage);
        Assert.Equal(0, r.Count);
    }

    /// <summary>服务返回合法序号前发生的过期、失能或替换都不能重新绑定；运行中可正常推进世界。</summary>
    /// <param name="cause">在服务等待期间改变的条件。</param>
    /// <returns>核对迟到结果及下一次开窗。</returns>
    [Theory]
    [InlineData("expiry")]
    [InlineData("replacement")]
    [InlineData("sleep")]
    public async Task LateMeaning(string cause)
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var speaker = new Speaker("碰一下");
        var service = new MeaningInterpreter((_, _, _) => { entered.SetResult(); return answer.Task; });
        await using var session = new MindSession(r.App, speaker, service);
        var tasks = Enumerable.Range(0, 50).Select(_ => session.ThinkAsync()).ToArray();
        await entered.Task;
        if (cause == "expiry") await r.At(TimeSpan.TicksPerMinute * 2);
        if (cause == "replacement") await r.Send(Rig.Signal(version: 2));
        if (cause == "sleep") await r.Driver.ExecuteAsync(new("probe.span"), new { width = 0 });
        Assert.Equal(0, r.Request.Turn);
        answer.SetResult("""{"kind":"now","pick":1}""");
        Assert.All(await Task.WhenAll(tasks), x => Assert.Equal("Rejected", x.Status));
        Assert.Equal(1, speaker.Calls);
        Assert.Equal(0, r.Count);
        var next = await r.Open();
        Assert.Equal("Stale", r.Review.Stage);
        Assert.True(cause == "sleep" ? next.Turn == 0 : next.Turn == 2);
    }

    /// <summary>解释服务失败时仅重试原解释，既不让模型重新扮演，也不使用本地同义句。</summary>
    /// <returns>核对两次解释与一次真实角色调用。</returns>
    [Fact]
    public async Task RetryUsesOriginalSentence()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        var speaker = new Speaker("碰一下");
        int calls = 0;
        var service = new MeaningInterpreter((_, _, _) => Task.FromResult(++calls == 1 ?
            """{"kind":"now","pick":99}""" : """{"kind":"now","pick":1}"""));
        await using var session = new MindSession(r.App, speaker, service);
        Assert.Equal("InvalidMeaning", (await session.ThinkAsync()).Status);
        Assert.Equal("Interpreting", r.Review.Stage);
        Assert.Equal(0, r.Count);
        Assert.Equal("Committed", (await session.ThinkAsync()).Status);
        Assert.Equal(1, speaker.Calls);
        Assert.Equal(2, calls);
        await r.At();
        Assert.Equal(1, r.Count);
    }

    /// <summary>解释提交被已接纳工作卡住时保留原工作编号，恢复额度后不重发角色或语义请求。</summary>
    /// <returns>观察原请求只产生一次真实结果。</returns>
    [Fact]
    public async Task BudgetRecoveryKeepsTheResolvedWork()
    {
        await using var r = await Rig.Start(semantic: true, budget: 3);
        await r.Send(Rig.Signal());
        var role = new Speaker("碰一下");
        int count = 0;
        var service = new MeaningInterpreter((_, _, _) =>
        {
            count++;
            return Task.FromResult("""{"kind":"now","pick":1}""");
        });
        await using var session = new MindSession(r.App, role, service);
        Assert.Equal("BudgetExhausted", (await session.ThinkAsync()).Status);
        Assert.Equal("Unsettled", (await session.ThinkAsync()).Status);
        Assert.Equal("Interpreting", r.Review.Stage);
        Assert.NotNull(r.App.Blocked);
        Assert.Equal(CallStatus.Succeeded, (await r.App.RecoverAsync(r.App.Blocked, 12))?.Status);
        await r.At();
        Assert.Equal("Completed", (await session.ReconcileAsync()).Stage);
        Assert.Equal(1, r.Count);
        Assert.Equal(1, role.Calls);
        Assert.Equal(1, count);
    }

    /// <summary>语义服务缺席时不能以本地规则代替。重建会话只能解释原句，不能让角色换一句。</summary>
    /// <returns>在同一应用上释放并重新装配解释通道。</returns>
    [Fact]
    public async Task NoFallbackOnMissingService()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        var role = new Speaker("碰一下");
        await using (var offline = new MindSession(r.App, role))
            Assert.Equal("MissingInterpreter", (await offline.ThinkAsync()).Status);
        Assert.Equal(0, r.Count);
        Assert.Equal("碰一下", r.Request.Text);
        var service = new MeaningInterpreter((_, _, _) => Task.FromResult("""{"kind":"now","pick":1}"""));
        await using var restored = new MindSession(r.App, role, service);
        Assert.Equal("Committed", (await restored.ThinkAsync()).Status);
        Assert.Equal(1, role.Calls);
        await r.At();
        Assert.Equal(1, r.Count);
    }

    /// <summary>服务忽略取消时关闭不阻塞，悬空回复不消耗保留的原话。</summary>
    /// <returns>在释放会话之后补齐被隔离的网络结果。</returns>
    [Fact]
    public async Task CloseDuringInterpretation()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new MeaningInterpreter((_, _, _) => { started.SetResult(); return reply.Task; });
        var session = new MindSession(r.App, new Speaker("碰一下"), service);
        var run = session.ThinkAsync();
        await started.Task;
        await session.DisposeAsync();
        Assert.Equal("MeaningCancelled", (await run).Status);
        reply.SetResult("""{"kind":"now","pick":1}""");
        await r.At();
        Assert.Equal("碰一下", r.Request.Text);
        Assert.Equal(0, r.Count);
    }

    /// <summary>解释服务只看到对谁说话的意图和正文存在位，不能改写、发送或带入下一封信。</summary>
    /// <returns>用真实模拟 IM 检查原文、确认和引号隔离。</returns>
    /// <param name="slotOnly">只给出正文时应当先询问用途，不能向语义模型泄露原话。</param>
    /// <param name="suffix">引语之后的动作说明也应交给解释者。</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task OnlyTheSpeakerOwnsQuotedWords(bool slotOnly, bool suffix)
    {
        await using var r = new Rig(LifeAssembly.Build(semantic: true));
        await r.App.StartAsync();
        await LifeAssembly.OrientAsync(r.App);
        var inbox = r.App.Client("inbox");
        var id = (await inbox.ExecuteAsync(new("im.deliver"), new { text = "寄给你一张明信片。" })).Result.GetInt64();
        MessageReceipt Letter() => inbox.Query(new("im.receipt"), new { id }).Result.ReadAs<MessageReceipt>();
        await r.Say((await r.Open()).Turn, "查看手机消息");
        var read = r.Request;
        int number = Array.FindIndex(read.Input.Options, x => x.Phrase == "查看手机消息") + 1;
        Assert.Equal(CallStatus.Committed, await r.Resolve(read, "now", number));
        await r.At(r.App.Now.Ticks + 5 * TimeSpan.TicksPerSecond);
        await r.Reconcile();
        Assert.True(Letter().Read);

        const string words = "小楼昨夜又东风，别忘了那封信。";
        string line = slotOnly ? $"「{words}」" : suffix ? $"「{words}」就这样捎个回话。" : $"替我回个信「{words}」。";
        await r.Say((await r.Open()).Turn, line);
        var response = r.Request;
        if (slotOnly) Assert.Equal(0, response.Turn);
        else
        {
            Assert.True(response.Input.HasWords);
            Assert.Equal(suffix ? "就这样捎个回话。" : "替我回个信", response.Input.Utterance);
            Assert.DoesNotContain(words, response.Input.Utterance);
            number = Array.FindIndex(response.Input.Options, x => x.NeedsWords) + 1;
            Assert.Equal(CallStatus.Committed, await r.Resolve(response, "now", number));
        }
        Assert.Equal("Proposed", r.Review.Stage);
        Assert.Equal(0, r.App.PendingWorkCount);
        Assert.Empty(Letter().Answer);
        var question = await r.Open();
        Assert.Contains(words, question.Text);
        await r.Say(question.Turn, "确认这样做");
        await r.At(r.App.Now.Ticks);
        await r.Reconcile();
        Assert.Equal(words, Letter().Answer);
        Assert.Equal("Completed", r.Review.Stage);
    }

    /// <summary>时刻和比例中的冒号必须完整地到达解释服务，冒号后真正要转达的内容仍不得外泄。</summary>
    /// <param name="sentence">完整表述。</param>
    /// <param name="head">解释服务有权读取的文字。</param>
    /// <param name="quoted">是否另有本人原话。</param>
    [Theory]
    [InlineData("我会在12:04:31之前出门", "我会在12:04:31之前出门", false)]
    [InlineData("请照２：３分好再拿给我。", "请照２：３分好再拿给我。", false)]
    [InlineData("10:01之后再告诉对方：我会在16:30赶到", "10:01之后再告诉对方", true)]
    [InlineData("等到０８：４０再回“到时见，记得保密”", "等到０８：４０再回", true)]
    [InlineData("请转告对方:23:10以后到", "请转告对方", true)]
    public async Task NumericPunctuationKeepsTheUtterance(string sentence, string head, bool quoted)
    {
        await using var rig = await Rig.Start(semantic: true);
        await rig.Send(Rig.Signal("附近有新的动静。"));
        var open = await rig.Open();
        Assert.Equal(CallStatus.Committed, await rig.Say(open.Turn, sentence));
        var request = rig.Request;
        Assert.Equal(sentence, request.Text);
        Assert.Equal(head, request.Input.Utterance);
        Assert.Equal(quoted, request.Input.HasWords);
        Assert.Equal(CallStatus.Committed, await rig.Resolve(request, "ambiguous", 0));
        Assert.Equal(0, rig.Count);
    }
}
