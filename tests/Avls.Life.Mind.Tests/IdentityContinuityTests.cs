// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：观察同一人的偏向如何形成、保持、遇到反例后逐步修正。
// ============================================================================

using Avls.Framework;
using System.Text.Json;
using static Avls.Life.Mind.Tests.IdentityRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>使用真实发起、有效终态和受信投影核验时间尺度。</summary>
public sealed class IdentityContinuityTests
{
    /// <summary>相同的经历可以观察而不采纳。让实际选择偏离原计划，确认学到的是前者。</summary>
    /// <param name="influence">对后续选择的影响比例。</param>
    /// <param name="reverse">反转插件与配置次序。</param>
    /// <returns>检查第三次使用新名称做选择时，原始需要、动作记忆、目标和表达各自的变化。</returns>
    [Theory]
    [InlineData(100, false)]
    [InlineData(80, true)]
    [InlineData(0, true)]
    public async Task SameCircumstancesDifferentPriorities(int influence, bool reverse)
    {
        var p = Pair(new(Influence: influence));
        await using var r = await Two(reverse ? p with { Needs = [.. p.Needs.Reverse()] } : p, reverse: reverse);
        await r.Pick(1);
        Assert.Equal("alpha", r.Agenda.Focus);
        Assert.Equal(0, r.Axis().Recent);
        await r.Pick(2);
        Assert.Equal("alpha", r.Agenda.Focus);
        Assert.Equal((2L, 0L, 2L, 0L), (r.Axis().Chosen, r.Axis().Passed, r.Axis().Supported, r.Axis().Opposed));
        Assert.Equal(0, r.Chosen().Positions.Single(p => p.Value == "beta").Recent);
        var third = await r.Offer(3);
        Assert.Equal(influence == 0 ? "alpha" : "beta", r.Agenda.Focus);
        // 上次动作的缓解在此刻首次体会。原始压力仍是甲略高，所有组完全一致。
        Assert.Equal(new[] { 72, 71 }, r.LastFocus.Needs.Select(n => n.Strength));
        Assert.DoesNotContain(r.Purpose.Experience, l => l.Phrase == Path("try", 3).Phrase);
        Assert.Equal(0, r.Axis().Core);
        int shift = r.Axis().Applied;
        Assert.Equal(r.Axis().Recent * influence / 100, shift);
        Assert.Equal(-shift, r.Axis("alpha").Applied);
        Assert.Equal(shift * 2 - 1, r.Agenda.Goals.Single(g => g.Need == "beta").Score -
            r.Agenda.Goals.Single(g => g.Need == "alpha").Score);
        Assert.Equal(CallStatus.Committed, await r.Say(third.Turn, "先等等"));
        Assert.Equal(influence > 0, r.Chosen().Voice.Length > 0);
        if (influence > 0) Assert.Contains(r.Chosen().Voice, third.Text);
        Assert.Equal(2, r.Count);
    }

