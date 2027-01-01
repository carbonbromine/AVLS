// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：验证复合原话按序核对只产生一次授权，后续打算依赖真实结果且永远需要重新选择。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Agent;
using Avls.Life.Commerce;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.World;
using Avls.MindLab;

namespace Avls.Life.Mind.Tests;

/// <summary>两件事的语义顺序、确认、真实尝试和未来打算分别具有独立的生效条件。</summary>
public sealed class SequenceTests
{
    /// <summary>以线上原句、选项及真实模型顺序做反事实验证。确认和第二次明确选择来自测试驱动。</summary>
    /// <param name="id">评估记录中对应第一阶段联测原话的编号。</param>
    /// <param name="travelFirst">第一步是否出行，决定需要先推进哪种业务的有效区间。</param>
    /// <returns>验证首步真实结算后没有自动学习或移动，另作决定才获独立尝试键。</returns>
    [Theory]
    [InlineData("pair-live-08", true)]
    [InlineData("pair-live-12", false)]
    public async Task RecordedOrderNeedsASecondDecision(string id, bool travelFirst)
    {
        var file = Path.Combine(AppContext.BaseDirectory, "evidence", "semantic-order.json");
        using var archive = JsonDocument.Parse(await File.ReadAllTextAsync(file));
        var row = archive.RootElement.GetProperty("Results").EnumerateArray().Single(x =>
            x.GetProperty("Example").GetProperty("Id").GetString() == id);
        var input = row.GetProperty("Example").GetProperty("Input").Deserialize<MeaningInput>()!;
        var meaning = row.GetProperty("Actual").Deserialize<Meaning>()!;
        var pair = Assert.IsType<OrderedPair>(meaning.Sequence);
        await using var r = new Rig(LifeAssembly.Build(semantic: true));
        await r.App.StartAsync();
        await LifeAssembly.OrientAsync(r.App);
        WorldView World() => r.Driver.Query(new("world.inspect")).Result.ReadAs<WorldView>();
        int Level() => r.Driver.Query(new("commerce.audit")).Result.ReadAs<Accounts>().Skills.Single().Level;
        async Task Finish(int minutes)
        {
            await r.At(r.App.Now.Ticks);
            await r.Reconcile();
            if (minutes > 0)
            {
                Assert.True(r.Review.Stage is "Running" or "Accepted");
                await r.At(r.App.Now.Ticks + minutes * TimeSpan.TicksPerMinute);
                await r.Reconcile();
            }
            Assert.Equal("Completed", r.Review.Stage);
        }

        // 只有真实装配重建的候选与记录逐项相同才能复用序号。记录本身不能添加任何活动或执行目标。
        await r.Say((await r.Open()).Turn, input.Utterance);
        var request = r.Request;
        Assert.Equal(JsonSerializer.Serialize(input), JsonSerializer.Serialize(request.Input));
        var answer = await r.Driver.ExecuteAsync(new("lc.dm.resolve"), new { turn = request.Turn, text = request.Text, meaning });
        Assert.Equal(CallStatus.Committed, answer.Status);
        Assert.Equal("Proposed", r.Review.Stage);
        Assert.Equal(0, r.App.PendingWorkCount);
        var review = await r.Open();
        Assert.True(review.Verifying);
        Assert.Equal(CallStatus.Committed, await r.Say(review.Turn, "确认这样做"));
        await Finish(travelFirst ? 8 : 0);
        long firstKey = r.Review.OperationKey;
        Assert.True(firstKey > 0);
        Assert.Equal(travelFirst ? "studio" : "home", World().Here);
        Assert.Equal(travelFirst ? 2 : 1, World().Sites[0].Water);
        Assert.Equal(0, Level());

        // 第二项不会继承认可、目标或序号。抵达后重新观察，按新窗口中真正展示的顺序表达新的决定。
        var next = await r.Open();
        string later = input.Options[pair.Then - 1].Phrase;
        Assert.Contains("我还惦记着", next.Text);
        Assert.Contains(later, next.Text);
        Assert.False(next.Verifying);
        Assert.Equal(CallStatus.Committed, await r.Say(next.Turn, later));
        var second = r.Request;
        int selection = Array.FindIndex(second.Input.Options, x => x.Phrase == later) + 1;
        Assert.Equal(CallStatus.Committed, await r.Resolve(second, "now", selection));
        await Finish(travelFirst ? 3 : 8);
        Assert.True(r.Review.OperationKey > firstKey);
        Assert.Equal("studio", World().Here);
        Assert.Equal(travelFirst ? 1 : 0, Level());
        Assert.DoesNotContain("我还惦记着", (await r.Open()).Text);
    }

