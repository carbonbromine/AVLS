// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：核对本人便签与原窗口的原子性、计划的真实进度、失效条件和短期记忆的时间上限。
// ============================================================================

using Avls.Framework;
using Avls.Life.Agent;
using Avls.Life.Conductor;
using Avls.Life.Mind;

namespace Avls.Life.Mind.Tests;

/// <summary>计划只是可修改的个人愿望，不能与世界执行结果混淆。</summary>
public sealed class WorkingMemoryTests
{
    private const long Hour = TimeSpan.TicksPerHour;
    private static MindDesk Desk(Rig r) => r.Driver.Query(new("lc.mind.desk")).Result.ReadAs<MindDesk>();
    private static async Task<CallStatus> Stage(Rig r, long turn, string text, ThoughtNote note) =>
        (await r.Driver.ExecuteAsync(new("lc.mind.stage_note"), new { turn, text, note })).Status;

    private static async Task Annotate(Rig r, ThoughtNote note)
    {
        var o = await r.Open();
        Assert.Equal(CallStatus.Committed, await Stage(r, o.Turn, "等一等", note));
        await r.Classify("等一等", "wait", 0);
    }

    private static async Task Perform(Rig r, string phrase = "碰一下")
    {
        await r.Classify(phrase, "now", 1);
        Assert.Equal("Admitted", r.Review.Stage);
        await r.At(r.App.Now.Ticks);
        await r.Reconcile();
        await r.Open();
    }

