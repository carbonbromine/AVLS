// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：用独立项目和一次性强刺激建立任意未完投入。测试不直接写入心智、分配或计时状态。
// ============================================================================

using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Dm;
using Avls.Life.Memory;
using Avls.Life.Projects;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

internal static class PortfolioRig
{
    internal const long Second = TimeSpan.TicksPerSecond;
    internal const long Minute = TimeSpan.TicksPerMinute;
    internal static string Name(int id) => "接手项目" + "甲乙丙丁戊"[id];
    internal static PortfolioView Group(this Rig r) => r.Driver.Query(new("lc.mind.portfolio")).Result.ReadAs<PortfolioView>();
    internal static ProjectView Book(this Rig r) => r.Driver.Query(new("projects.audit")).Result.ReadAs<ProjectView>();
    internal static PendingThought One(this Rig r, int id) => r.Group().Pending.Single(x => x.Work.Phrase == Name(id));

    internal static async Task<Rig> Start(int[] durations, PortfolioPolicy? policy = null, bool reverse = false,
        int[]? drives = null, int remind = 5, bool semantic = false, bool rising = false,
        int[]? release = null, ReflectionPolicy? reflection = null, IdentityPolicy? identity = null,
        FormationPolicy? formation = null, MindProfile? perception = null)
    {
        var specs = durations.Select((value, i) => new ProjectSpec($"p{i}", Name(i), value, release?[i] ?? 0,
            release is null ? 55 : 95)).ToArray();
        var personal = new ProjectPlugin(reverse ? specs.Reverse().ToArray() : specs);
        var signals = personal.Ports;
        var profile = perception ?? new RecordedProfile(specs.Select((s, i) => new Need(s.Id, "做好" + s.Id, 100, drives?[i] ?? 65,
            rising ? TimeSpan.FromMinutes(4) : null)).ToArray(),
            specs.Select(s => new NeedLink(s.Id, "projects", s.Id, 100, "advance", 35)).ToArray(),
            Reactivity: 0, Planning: new(), Engagement: new(QuietSeconds: 4)
                { Resumption = new(remind) { Portfolio = policy ?? new() } }, Reflection: reflection, Identity: identity,
            Formation: formation);
        IAvlsPlugin[] plugins = [
            Avls.MindLab.LifeAssembly.CreateMind([.. signals, new("probe", "alarm", 100, [])], "probe", "我在照看自己的事情。", profile: profile),
            new MemoryPlugin(), new Probe("OK"), personal,
            new DmPlugin(signals.Select(s => new Route(s.Source, s.Topic, "advance", "project", [])).ToArray(), semantic),
            new ActivityPlugin(["lc.dm"], "lc.dm", "probe", [personal.Action])
        ];
        var builder = AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("director")
            .AddModelPrincipal("actor", "lc.mind.observe", "lc.dm.intend");
        foreach (var plugin in reverse ? plugins.Reverse() : plugins) builder.AddPlugin(plugin);
        var rig = new Rig(builder.Build());
        await rig.App.StartAsync();
        Assert.Equal(CallStatus.Committed, (await rig.Driver.ExecuteAsync(new("projects.orient"))).Status);
        return rig;
    }

    internal static async Task Begin(this Rig r, int index, bool semantic = false)
    {
        var view = await r.Open();
        Assert.True(view.Turn > 0);
        string text = Name(index);
        int pick = Array.IndexOf(r.Desk.Choices, text) + 1;
        Assert.True(pick > 0, view.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, semantic ? "我打算先处理我选中的那件事" : text));
        if (semantic)
        {
            Assert.Equal(CallStatus.Committed, await r.Resolve(r.Request, "now", pick));
            Assert.Equal("Proposed", r.Review.Stage);
            await r.At(r.App.Now.Ticks + 2 * Second);
            var confirm = await r.Open();
            Assert.True(confirm.Verifying, confirm.Text);
            Assert.Equal(CallStatus.Committed, await r.Say(confirm.Turn, "确认这样做"));
        }
        Assert.Equal("Admitted", r.Review.Stage);
        await r.At(r.App.Now.Ticks);
        await r.Reconcile();
        Assert.Equal("Running", r.Review.Stage);
    }

    internal static async Task<Observation> Disturb(this Rig r, int seconds)
    {
        await r.At(r.App.Now.Ticks + seconds * Second);
        Assert.True(await r.Send(new("alarm", r.App.Now.Ticks, "我突然听见一声响。", 98, Second, [])));
        var moment = await r.Open();
        Assert.NotNull(moment.Preference);
        return moment;
    }

    internal static async Task<ResumptionView> Park(this Rig r, int index, int seconds = 10, bool semantic = false)
    {
        await r.Begin(index, semantic);
        var interrupted = await r.Disturb(seconds);
        Assert.True(interrupted.CanPause, interrupted.Text);
        long key = r.Review.OperationKey;
        Assert.Equal(CallStatus.Committed, await r.Say(interrupted.Turn, ActionChoice.Pause));
        Assert.Equal("Paused", r.Review.Stage);
        Assert.Equal(key, r.Review.OperationKey);
        var paused = r.One(index).Work;
        Assert.Equal(key, paused.OperationKey);
        Assert.Equal(seconds * Second, paused.Saved);
        await r.At(r.App.Now.Ticks + 2 * Second);
        return paused;
    }

    internal static async Task<PortfolioDecision> Wait(this Rig r)
    {
        var open = await r.Open();
        Assert.True(open.Turn > 0);
        Assert.Equal(CallStatus.Committed, await r.Say(open.Turn, "先等等"));
        return Assert.IsType<PortfolioDecision>(r.Group().Last);
    }
}