    private sealed class TwoThings : ICharacter
    {
        /// <summary>从模拟角色一侧提出一条包含两个做法的意图。</summary>
        /// <param name="experience">来自实际可见候选的叙述。</param>
        /// <param name="cancellation">驱动者预算。</param>
        /// <returns>本次原话。</returns>
        public Task<string> DecideAsync(string experience, CancellationToken cancellation) =>
            Task.FromResult("我先把圆盘翻转，接着敲响铃铛。");
    }

    private static async Task Arrange(Rig r)
    {
        // 同一真实动作的不同来源主题。目标的完整对应关系不能只靠文本或最新回执。
        await r.Send(Rig.Signal("眼前有铃铛", "b") with { Options = [new("use", "origin", "摇铃")] });
        await r.Send(Rig.Signal("眼前有圆盘", "a") with { Options = [new("use", "origin", "翻面")] });
        var texts = new List<string>();
        var interpreter = new MeaningInterpreter((_, input, _) =>
        {
            texts.Add(input);
            return Task.FromResult(texts.Count == 1 ? """{"kind":"multiple","pick":0}""" :
                """{"first":1,"then":2}""");
        });
        await using var session = new MindSession(r.App, new TwoThings(), interpreter);
        var cycle = await session.ThinkAsync();
        Assert.Equal("Committed", cycle.Status);
        Assert.Equal(new OrderedPair(1, 2), cycle.Interpretation!.Meaning.Sequence);
        Assert.Equal(2, texts.Count);
        Assert.Equal(texts[0], texts[1]);
        Assert.Equal("Proposed", r.Review.Stage);
        Assert.Equal(0, r.App.PendingWorkCount);
        Assert.Equal(0, r.Count);
    }

    /// <summary>两份模型建议和一次确认永远只产生一步。首步成功才允许提醒第二件事，失败或未知不再向后走。</summary>
    /// <param name="code">真实测试业务方的结果。</param>
    /// <param name="stage">原键的真实终态或待核对状态。</param>
    /// <returns>验证提醒、首步提交数以及后续决定。</returns>
    [Theory]
    [InlineData("OK", "Completed")]
    [InlineData("No", "Declined")]
    [InlineData("Unknown", "Unconfirmed")]
    public async Task FirstOutcomeGatesTheReminder(string code, string stage)
    {
        await using var r = await Rig.Start(result: code, semantic: true);
        await Arrange(r);
        var ask = await r.Open();
        Assert.Contains("做完后只提醒我重新考虑“摇铃”", ask.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(ask.Turn, "确认这样做"));
        Assert.Equal("Admitted", r.Review.Stage);
        await r.At();
        await r.Reconcile();
        Assert.Equal(stage, r.Review.Stage);
        Assert.Equal(1, r.Count);
        var next = await r.Open();
        Assert.Equal(code == "OK", next.Text.Contains("我还惦记着", StringComparison.Ordinal));
        Assert.Equal(0, r.App.PendingWorkCount);
        if (code != "OK") return;

        // 即使再次说确认也没有第二项授权。角色须另作一次有新依据的决定。
        Assert.False(next.Verifying);
        Assert.Equal(CallStatus.Committed, await r.Say(next.Turn, "确认这样做"));
        Assert.Equal("Clarify", r.Review.Stage);
        await r.At();
        Assert.Equal(1, r.Count);
        await r.Classify("摇铃", "now", 2);
        await r.At();
        await r.Reconcile();
        Assert.Equal(2, r.Count);
    }

