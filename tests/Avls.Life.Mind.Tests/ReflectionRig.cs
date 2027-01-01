// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：通过真实感知、开始、结束和回想积累样本。只读受信自评，拒绝直接写入心理状态。
// ============================================================================

using Avls.Framework;
using static Avls.Life.Mind.Tests.ScaleRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

internal static class ReflectionRig
{
    internal static RecordedProfile Calibrating(ReflectionPolicy? rule = null) =>
        Profile with { Engagement = new(), Reflection = rule ?? new() };

    internal static ReflectionView Self(this Rig r) =>
        r.Driver.Query(new("lc.mind.reflection")).Result.ReadAs<ReflectionView>();

    internal static ReflectionMoment Used(this Rig r) => Assert.IsType<ReflectionMoment>(r.Self().Last);

    internal static ReflectionFinding Finding(this Rig r, string aspect) =>
        Assert.Single(r.Used().Findings, f => f.Aspect == aspect);

    // 每次换一项从没试过的做法。能跨项目保留的只有主体的自我校准，单项成败学习无法解释新预测。
    internal static async Task<string> Fresh(this Rig r, int version, long? effort = null,
        string prefix = "试做", long amount = 0)
    {
        string phrase = prefix + version;
        Assert.True(await r.Send(See(version, amount, choices: [Act(phrase: phrase, effort: effort)])));
        var window = await r.Open();
        Assert.True(window.Turn > 0, window.Text);
        Assert.Contains(phrase, r.Desk.Choices);
        return phrase;
    }

    internal static async Task Series(this Rig r, int count, int first = 1, long? effort = null)
    {
        for (int i = first; i < first + count; i++)
        {
            await r.Perform(await r.Fresh(i, effort));
            await r.At(r.App.Now.Ticks + 2 * TimeSpan.TicksPerSecond);
        }
    }

    internal static async Task Finish(this Rig r, long remaining)
    {
        await r.At(r.App.Now.Ticks + remaining);
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
        await r.At(r.App.Now.Ticks + 2 * TimeSpan.TicksPerSecond);
    }
}
