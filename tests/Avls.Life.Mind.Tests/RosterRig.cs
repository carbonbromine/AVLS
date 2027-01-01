// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：在受控的起点用实际意向、在办核对和位置变化验证工时与车次，不直接给业务插件发命令。
// ============================================================================

using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Dm;
using Avls.Life.Mind;
using Avls.Life.Transit;
using Avls.MindLab;
using static Avls.Life.Mind.Tests.HabitatRig;

namespace Avls.Life.Mind.Tests;

internal static class RosterRig
{
    internal const string Work = "到岗做一份分拣";
    internal const string Bus = "花2.00元乘快车到屋内";
    internal const string Queue = "在站台候车（乘快车到屋内）";
    internal const long Nine = 9 * Hour;
    internal static Job JobAt(string site = "a", int first = 540, int end = 562, int limit = 1) =>
        new("sort", "分拣", "分装", 0, 2, 4, 1300, Shift: new(site, first, end, limit));
    internal static Link Express => new("a", "b", "乘快车到屋内", 3,
        new("fast", "客运", 200), new([546, 556], 3));
    internal static LivingEnvironment Town(long cash = 350) => Map() with { Economy = new(cash, 5000) };
    internal static LivingEnvironment Hub(long cash = 350) => Town(cash) with
    {
        Links = [Express, new("a", "b", "坐慢车到屋内", 14), new("b", "a", "乘车到庭院", 2)]
    };

    internal static async Task<Rig> OpenTown(LivingEnvironment env, Job[]? jobs = null, bool reverse = false,
        bool interactive = false)
    {
        var profile = interactive ? new MindProfile([new("living", "把手头的事做好", 95)],
            [new("living", "commerce", "desk", 95), new("living", "transit", "routes", 95)])
            { During = new(ReviewMinutes: 1) } : MindProfile.Baseline;
        var app = LifeAssembly.Build(environment: env, profile: profile, jobs: jobs, reverse: reverse);
        await app.StartAsync();
        await LifeAssembly.OrientAsync(app);
        return new(app);
    }

    internal static Accounts Money(Rig r) => Check<Accounts>(r, "commerce.audit");
    internal static ShiftRecord Line(Rig r) => Assert.Single(Money(r).Roster!);
    internal static Attendance Duty(Rig r) => Assert.IsType<Attendance>(Line(r).Last);
    internal static RideRecord? Ride(Rig r) => Check<TransitView>(r, "transit.audit").Latest;

    internal static async Task<Observation> See(Rig r, string text)
    {
        for (int i = 0; i < 12; i++)
        {
            var view = await r.Open();
            if (view.Turn != 0 && (view.Text.Contains(text) || r.Desk.Choices.Contains(text))) return view;
            if (view.Turn != 0) Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, "先等等"));
            var next = Check<Direction>(r, "lc.dm.next");
            await r.At(Math.Max(r.App.Now.Ticks + 2 * Second, next.At ?? 0));
        }
        throw new InvalidOperationException($"没有看到{text}。最后一次观察为{r.Seen.Text}");
    }

    internal static async Task<WatchMoment> Control(Rig r, string choice)
    {
        await r.At(r.App.Now.Ticks + Minute);
        var result = await r.Driver.ExecuteAsync(new("lc.dm.observe_action"));
        var w = Assert.IsType<WatchMoment>(result.Result.ReadAs<ActionObservation>().Moment);
        Assert.Equal(Minute, w.Pulse.Effective);
        Assert.True(w.Turn > 0);
        Assert.Equal(CallStatus.Committed, await r.Say(w.Turn, choice));
        await r.At(r.App.Now.Ticks + 2 * Second);
        return w;
    }
}
