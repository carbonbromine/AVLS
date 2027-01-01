// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：保持真实决策历史不变，换入独立实测的回想主题，核对无关往事过滤和权限隔离。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.MindLab;

namespace Avls.Life.Mind.Tests;

/// <summary>主动回想可以选择当前已知的一件事，不能创建新的行动或虚构经历。</summary>
public sealed class RecallTests
{
    // 测试材料来自受检模拟档案。只读取语言输入与模型分类，绝不将后续账户、库存或记忆注入插件。
    private static JsonDocument Read(string name) => JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "evidence", name)));

    private static async Task<CallStatus> Interpret(Rig r, Interpretation decision)
    {
        var request = r.Request;
        Assert.Equal(JsonSerializer.Serialize(decision.Input), JsonSerializer.Serialize(request.Input));
        var reply = await r.Driver.ExecuteAsync(new("lc.dm.resolve"),
            new { turn = request.Turn, text = request.Text, meaning = decision.Meaning });
        return reply.Status;
    }

    /// <summary>重建实测第六组同一历史，第十九轮只替换语义解释，检查下一轮可以唤回的真实材料。</summary>
    /// <returns>反事实对照止于观察窗口，不代替角色决定第二十轮。</returns>
    [Fact]
    public async Task RecordedRecallUsesTheSameHistory()
    {
        using var history = Read("semantic-life-06.json");
        using var review = Read("semantic-recall.json");
        var frames = history.RootElement.GetProperty("Frames");
        var experiment = review.RootElement.GetProperty("Results").EnumerateArray().Single(row =>
            row.GetProperty("Example").GetProperty("Id").GetString() == "recall-live-19");
        var alternative = new Interpretation(experiment.GetProperty("Example").GetProperty("Input").Deserialize<MeaningInput>()!,
            experiment.GetProperty("Actual").Deserialize<Meaning>()!);
        Assert.Equal(2, alternative.Meaning.Cue);
        await using var r = new Rig(LifeAssembly.Build(semantic: true));
        await r.App.StartAsync();
        await LifeAssembly.OrientAsync(r.App);
        await r.App.Client("inbox").ExecuteAsync(new("im.deliver"), new { text = "下午一起去散步吗？方便时告诉我就好。" });

        for (int i = 0; i < 19; i++)
        {
            // 每轮按原始逻辑时刻和状态重新核对。跨六日的缺席时间在前面一项结算之后推进。
            var frame = frames[i];
            var logged = frame.GetProperty("Cycle").Deserialize<Cycle>()!;
            await r.At(frame.GetProperty("At").GetInt64());
            var seen = await r.Open();
            Assert.Equal(logged.Turn, seen.Turn);
            Assert.Equal(logged.Experience, seen.Text);
            Assert.Equal(logged.Verifying, seen.Verifying);
            Assert.Equal(CallStatus.Committed, await r.Say(seen.Turn, logged.Intention));
            if (logged.Interpretation is { } interpretation)
                Assert.Equal(CallStatus.Committed, await Interpret(r, i == 18 ? alternative : interpretation));
            Assert.Equal(frame.GetProperty("Submitted").Deserialize<Review>(), r.Review);
            await r.At(r.App.Now.Ticks);
            await r.Reconcile();
            Assert.Equal(frame.GetProperty("Started").Deserialize<Review>(), r.Review);
            long end = frames[i + 1].GetProperty("At").GetInt64() -
                frames[i + 1].GetProperty("GapHours").GetInt64() * TimeSpan.TicksPerHour;
            await r.At(end);
            await r.Reconcile();
            Assert.Equal(frame.GetProperty("Settled").Deserialize<Review>(), r.Review);
        }

        string original = frames[19].GetProperty("Cycle").GetProperty("Experience").GetString()!;
        Assert.Contains("嗓子干得很难受", original);
        Assert.Contains("我做完了“回复这条消息”", original);
        var after = await r.Open();
        Assert.Contains("我做完了“做一份文字校对”", after.Text);
        Assert.DoesNotContain("嗓子干得很难受", after.Text);
        Assert.DoesNotContain("我做完了“回复这条消息”", after.Text);
        Assert.DoesNotContain("我做完了“练习校对”", after.Text);
        Assert.Equal("Recall", r.Review.Stage);
        Assert.Equal(0, r.Review.OperationKey);
        Assert.Equal(1200, r.Driver.Query(new("commerce.audit")).Result.ReadAs<Accounts>().Balance);
    }

    /// <summary>有指向的主动回忆没有匹配材料时只承认想不起来。撤回机会后仍可回顾曾见的文字。</summary>
    /// <param name="withdraw">在回想前撤回目标做法及其当前观察。</param>
    /// <returns>没有可用目标时不能从历史创建执行权限。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecallCannotMakeAnAction(bool withdraw)
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal("很强的无关声响", "c", score: 95, actionable: false));
        await r.Classify("先等等", "wait", 0);
        await r.Send(new("c", 2, "", 0, 0, []));
        await r.Send(Rig.Signal("桌上曾放着一张纸"));
        await r.Say((await r.Open()).Turn, "想想那张纸的情况");
        Assert.Equal(CallStatus.Committed, await Interpret(r, new(r.Request.Input, new("recall", 0, Cue: 1))));
        if (withdraw) await r.Send(new("a", 2, "", 0, 0, []));
        var view = await r.Open();
        Assert.DoesNotContain("无关声响", view.Text);
        Assert.Contains("桌上曾放着一张纸", view.Text);
        Assert.Equal(!withdraw, view.Text.Contains("想不起", StringComparison.Ordinal));
        Assert.Equal(!withdraw, view.Text.Contains("此刻我想得到的做法有", StringComparison.Ordinal));
        Assert.Equal(0, r.Count);
        Assert.Equal(0, r.App.PendingWorkCount);
    }

    /// <summary>非法主题序号和借回想附加的行动字段被结构化通道拒绝。</summary>
    /// <param name="advice">伪造的二次响应。</param>
    /// <returns>只对完全相同的有限输入请求一次额外判断。</returns>
    [Theory]
    [InlineData("""{"cue":2}""")]
    [InlineData("""{"cue":-1}""")]
    [InlineData("""{"cue":1,"pick":1}""")]
    [InlineData("""{"cue":0,"cue":1}""")]
    [InlineData("""{"cue":"1"}""")]
    public async Task InvalidRecallIsNotASelection(string advice)
    {
        var data = new List<string>();
        var model = new MeaningInterpreter((_, input, _) =>
        {
            data.Add(input);
            return Task.FromResult(data.Count == 1 ? """{"kind":"recall","pick":0}""" : advice);
        });
        var input = new MeaningInput("回想一下", false, [new("整理", false)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => model.InterpretAsync(input, default));
        Assert.Equal(2, data.Count);
        Assert.Equal(data[0], data[1]);
        Assert.False(new Meaning("now", 1, Cue: 1).Fits(1));
        Assert.False(new Meaning("recall", 1, Cue: 1).Fits(1));
    }
}
