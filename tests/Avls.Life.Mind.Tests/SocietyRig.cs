// ============================================================================
// 模块分层：Tests - Avls.Life.Mind.Tests
// 文件职责：在真实多居民装配中按每人的注意窗口表态，不绕过 DM、Activity、时钟或业务所有者。
// ============================================================================

using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Dm;
using Avls.Life.Society;
using Avls.Life.World;
using Avls.MindLab;
using static Avls.Life.Mind.Tests.CommunityRig;
using static Avls.Life.Mind.Tests.HabitatRig;

namespace Avls.Life.Mind.Tests;

internal static class SocietyRig
{
    internal static readonly Face[] Faces =
        [new("a", "戴帽的人", "林一"), new("b", "穿白衣的人", "于二"), new("c", "背包的人", "周三"),
         new("d", "穿短袖的人", "田四")];
    internal static Goods Drink(int count = 1) => new("bottle", "果汁", "a", count, 240, 180, Use: "喝果汁",
        Seconds: 20, Portable: true, Price: new("cup", "小店", 160), PickupSeconds: 10);
    internal static Community Village(int n = 2, Goods[]? goods = null, JointOrder[]? orders = null) =>
        Seed(goods, people: Faces.Take(n).Select(f => Person(f.Member)).ToArray()) with
        {
            Society = new(Faces.Take(n).ToArray(), orders ?? [new("pair", "编织", "a", 35, 901)], 1800, 3600)
        };

    internal static Rig AtHome(AvlsApplication app, string id) => new(app, id + ".");
    internal static Contact[] People(Rig r) => Check<Contact[]>(r, "social.contacts");
    internal static Opinion[] Beliefs(Rig r) => Check<Opinion[]>(r, "lc.mind.opinions");
    internal static Accounts Funds(Rig r) => Check<Accounts>(r, "commerce.audit");
    internal static EncounterView Audit(AvlsApplication app) =>
        app.Client("observer").Query(new("encounters.audit")).Result.ReadAs<EncounterView>();

    // 测试驱动只能等到真正注意到选项。等待期间其他人、身体和世界都继续按同一时钟运行。
    internal static async Task<Observation> Find(Rig r, string phrase)
    {
        for (int i = 0; i < 9; i++)
        {
            var o = await r.Open();
            if (o.Turn > 0 && r.Desk.Choices.Contains(phrase)) return o;
            if (o.Turn > 0) Assert.Equal(CallStatus.Committed, await r.Say(o.Turn, "先等等"));
            if (r.Review.Stage == "Interpreting")
                Assert.Equal(CallStatus.Committed, await r.Resolve(r.Request, "wait", 0));
            var next = Check<Direction>(r, "lc.dm.next");
            await Pass(r.App, Math.Max(2 * Second, (next.At ?? 0) - r.App.Now.Ticks));
        }
        Assert.Fail($"没有机会：{phrase}。当前为 {r.Seen.Text}，最近状态 {r.Review.Stage}。");
        return r.Seen;
    }

    internal static async Task<string> StartAction(Rig r, string phrase, string? words = null)
    {
        var view = await Find(r, phrase);
        string input = words is null ? phrase : $"{phrase}「{words}」";
        Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, input));
        Assert.Equal("Admitted", r.Review.Stage);
        await Pass(r.App, 0);
        return r.Review.Stage;
    }

    internal static async Task Act(Rig r, string phrase, int seconds, string? words = null)
    {
        Assert.Equal("Running", await StartAction(r, phrase, words));
        await Pass(r.App, seconds * Second);
        Assert.Equal("Completed", r.Review.Stage);
    }

    internal static async Task Meet(AvlsApplication app, int first = 0, int second = 1)
    {
        var x = Faces[first];
        var y = Faces[second];
        await Act(AtHome(app, x.Member), $"向{y.Appearance}自我介绍并说", 6, "你好");
        await Act(AtHome(app, y.Member), $"向{x.Name}自我介绍并说", 6, "幸会");
    }
}
