// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：以真实窗口和核实结果建立没有先天区分的两项需要，为跨期对照提供共同装配。
// ============================================================================

using Avls.Framework;
using static Avls.Life.Mind.Tests.IdentityRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

internal static class ValueFormationRig
{
    internal static RecordedProfile CreateProfile(int influence = 100, int memory = 7, int periods = 2, int hours = 6)
    {
        // 两个需要只关联一个既有方向，排除第十三阶段两种价值之间的偏移。
        var p = Pair(new(memory, periods, 0, Values: [new("same", "安排好自己的生活", ["alpha", "beta"])]));
        return p with { Formation = new(influence, hours) };
    }

    internal static ValueDevelopment Values(this Rig r) => ValueDevelopment.Read(r.Driver);
    internal static PersonalPrinciple Rule(this Rig r) => Assert.Single(r.Values().Principles);
    internal static ValueFrame Decision(this Rig r) => Assert.IsType<ValueFrame>(r.Values().Last);

    internal static async Task Practice(this Rig r, bool combined, int periods = 2)
    {
        int step = 0;
        for (int i = 0; i < periods; i++)
        {
            await r.Pick(++step);
            if (combined) await r.Pick(++step, "use");
            await r.At((i + 1) * Day);
        }
    }

    internal static async Task<CallStatus> Submit(this Rig r, long turn, string text, string? title,
        string edit = "keep", string task = "", params string[] steps) =>
        (await r.Driver.ExecuteAsync(new("lc.mind.stage_note"),
            new { turn, text, note = new ThoughtNote("", edit, task, steps, title) })).Status;
}
