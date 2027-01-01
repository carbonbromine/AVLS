// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：在八项需要两两形成原则后，用满四个注意位置，验证确认和导演读取都不丢失证据。
// ============================================================================

using Avls.Framework;
using static Avls.Life.Mind.Tests.IdentityRig;
using static Avls.Life.Mind.Tests.ValueFormationRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>用公开契约的合法上限检验价值判断、原提议和结算的容量。</summary>
public sealed class ValueFormationCapacityTests
{
    /// <summary>二十八种关系都已命名时，跨轮确认仍只绑定发起那一刻让位的需要。</summary>
    /// <returns>全部关系、决定前的每个手段、确认前后的轮号和最新结算都能在受信侧读取。</returns>
    [Fact]
    public async Task AllPairsRemainReadableThroughConfirmation()
    {
        static string Name(int index) => new((char)('a' + index), 48);
        static Possibility Method(int index, int lane = 0) =>
            new("method" + index, "origin", $"做{index}{lane}" + new string('事', 37));

        string[] topics = ["a", "b", "c", "d"];
        string[] methods = [.. Enumerable.Range(0, 8).Select(i => Method(i).Key)];
        var profile = CreateProfile() with
        {
            Needs = [.. Enumerable.Range(0, 8).Select(i =>
                new Need(Name(i), new string('愿', 31) + i, i == 1 ? 78 : 72, 100, TimeSpan.FromMinutes(1)))],
            Links = [.. topics.SelectMany(topic => methods.Select((key, i) =>
                new NeedLink(Name(i), "probe", topic, 100, key, 1)))],
            Identity = new(30, 2, 0)
        };
        await using var r = await Rig.Start(profile: profile, keys: methods, semantic: true);
        const string text = "我还是先做这一件";
        async Task<long> Choose(string phrase, bool name)
        {
            var view = await r.Open();
            int pick = Array.IndexOf(r.Desk.Choices, phrase) + 1;
            Assert.True(pick > 0);
            if (name)
            {
                Assert.True(r.Desk.CanName);
                Assert.Equal(CallStatus.Committed, await r.Submit(view.Turn, text, new string('心', 18)));
            }
            Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, text));
            Assert.Equal(CallStatus.Committed, await r.Resolve(r.Request, "now", pick));
            Assert.Equal("Proposed", r.Review.Stage);
            await r.At(r.App.Now.Ticks + Gap);
            Assert.True((await r.Open()).Verifying);
            await r.Perform("确认这样做");
            await r.At(r.App.Now.Ticks + Gap);
            return view.Turn;
        }

        // 让长时刻占用真实的十进制字节。每次都经独立解释、确认、原子执行和业务归因。
        long start = 36_500 * Day;
        int version = 0;
        for (int day = 0; day < 4; day++)
        {
            await r.At(start + day * Day);
            for (int i = 0; i < methods.Length; i++)
            for (int j = i + 1; j < methods.Length; j++)
            {
                Assert.True(await r.Send(Rig.Signal(version: ++version) with { Options = [Method(i), Method(j)] }));
                await Choose(Method(i).Phrase, day == 3);
            }
        }
        var established = r.Values().Principles;
        Assert.Equal(28, established.Length);
        Assert.All(established, p => Assert.True(p.Title?.Length == 18 && p.Origin is not null));

        // 每个需要各有两条同样可信的手段。第二项是唯一最强的其他需要。
        for (int lane = 0; lane < topics.Length; lane++)
        {
            var items = Enumerable.Range(lane % 2 * 4, 4).Select(i => Method(i, lane)).ToArray();
            Assert.True(await r.Send(Rig.Signal(topic: topics[lane], version: ++version) with { Options = items }));
        }
        long turn = await Choose(Method(0).Phrase, false);
        var result = r.Values();
        var decision = Assert.IsType<ValueFrame>(result.Last);
        Assert.Equal(16, decision.Options.Length);
        Assert.Equal(28, decision.Conflicts.Length);
        Assert.Equal(established.Select(p => p.Origin), decision.Principles.Select(p => p.Origin));
        Assert.Equal(28, result.Principles.Length);
        var actual = result.Recent[^1].Trade;
        Assert.Equal((turn, turn + 1, r.Operation), (actual.Turn, actual.FromTurn, actual.OperationKey));
        Assert.Equal((Name(0), Name(1)), (actual.Chosen.Need, actual.Foregone.Need));
        Assert.Equal(113, r.Count);
    }
}