    /// <summary>候选中的第二件事在确认前或后撤回，不能继承之前的选择权限。</summary>
    /// <param name="before">在明确确认前撤回。</param>
    /// <returns>确认前整对失效。确认后仅留下带不确定性标记的个人打算。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithdrawalOfLaterStep(bool before)
    {
        await using var r = await Rig.Start(semantic: true);
        await Arrange(r);
        if (before) await r.Send(new("b", 2, "", 0, 0, []));
        var ask = await r.Open();
        Assert.Equal(!before, ask.Verifying);
        await r.Say(ask.Turn, "确认这样做");
        if (!before) await r.Send(new("b", 2, "", 0, 0, []));
        await r.At();
        await r.Reconcile();
        Assert.Equal(before ? 0 : 1, r.Count);
        var current = await r.Open();
        if (!before) Assert.Contains("现在能不能做还不清楚", current.Text);
        Assert.DoesNotContain("摇铃", current.Text.Split("此刻我想得到的做法有：")[^1]);
        Assert.Equal(0, r.App.PendingWorkCount);
    }

    /// <summary>不需判断先后时只调用一次；顺序回复中的同项、部分或额外字段不会获准。</summary>
    /// <param name="second">格式或范围不合法的顺序回答。</param>
    /// <returns>核对两次传输的固定上限。</returns>
    [Theory]
    [InlineData("""{"first":1,"then":1}""")]
    [InlineData("""{"first":1,"then":0}""")]
    [InlineData("""{"first":1,"then":3}""")]
    [InlineData("""{"first":1,"then":2,"run":true}""")]
    [InlineData("""{"first":1,"then":2,"then":1}""")]
    public async Task InvalidOrderFailsClosed(string second)
    {
        int calls = 0;
        var service = new MeaningInterpreter((_, _, _) =>
            Task.FromResult(++calls == 1 ? """{"kind":"multiple","pick":0}""" : second));
        var input = new MeaningInput("我有两个决定", false, [new("甲", false), new("乙", false)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.InterpretAsync(input, default));
        Assert.Equal(2, calls);
        calls = 0;
        var quoted = await service.InterpretAsync(input with { HasWords = true }, default);
        Assert.Null(quoted.Sequence);
        Assert.Equal(1, calls);
    }

    /// <summary>不明确的顺序保持澄清，撤回整项决定则不留下未来打算。</summary>
    /// <returns>核对本人的拒绝不受建议影响。</returns>
    [Fact]
    public async Task DecliningBothLeavesNoProspect()
    {
        await using var r = await Rig.Start(semantic: true);
        await Arrange(r);
        await r.Classify("先不做这些了", "negative", 0);
        Assert.Equal("Negative", r.Review.Stage);
        await r.Classify("我等等", "wait", 0);
        await r.At(2 * TimeSpan.TicksPerDay);
        Assert.Equal(0, (await r.Open()).Turn);
        Assert.Equal(0, r.Count);
    }

    /// <summary>首轮独立评估需要固定的单调用成本。关闭顺序解释后，复合句不产生任何额外候选。</summary>
    /// <returns>确认输入仍有两项选择，服务物理调用只有一次。</returns>
    [Fact]
    public async Task ClassificationCanBeMeasuredAlone()
    {
        int calls = 0;
        var service = new MeaningInterpreter((_, _, _) =>
        {
            calls++;
            return Task.FromResult("""{"kind":"multiple","pick":0}""");
        }, refine: false);
        var result = await service.InterpretAsync(new("做完这件再做那件", false,
            [new("敲一下", false), new("翻过来", false)]), default);
        Assert.Equal(new Meaning("multiple", 0), result);
        Assert.Equal(1, calls);
    }
}
