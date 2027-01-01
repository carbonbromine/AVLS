// ============================================================================
// 模块分层：Tests - Avls.Life.Mind.Tests
// 文件职责：在一个真实内核上驱动多组独立的感知、行动、身体与账本，不授予测试角色任何额外权限。
// ============================================================================

using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Mind;
using Avls.Life.World;
using Avls.MindLab;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.RosterRig;

namespace Avls.Life.Mind.Tests;

internal static class CommunityRig
{
    internal static ResidentSeed Person(string id, string? start = null, long? cash = null, MindProfile? profile = null) =>
        new(id, "我在这里生活，想自己做决定。我的代号是" + id + "。", start, cash, Perception: profile ?? MindProfile.Baseline);

    internal static Community Seed(Goods[]? goods = null, Job[]? jobs = null, long funding = 5000,
        int order = 0, ResidentSeed[]? people = null) =>
        new(Map(goods ?? []) with { Economy = new(400, funding) }, jobs ?? [JobAt()],
            people ?? [Person("a"), Person("b")], order, order);

    internal static async Task<AvlsApplication> OpenWorld(Community community, bool reverse = false, bool semantic = false)
    {
        var app = LifeAssembly.BuildCommunity(community, semantic, reverse);
        try
        {
            await app.StartAsync();
            await LifeAssembly.OrientCommunityAsync(app);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }
    internal static EmployerView Firm(AvlsApplication app) =>
        app.Client("observer").Query(new("employer.audit")).Result.ReadAs<EmployerView>();
    internal static CommonsView Square(AvlsApplication app) =>
        app.Client("observer").Query(new("commons.audit")).Result.ReadAs<CommonsView>();

    internal static async Task Pass(AvlsApplication app, long ticks)
    {
        var target = app.Now + TimeSpan.FromTicks(ticks);
        var advance = await app.AdvanceToAsync(target);
        Assert.Equal(CallStatus.Succeeded, advance.Status);
        Assert.Equal(target, app.Now);
        foreach (var s in app.ModelScopes) await new Rig(app, s.Name + ".").Reconcile();
    }

    internal static async Task Compete(AvlsApplication app, string phrase, params string[] order)
    {
        long now = app.Now.Ticks;
        foreach (var id in order)
        {
            var r = new Rig(app, id + ".");
            Assert.Equal("Running", await Choose(r, phrase));
            Assert.Equal(now, app.Now.Ticks);
        }
    }
}
