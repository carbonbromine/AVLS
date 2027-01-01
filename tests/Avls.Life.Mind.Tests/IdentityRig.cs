// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：让相同的可见机会随实际选择和逻辑时间产生不同的个人经历。
// ============================================================================

using Avls.Framework;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

internal static class IdentityRig
{
    internal const long Day = TimeSpan.TicksPerDay;
    internal const long Gap = 2 * TimeSpan.TicksPerSecond;

    // 只隔离人格变量。两边均有同样的真实内在缓解和恢复速度，改名去掉短期具体做法的熟练加分。
    internal static RecordedProfile Pair(IdentityPolicy? policy = null, int relief = 1) =>
        new([new("alpha", "照管第一件事", 72, 100, TimeSpan.FromMinutes(1)),
            new("beta", "完成第二件事", 72, 100, TimeSpan.FromMinutes(1))],
            [new("alpha", "probe", "a", 100, "use", relief), new("beta", "probe", "a", 100, "try", relief)],
            Persistence: 0, Reactivity: 0, Planning: new(HorizonDays: 30),
            Engagement: new(), Reflection: new(Adaptation: 0), Identity: policy ?? new(Influence: 100));

    internal static Task<Rig> Two(RecordedProfile? profile = null, string result = "OK", bool reverse = false) =>
        Rig.Start(result, reverse: reverse, profile: profile ?? Pair(), keys: ["use", "try", "third"]);

    internal static IdentityView Person(this Rig r) =>
        r.Driver.Query(new("lc.mind.identity")).Result.ReadAs<IdentityView>();

    internal static SelfPosition Axis(this Rig r, string? value = "beta") =>
        Assert.Single(r.Person().Positions, s => s.Value == value);

    internal static IdentityMoment Chosen(this Rig r) => Assert.IsType<IdentityMoment>(r.Person().Last);

    internal static Possibility Path(string key, int index) => new(key, "origin", key + "这条路" + index);

    internal static async Task<Observation> Offer(this Rig r, int index, params string[] keys)
    {
        if (keys.Length == 0) keys = ["use", "try"];
        var options = keys.Select(k => Path(k, index)).ToArray();
        Assert.True(await r.Send(Rig.Signal(version: index) with { Options = options }));
        var view = await r.Open();
        Assert.True(view.Turn > 0, view.Text);
        Assert.All(options, o => Assert.Contains(o.Phrase, r.Desk.Choices));
        return view;
    }

    internal static async Task Pick(this Rig r, int index, string key = "try", params string[] keys)
    {
        await r.Offer(index, keys);
        await r.Perform(Path(key, index).Phrase);
        await r.At(r.App.Now.Ticks + Gap);
    }
}
