// ============================================================================
// 模块分层：Tests - Avls.Life.Mind.Tests
// 文件职责：核对满配个人与普通感知线路、本人反馈和记忆去重水位的共同边界。
// ============================================================================

using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Dm;
using Avls.Life.Memory;
using Avls.Life.Mind;

namespace Avls.Life.Mind.Tests;

/// <summary>同一人可以先后接触全部获准主题。短期经历淘汰不能使去重记录越界。</summary>
public sealed class PerceptionCapacityTests
{
    private static SensePort[] Ports(int general, int personal) =>
        Enumerable.Range(0, general + personal).Select(i =>
            new SensePort("probe", $"t{i:D2}", 100, []) { Personal = i >= general }).ToArray();

    /// <summary>单独限制两类线路。个人感知的名额不能挪给业务插件，反之亦然。</summary>
    [Theory]
    [InlineData(33, 0)]
    [InlineData(1, 8)]
    public void PortKindsCannotBorrowEachOthersCapacity(int general, int personal) =>
        Assert.Throws<ArgumentException>(() => new MindPlugin(Ports(general, personal), "probe", "我在观察。"));

    /// <summary>每次真正打开窗口才形成记忆。第 39 个外部主题与第 40 条本人反馈可同时存在。</summary>
    /// <returns>核对最后一条送达，并在全部水位占用之后再次接收首条的新版。</returns>
    [Fact]
    public async Task AllPermittedTopicsAndSelfFeedbackCanBeRemembered()
    {
        var ports = Ports(32, 7);
        var app = AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("director")
            .AddModelPrincipal("actor", "lc.mind.observe", "lc.dm.intend")
            .AddPlugin(new MindPlugin(ports, "probe", "我在观察。"))
            .AddPlugin(new MemoryPlugin()).AddPlugin(new DmPlugin([]))
            .AddPlugin(new ActivityPlugin(["lc.dm"], "lc.dm", "probe", [Probe.Action]))
            .AddPlugin(new Probe("OK")).Build();
        await using var rig = new Rig(app);
        await app.StartAsync();
        foreach (var port in ports)
        {
            var item = Rig.Signal($"看到了{port.Topic}。", port.Topic, score: 90, actionable: false);
            if (port.Personal) item = item with { Person = new($"来客{port.Topic}", 0, 0, "", 0, "") };
            Assert.True(await rig.Send(item));
        }

        // 一轮最多四个主题。主动回想使首轮之后还带有来自本人的反馈。
        for (int i = 0; i < ports.Length; i += 4)
        {
            var view = await rig.Open();
            if (i != 0) Assert.Contains("我试着回忆以前的事", view.Text);
            foreach (var port in ports.Skip(i).Take(4)) Assert.Contains($"看到了{port.Topic}。", view.Text);
            Assert.Equal(CallStatus.Committed, await rig.Say(view.Turn, "回想一下"));
            await rig.At(app.Now.Ticks + 2 * TimeSpan.TicksPerSecond);
        }
        Assert.True(await rig.Send(Rig.Signal("第一次看到的东西有了变化。", "t00", 2, 90, false)));
        Assert.Contains("第一次看到的东西有了变化。", (await rig.Open()).Text);
    }
}