    /// <summary>单日反复选择不会代替跨日印证。完整观察期按首次核实结果起算。</summary>
    /// <param name="days">需要相互印证的期数。</param>
    /// <returns>检查边界前一刻、整点、较长空白后的长期认识和只读查询。</returns>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task CompletedPeriodsCarryOneVoteAndSilenceCarriesNone(int days)
    {
        await using var r = await Two(Pair(new(7, days, 100)));
        const long origin = Day - Gap;
        await r.At(origin);
        for (int i = 1; i <= 10; i++) await r.Pick(i);
        Assert.Equal(6, r.Person().Recent.Length);
        Assert.Equal((10L, 1, 0), (r.Axis().Supported, r.Axis().Periods, r.Axis().Core));
        for (int i = 1; i < days; i++)
        {
            await r.At(origin + i * Day);
            await r.Pick(10 + i);
        }
        // 给上次行动一次进入本人意识的机会，再让它从具体做法记忆中淡出。
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, "先等等"));
        await r.At(origin + days * Day - 1);
        Assert.Equal(0, r.Axis().Core);
        await r.At(origin + days * Day);
        long before = r.App.Revision;
        var current = r.Axis();
        Assert.Equal((3, days), (current.Core, current.Periods));
        var example = r.Person().Recent[^1].Origin.OperationKey;
        Assert.Equal(new IdentityShift(origin, origin + days * Day, 0, 3, 9 + days, 0, example), current.Shift);
        Assert.Equal(new IdentityShift(origin, origin + days * Day, 0, -3, 0, 9 + days, example), r.Axis("alpha").Shift);
        for (int i = 0; i < 6; i++) Assert.Equal(current, r.Axis());
        Assert.Equal(before, r.App.Revision);
        await r.At(origin + 80 * Day);
        Assert.Empty(r.Person().Recent);
        Assert.Equal(current.Shift, r.Axis().Shift);
        Assert.Equal((3, 0, 0, 3), (r.Axis().Core, r.Axis().Periods, r.Axis().Recent, r.Axis().Applied));
        await r.Offer(21);
        Assert.Empty(r.Purpose.Experience);
        Assert.All(r.Agenda.Goals, g => Assert.Equal("Expired", g.Status));
        Assert.Equal(CallStatus.Committed, await r.Say(r.Seen.Turn, "先等等"));
        Assert.Equal(3, r.Chosen().Positions.Single(p => p.Value == "beta").Core);
        Assert.Contains("反复", r.Chosen().Voice);
        await r.At(r.App.Now.Ticks + TimeSpan.FromHours(6).Ticks);
        await r.Offer(22);
        Assert.Equal("beta", r.Agenda.Focus);
    }

    /// <summary>稳定取向能持续，又能在新经历反复与它相悖时逐期过零。单次跳变有界。</summary>
    /// <returns>同时验证分期数量上限、最近记录上限与长期改变后的表达。</returns>
    [Fact]
    public async Task OpposingEvidenceCreatesTensionBeforeItReversesTheCore()
    {
        await using var r = await Two(Pair(new(10, 2, 100)));
        int previous = 0;
        bool conflict = false;
        for (int i = 0; i < 20; i++)
        {
            await r.Pick(i + 1, i < 7 ? "try" : "use");
            Assert.Equal(previous, r.Axis().Core);
            if (r.Axis().Tension) conflict = true;
            await r.At((i + 1) * Day);
            var p = r.Axis();
            Assert.Equal(Math.Min(i + 1, 8), p.Periods);
            Assert.Equal(Math.Min(i + 1, 6), r.Person().Recent.Length);
            Assert.InRange(Math.Abs(p.Core - previous), 0, 3);
            Assert.Equal(Math.Clamp(i < 7 ? i * 3 : 12 - (i - 7) * 3, -12, 12), p.Core);
            Assert.Equal(-p.Core, r.Axis("alpha").Core);
            if (i is 5 or 6 or 7) Assert.Equal(5 * Day, p.Shift!.At);
            if (i == 11) Assert.Equal((3, 0, 2L, 0L), (p.Shift!.Before, p.Core, p.Shift.Opposed, p.Shift.Supported));
            previous = p.Core;
        }
        Assert.True(conflict);
        Assert.Equal(-12, r.Axis().Core);
        Assert.Equal(12, r.Axis("alpha").Core);
        Assert.Equal(20, r.Count);
    }

    /// <summary>同一观察期两边各有收获时没有方向。沉默超过保留期也不能把不相关的旧选择拼起来。</summary>
    /// <param name="tie">中间形成平局，或经过长时间空白。</param>
    /// <returns>前后两次同向获益不能形成长期偏移。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NeitherTiesNorExpiredPeriodsCreateAgreement(bool tie)
    {
        await using var r = await Two(Pair(new(3)));
        await r.Pick(1);
        if (tie)
        {
            await r.At(Day);
            await r.Pick(2);
            await r.Pick(3, "use");
        }
        long next = (tie ? 2 : 4) * Day;
        await r.At(next);
        await r.Pick(4);
        await r.At(next + Day);
        Assert.Equal(0, r.Axis().Core);
    }

    /// <summary>即将淡出的取舍按完整期保留供核对，权重已为零时不能给单次新选择提供印证。</summary>
    /// <returns>验证过期前、过期时和第二次真实获益之后的近期倾向。</returns>
    [Fact]
    public async Task ZeroWeightCannotStandInForAnotherResult()
    {
        await using var r = await Two(Pair(new(3, 2, 100)));
        await r.Pick(1);
        await r.At(3 * Day - TimeSpan.TicksPerMinute);
        await r.Pick(2);
        Assert.Equal((2L, 0), (r.Axis().Supported, r.Axis().Recent));
        await r.At(3 * Day);
        Assert.Equal((1L, 0), (r.Axis().Supported, r.Axis().Recent));
        await r.Pick(3);
        Assert.True(r.Axis().Recent > 0);
        Assert.Null(r.Axis().Shift);
    }

    /// <summary>旧窗口失效、反复读取以及角色的自我宣称不会提交新经历或提前消耗表达机会。</summary>
    /// <returns>从两种身份读取，复查撤销前后的窗口与历史。</returns>
    [Fact]
    public async Task LookingAtTheSelfDoesNotRewriteIt()
    {
        await using var r = await Two();
        await r.Pick(1);
        await r.Pick(2);
        string initial = JsonSerializer.Serialize(r.Person());
        var stale = await r.Offer(3);
        Assert.Equal(initial, JsonSerializer.Serialize(r.Person()));
        Assert.DoesNotContain(r.Actor.Discover(Access.Query), x => x.Name == "lc.mind.identity");
        Assert.NotEqual(CallStatus.Succeeded, r.Actor.Query(new("lc.mind.identity")).Status);
        Assert.DoesNotContain("Supported", stale.Text);
        Assert.DoesNotContain("OperationKey", stale.Text);
        Assert.Contains("我想记住", stale.Text);
        var next = await r.Offer(4);
        Assert.NotEqual(CallStatus.Committed, await r.Say(stale.Turn, Path("use", 3).Phrase));
        Assert.Equal(initial, JsonSerializer.Serialize(r.Person()));
        Assert.Contains("我想记住", next.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(next.Turn, "我一向只喜欢第一件事，刚才已经做过。"));
        Assert.Equal(2, r.Count);
        Assert.Equal(2L, r.Axis().Chosen);
        Assert.Equal(next.Turn, r.Chosen().Turn);
        await r.At(r.App.Now.Ticks + Gap);
        var quiet = await r.Offer(5);
        Assert.DoesNotContain("我想记住", quiet.Text);
    }
}