    /// <summary>只在窗口真正消费时接纳便签。错文、错轮、越权、改变暂存或越界分类不会提前写入。</summary>
    /// <returns>在解释失败和原根回滚以后，原句可在相同窗口正常重试。</returns>
    [Fact]
    public async Task AtomicUntilAccepted()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        var view = await r.Open();
        Assert.Equal(CallStatus.Unauthorized, r.Actor.Query(new("lc.mind.desk")).Status);
        var note = new ThoughtNote("这是暂存的提醒", "start", "把手头的事情做完", ["碰一下", "碰一下"]);
        Assert.Equal(CallStatus.Rejected, await Stage(r, view.Turn + 1, "碰一下", note));
        Assert.Equal(CallStatus.Rejected, await Stage(r, view.Turn, "碰一下", note with { Steps = ["不在眼前"] }));
        Assert.Equal(CallStatus.Committed, await Stage(r, view.Turn, "碰一下", note));
        Assert.Equal(CallStatus.Committed, await Stage(r, view.Turn, "碰一下", note));
        Assert.Equal(CallStatus.Rejected, await Stage(r, view.Turn, "碰一下", note with { Memo = "替换便签" }));
        Assert.Equal(CallStatus.Rejected, (await r.Actor.ExecuteAsync(new("lc.mind.stage_note"),
            new { turn = view.Turn, text = "碰一下", note })).Status);
        Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, "碰一下"));
        Assert.Equal(CallStatus.Rejected, await r.Resolve(r.Request, "now", 9));
        Assert.Equal(view, r.Seen);
        Assert.Equal("empty", Desk(r).Mode);
        Assert.Empty(Desk(r).Memos);
        Assert.Equal("碰一下", Desk(r).Prepared);
        Assert.Equal(CallStatus.Committed, await r.Resolve(r.Request, "now", 1));
        Assert.Equal(0, Desk(r).Turn);
        Assert.Equal(0, r.Count);
        await r.At();
        await r.Reconcile();
        await r.Open();
        Assert.Equal("active", Desk(r).Mode);
        Assert.Contains("已有1步", Desk(r).Plan);
        Assert.Contains("这是暂存的提醒", Desk(r).Memos);
        Assert.Contains("我做完了", Desk(r).Recent);
        Assert.DoesNotContain("暂存的提醒", r.Seen.Text);
        await r.Reconcile();
        Assert.Contains("已有1步", Desk(r).Plan);
        await Perform(r);
        Assert.Equal("finished", Desk(r).Mode);
        Assert.Contains("已有2步", Desk(r).Plan);
        Assert.Equal(2, r.Count);
    }

    /// <summary>旧窗口失效或原话不一致时便签丢弃，不能污染下一次思考。</summary>
    /// <param name="stale">在表态以前换版或改口。</param>
    /// <returns>没有任何计划进入观察。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoteNeedsTheSameSentence(bool stale)
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        var o = await r.Open();
        Assert.Equal(CallStatus.Committed, await Stage(r, o.Turn, "碰一下", new("不该保存", "start", "计划", ["碰一下"])));
        if (stale)
        {
            await r.Send(Rig.Signal(version: 2));
            Assert.Equal(CallStatus.Rejected, await r.Say(o.Turn, "碰一下"));
        }
        await r.Classify("停一下", "wait", 0);
        await r.At(5 * TimeSpan.TicksPerMinute);
        await r.Open();
        Assert.Equal("empty", Desk(r).Mode);
        Assert.Empty(Desk(r).Memos);
        Assert.Null(Desk(r).Prepared);
        Assert.Equal(0, r.Count);
    }

    /// <summary>暂停、修改与放弃必须由本人明确提出，累计进度只承认当前首项和正确的来源。</summary>
    /// <returns>同名不同主题不计入，明确恢复、换版和再试按真实成功累加。</returns>
    [Fact]
    public async Task AgendaProgressBelongsToMatchingOutcomes()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal(life: 7 * Hour));
        await Annotate(r, new("先规划", "start", "慢慢做完", ["碰一下", "碰一下"]));
        await r.Send(new("a", 2, "", 0, 0, []));
        await r.Send(Rig.Signal(topic: "b"));
        await Perform(r);
        Assert.Contains("已有0步", Desk(r).Plan);
        await Annotate(r, new("", "pause", "", []));
        await r.Send(new("b", 2, "", 0, 0, []));
        await r.Send(Rig.Signal(version: 3));
        await Perform(r);
        Assert.Equal("paused", Desk(r).Mode);
        Assert.Contains("已有0步", Desk(r).Plan);
        await Annotate(r, new("", "resume", "", []));
        await r.Send(Rig.Signal(version: 4));
        await Perform(r);
        Assert.Contains("已有1步", Desk(r).Plan);
        await Annotate(r, new("", "revise", "", ["碰一下", "碰一下"]));
        await r.Send(Rig.Signal(version: 5));
        await Perform(r);
        Assert.Contains("已有2步", Desk(r).Plan);
        Assert.Equal("active", Desk(r).Mode);
        await Annotate(r, new("", "drop", "", []));
        await r.Send(Rig.Signal(version: 6));
        await r.Open();
        Assert.Equal("empty", Desk(r).Mode);
        Assert.Equal(4, r.Count);
    }

    /// <summary>更换目标而保留完全相同的短语、来源、主题和动作，也不能冒领旧目标的进度。</summary>
    /// <returns>新目标有真实业务结果，旧目标仍待处理。</returns>
    [Fact]
    public async Task ProgressRequiresSameTarget()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal() with { Options = [new("use", "before", "碰一下")] });
        await Annotate(r, new("", "start", "原来那一个", ["碰一下"]));
        await r.Send(Rig.Signal(version: 2));
        await Perform(r);
        Assert.Equal(1, r.Count);
        Assert.Contains("我做完了", Desk(r).Recent);
        Assert.Contains("已有0步", Desk(r).Plan);
        Assert.Equal("active", Desk(r).Mode);
    }

    /// <summary>业务拒绝和模型自称成功均不能使任务得到完成证明。</summary>
    /// <returns>真实失败记录与个人提醒分段保留。</returns>
    [Fact]
    public async Task FailedAttemptKeepsTask()
    {
        await using var r = await Rig.Start(result: "No", semantic: true);
        await r.Send(Rig.Signal());
        var o = await r.Open();
        await Stage(r, o.Turn, "碰一下", new("我宣称全部完成", "start", "尝试", ["碰一下"]));
        await Perform(r);
        Assert.Equal("active", Desk(r).Mode);
        Assert.Contains("已有0步", Desk(r).Plan);
        Assert.Contains("上次没做成", Desk(r).Plan);
        Assert.Contains("我没能完成", Desk(r).Recent);
        Assert.DoesNotContain("宣称", Desk(r).Recent);
        Assert.Contains("我宣称全部完成", Desk(r).Memos);
    }

    /// <summary>每十二轮更换一次会话，连续九十六次以满额资料思考。末轮通过工具实际取阅较早五记。</summary>
    /// <returns>六个步骤、十六个选项和八条长记录同时存在时，仍能定稿且不会把等待转化成行动。</returns>
    [Fact]
    public async Task BoundedContextAcrossNinetySixTurns()
    {
        await using var r = await Rig.Start(semantic: true);
        var service = new ServiceClock();
        string goal = new('愿', 80);
        static string Memo(int n) => $"第{n}轮".PadRight(80, '记');
        static string Answer(int n) => $"这次决定等待第{n}轮".PadRight(200, '啊');
        for (int start = 0; start < 96; start += 12)
        {
            var replies = new List<AgentReply>();
            for (int n = start + 1; n <= start + 12; n++)
            {
                if (n == 96) replies.Add(ModelQueue.Tool("read_earlier", "{}", "look"));
                replies.Add(n == 1 ? ModelQueue.Note(Memo(n), "start", goal, 16, 10, 5, 2, 8, 4) : ModelQueue.Note(Memo(n)));
                replies.Add(ModelQueue.Plain(Answer(n)));
            }
            var actor = new ModelQueue([.. replies]);
            var dm = new ModelQueue([.. Enumerable.Repeat(ModelQueue.Check("""{"kind":"wait","pick":0}"""), 12)]);
            await using var session = new MindSession(r.App, new PlanningCharacter(actor), new InterpretingAgent(dm),
                serviceClock: service);
            for (int n = start + 1; n <= start + 12; n++)
            {
                // 每次离线调用间隔三个服务秒。模拟仍按原用例每轮走一分钟，换会话不重置额度。
                service.Elapsed += TimeSpan.FromSeconds(3);
                foreach (string topic in new[] { "a", "b", "c", "d" })
                {
                    var input = Rig.Signal($"{topic}{n}".PadRight(160, '景'), topic, n);
                    Assert.True(await r.Send(input with
                    {
                        Options = [.. Enumerable.Range(1, 4).Select(i =>
                            new Possibility("use", $"{topic}{i}".PadRight(48, 't'), $"{topic}{i}".PadRight(40, '事')))]
                    }));
                }
                var cycle = await session.ThinkAsync();
                Assert.Equal("Committed", cycle.Status);
                Assert.Equal(16, cycle.Interpretation!.Input.Options.Length);
                Assert.Equal("Wait", r.Review.Stage);
                await r.At(n * TimeSpan.TicksPerMinute);
            }
            Assert.Equal(12, dm.Seen.Count);
            Assert.All(dm.Seen, p =>
            {
                Assert.DoesNotContain(goal, p.Content);
                Assert.Null(p.Prior);
                Assert.False(p.Thinking);
            });
            int turn = start;
            foreach (var prompt in actor.Seen)
            {
                if (prompt.History.Length == 0) turn++;
                Assert.InRange(prompt.Content.Length, 1, 6500);
                var prefix = Assert.IsType<PromptPrefix>(prompt.Prior);
                Assert.Equal(turn - 1, prefix.Count + prefix.Dropped);
                Assert.InRange(prefix.Bytes, 0, 49_152);
                Assert.InRange(prefix.Count, 0, 16);
                // 前九十五轮都恰有一个工具、一个真实返回和一个最终正文。不能嵌套保存旧前缀。
                var messages = DeepSeekModel.BuildPayload(prompt).GetProperty("messages");
                Assert.Equal(2 + 4 * prefix.Count + 2 * prompt.History.Length, messages.GetArrayLength());
            }
            if (start != 84) continue;
            var last = actor.Seen[^1];
            Assert.True(last.Prior!.Dropped > 80);
            Assert.Contains(goal, last.Content);
            Assert.Contains(Memo(95), last.Content);
            Assert.DoesNotContain(Memo(92), last.Content);
            var earlier = Assert.Single(last.History[0].Answers);
            Assert.Contains(Memo(92), earlier);
            Assert.Contains(Memo(88), earlier);
            Assert.DoesNotContain(Memo(87), earlier);
            Assert.InRange(earlier.Length, 1, 2400);
        }
        Assert.Equal(0, r.Count);
    }

    /// <summary>工作记忆只保留八次决定，最近三次与更早五次分开，到端点即清空。计划独立保留十四日。</summary>
    /// <returns>跨窗口与跨日的保持期互相独立。</returns>
    [Fact]
    public async Task LimitedByTimeAndCount()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal(life: 7 * Hour));
        await Annotate(r, new("第一件", "start", "分日尝试", ["碰一下"]));
        for (int i = 2; i <= 10; i++)
        {
            await r.Send(Rig.Signal(version: i, life: 7 * Hour));
            await Annotate(r, new($"第{i}次", "keep", "", []));
        }
        await r.Send(Rig.Signal(version: 11, life: 7 * Hour));
        await r.Open();
        Assert.Equal("第8次\n第9次\n第10次", Desk(r).Memos);
        Assert.Equal(5, Desk(r).Earlier.Split('\n').Length);
        Assert.DoesNotContain("第2次", Desk(r).Earlier);
        Assert.Contains("第3次", Desk(r).Earlier);
        await r.At(6 * Hour - 1);
        await r.Open();
        Assert.NotEmpty(Desk(r).Memos);
        await r.At(6 * Hour);
        Assert.Equal(0, Desk(r).Turn);
        await r.Open();
        Assert.Empty(Desk(r).Earlier);
        Assert.Empty(Desk(r).Memos);
        Assert.Empty(Desk(r).Recent);
        Assert.Equal("active", Desk(r).Mode);
        await r.At(14 * 24 * Hour - 1);
        await r.Send(Rig.Signal(version: 12));
        await r.Open();
        Assert.Equal("active", Desk(r).Mode);
        await r.At(14 * 24 * Hour);
        await r.Open();
        Assert.Equal("empty", Desk(r).Mode);
    }
}
