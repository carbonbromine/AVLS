// ============================================================================
// 模块分层：Tests - Avls.Life.Mind.Tests
// 文件职责：在同一世界核对私人消息、读取时刻与重建会话后的独立提示历史。
// ============================================================================

using Avls.Framework;
using Avls.Life.Agent;
using Avls.Life.Conductor;
using Avls.Life.Messenger;
using static Avls.Life.Mind.Tests.CommunityRig;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.ModelQueue;

namespace Avls.Life.Mind.Tests;

/// <summary>组内保留已读内容与历史选择，同处另一组、重连或同号记录都不允许串入。</summary>
public sealed class CommunityPrivacyTests
{
    /// <summary>两人同时读到各自的第一条消息。正文、查看动作和回应彼此独立。</summary>
    /// <param name="reverse">反向安装个人与公共插件。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameLetterNumberStaysPrivate(bool reverse)
    {
        await using var app = await OpenWorld(Seed(), reverse);
        var one = app.Client("a.inbox");
        var two = app.Client("b.inbox");
        const string left = "木桥旁边有个红色纸盒。";
        const string right = "风筝收在了第二个抽屉里。";
        var id = (await one.ExecuteAsync(new("im.deliver"), new { text = left })).Result.GetInt64();
        Assert.Equal(id, (await two.ExecuteAsync(new("im.deliver"), new { text = right })).Result.GetInt64());
        MessageReceipt Receipt(CapabilityClient recipient) =>
            recipient.Query(new("im.receipt"), new { id }).Result.ReadAs<MessageReceipt>();
        Assert.Equal(CallStatus.Unauthorized, one.Query(new("b.im.receipt"), new { id }).Status);
        Assert.Equal(CallStatus.Rejected, (await two.ExecuteAsync(new("a.im.edit"),
            new { id, text = "更换别人的信" })).Status);

        var a = new Rig(app, "a.");
        var b = new Rig(app, "b.");
        Assert.DoesNotContain(left, (await a.Open()).Text);
        Assert.DoesNotContain(right, (await b.Open()).Text);
        await Compete(app, "查看手机消息", "b", "a");
        await Pass(app, 5 * Second - 1);
        Assert.False(Receipt(one).Read);
        Assert.False(Receipt(two).Read);
        await Pass(app, 1);

        var av = await a.Open();
        var bv = await b.Open();
        Assert.Contains(left, av.Text);
        Assert.DoesNotContain(right, av.Text);
        Assert.Contains(right, bv.Text);
        Assert.DoesNotContain(left, bv.Text);
        Assert.Equal(CallStatus.Committed, await a.Say(av.Turn, "回复这条消息「明天去取纸盒。」"));
        await Pass(app, 0);
        Assert.Equal("明天去取纸盒。", Receipt(one).Answer);
        Assert.Equal(new MessageReceipt(true, true, ""), Receipt(two));
        Assert.Equal(CallStatus.Committed, await b.Say(bv.Turn, "回复这条消息「收到风筝了。」"));
        await Pass(app, 0);
        Assert.Equal("收到风筝了。", Receipt(two).Answer);
        Assert.Equal("明天去取纸盒。", Receipt(one).Answer);
    }

    /// <summary>同一应用重建两人的会话并交换顺序。每次模型请求只能恢复自己的已接纳原文。</summary>
    [Fact]
    public async Task ReopenedSessionsDoNotMixPromptHistory()
    {
        var seed = Seed();
        await using var app = await OpenWorld(seed, semantic: true);
        string[] markers = ["private_elm_541", "private_ash_026"];
        for (int round = 0; round < 2; round++)
        {
            var roles = markers.Select(marker => new ModelQueue(Note(round == 0 ? marker : "看看周围"), Plain("先等一等。"))).ToArray();
            var interpreters = markers.Select(_ => new ModelQueue(ModelQueue.Check("""{"kind":"wait","pick":0}"""))).ToArray();
            MindSession Create(int index) => new(app, new PlanningCharacter(roles[index]),
                new InterpretingAgent(interpreters[index]), scope: seed.People[index].Scope());
            await using var a = Create(0);
            await using var b = Create(1);
            var run = await MindSession.RunTogetherAsync(round == 0 ? [a, b] : [b, a],
                app.Now + TimeSpan.FromMinutes(8), 1);
            Assert.Equal(LifeStop.TurnLimit, run.Stop);
            Assert.Equal(2, run.Turns);
            for (int i = 0; i < 2; i++)
            {
                Assert.Equal(2, roles[i].Seen.Count);
                var first = roles[i].Seen[0];
                Assert.Equal(round, first.Prior!.Count);
                if (round == 1) Assert.Contains(markers[i], DeepSeekModel.BuildPayload(first).GetRawText());
                Assert.All(roles[i].Seen, x =>
                    Assert.DoesNotContain(markers[1 - i], DeepSeekModel.BuildPayload(x).GetRawText()));
                var meaning = Assert.Single(interpreters[i].Seen);
                Assert.Null(meaning.Prior);
                Assert.All(markers, word => Assert.DoesNotContain(word, DeepSeekModel.BuildPayload(meaning).GetRawText()));
            }
        }
    }
}
