// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：用真实插件和角色的唯一意向入口核查世界动作，绕开随机文本生成以精确控制时刻。
// ============================================================================

using Avls.Framework;
using Avls.Life.Body;
using Avls.Life.Dm;
using Avls.Life.Mind;
using Avls.Life.World;
using Avls.MindLab;

namespace Avls.Life.Mind.Tests;

internal static class HabitatRig
{
    internal const long Second = TimeSpan.TicksPerSecond;
    internal const long Minute = TimeSpan.TicksPerMinute;
    internal const long Hour = TimeSpan.TicksPerHour;

    internal static LivingEnvironment Map(params Goods[] objects) => new(
        new("a", [new("a", "庭院"), new("b", "屋内", -1, 0, false)], objects, 1500, 60),
        new(790, 760, 100), [new("a", "b", "乘车到屋内", 3), new("b", "a", "乘车到庭院", 2)]);

    internal static async Task<Rig> Start(LivingEnvironment config, bool reverse = false, MindProfile? profile = null)
    {
        var app = LifeAssembly.Build(environment: config, reverse: reverse, profile: profile ?? MindProfile.Baseline);
        await app.StartAsync();
        await LifeAssembly.OrientAsync(app);
        return new(app);
    }

    internal static T Check<T>(Rig r, string name) => r.Driver.Query(new(name)).Result.ReadAs<T>();
    internal static HabitatView Space(Rig r) => Check<HabitatView>(r, "world.habitat");
    internal static WorldView MapOf(Rig r) => Check<WorldView>(r, "world.inspect");
    internal static BodyView VitalsOf(Rig r) => Check<BodyView>(r, "body.physiology");
    internal static Vitals Vital(Rig r) => Check<Vitals>(r, "body.check");
    internal static Stock Item(Rig r, string id) => Space(r).Stocks.Single(s => s.Id == id);

    internal static async Task Advance(Rig r, long ticks)
    {
        await r.At(r.App.Now.Ticks + ticks);
        await r.Reconcile();
    }

    // 基础感知窗口仍有宽度限制。若目标不在本次焦点，必须真的结束这一轮并等待新的观察。
    internal static async Task<string> Choose(Rig r, string phrase)
    {
        for (int i = 0; i < 4; i++)
        {
            var view = await r.Open();
            if (view.Turn > 0 && r.Desk.Choices.Contains(phrase))
            {
                Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, phrase));
                Assert.Equal("Admitted", r.Review.Stage);
                await Advance(r, 0);
                return r.Review.Stage;
            }
            if (view.Turn > 0) Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, "先等等"));
            var next = Check<Direction>(r, "lc.dm.next");
            await r.At(Math.Max(r.App.Now.Ticks + 2 * Second, next.At ?? 0));
        }
        Assert.Fail($"未能看到做法 {phrase}，最后所见 {r.Seen.Text}。");
        return "";
    }

    internal static async Task Complete(Rig r, string phrase, long ticks)
    {
        Assert.Equal("Running", await Choose(r, phrase));
        await Advance(r, ticks);
        Assert.Equal("Completed", r.Review.Stage);
    }
}
