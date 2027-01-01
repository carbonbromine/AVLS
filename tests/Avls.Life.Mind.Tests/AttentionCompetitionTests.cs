// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：检验焦点保持、温和转移、强刺激中断、习惯化、情绪收窄、计划相关与未见线索寿命。
// ============================================================================

using Avls.Framework;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Mind;

namespace Avls.Life.Mind.Tests;

/// <summary>用无业务含义的投影隔离每个注意因素。重心变化只重新选择证据，不能授予机会。</summary>
public sealed class AttentionCompetitionTests
{
    private static MindProfile Profile => new([new("preference", "自在一点", 100)], [], Breadth: 1, Persistence: 0);
    private static Direction Next(Rig r) => r.Driver.Query(new("lc.dm.next")).Result.ReadAs<Direction>();

    /// <summary>同一条弱线索在不同注意惯性下会立即转移、等待再竞争或到期自然消失。</summary>
    /// <param name="persistence">本人的注意惯性。</param>
    /// <param name="lifetime">新线索的寿命，单位为逻辑刻度。</param>
    /// <param name="delay">从送达至真正进入焦点的延迟，负数表示过期。</param>
    /// <returns>等待期间不调用角色，不偷记未见内容，边界时只产生一次真实决定。</returns>
    [Theory]
    [InlineData(0, 300000001L, 0)]
    [InlineData(30, 300000001L, 30)]
    [InlineData(30, 300000000L, -1)]
    public async Task InertiaDefersButCannotPreserveExpiredSignals(int persistence, long lifetime, int delay)
    {
        await using var r = await Rig.Start(profile: Profile with { Persistence = persistence });
        await r.Send(Rig.Signal("原来的感受。", score: 60, actionable: false));
        var arrival = TimeSpan.FromSeconds(2);
        await AwakeningTests.Schedule(r, arrival, Rig.Signal("新的一闪。", "b", score: 40,
            actionable: false, life: lifetime));
        var role = new Responses();
        await using var s = new MindSession(r.App, role);
        var run = await s.RunUntilAsync(TimeSpan.FromSeconds(33));
        Assert.Equal(LifeStop.Horizon, run.Stop);
        Assert.Equal(delay < 0 ? 1 : 2, run.Turns);
        Assert.DoesNotContain("新的一闪", role.Heard[0]);
        if (delay >= 0)
        {
            Assert.Equal(arrival + TimeSpan.FromSeconds(delay), run.Events[1].At);
            Assert.Equal(delay == 0 ? "NewImpression" : "Reorient", run.Events[1].Cause);
            Assert.Contains("新的一闪", role.Heard[1]);
            Assert.Equal("b", Assert.Single(r.LastFocus.Selected).Topic);
        }
        else
        {
            Assert.Equal("a", Assert.Single(r.LastFocus.Selected).Topic);
            await s.RunUntilAsync(TimeSpan.FromMinutes(6));
            Assert.All(role.Heard, line => Assert.DoesNotContain("新的一闪", line));
        }
    }

    /// <summary>仅改变宿主停靠点不会触发额外的重排。当前焦点自然消失则能给尚存线索腾出位置。</summary>
    /// <param name="expires">原焦点是否在等待期内消失。</param>
    /// <returns>任意时间切分得到完全相同的决定和重定向时刻，临界处只做一次决定。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppingTheClockCannotCauseAFreeReorientation(bool expires)
    {
        async Task<LifeEvent[]> Run(bool split)
        {
            await using var r = await Rig.Start(profile: Profile with { Persistence = 30 });
            await r.Send(Rig.Signal("原焦点。", score: 60, actionable: false,
                life: expires ? 8 * TimeSpan.TicksPerSecond : TimeSpan.TicksPerHour));
            await AwakeningTests.Schedule(r, TimeSpan.FromSeconds(2),
                Rig.Signal("新的竞争者。", "b", score: 60, actionable: false,
                    life: expires ? 20 * TimeSpan.TicksPerSecond : TimeSpan.TicksPerHour));
            await using var s = new MindSession(r.App, new Responses());
            List<LifeEvent> events = [];
            if (split)
                foreach (int second in new[] { 2, 7, 8, 19, 24, 31 })
                    events.AddRange((await s.RunUntilAsync(TimeSpan.FromSeconds(second))).Events);
            events.AddRange((await s.RunUntilAsync(TimeSpan.FromSeconds(33))).Events);
            return [.. events];
        }
        var direct = await Run(false);
        Assert.Equal(direct, await Run(true));
        Assert.Equal(2, direct.Length);
        Assert.Equal(TimeSpan.FromSeconds(expires ? 8 : 32), direct[1].At);
        Assert.Contains("新的竞争者", direct[1].Decision!.Experience);
    }

    /// <summary>注意余量在激活度跨界的同一刻恢复，只有这时仍然有效的新线索可以提早被看见。</summary>
    /// <param name="alive">是否比恢复刻度额外存活一个刻度。</param>
    /// <returns>验证非整秒恢复时刻、半开寿命与无额外调用。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleaseOfArousalCanFreeASlot(bool alive)
    {
        await using var r = await Rig.Start(profile: Profile with { Breadth = 2, Reactivity = 100 });
        await r.Send(Rig.Signal("刚才的刺激。", score: 85, actionable: false) with { Tone = -50 });
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, "先等等"));
        Assert.Equal(55, r.Dynamics.Feeling.Arousal);
        const long release = (12 * TimeSpan.TicksPerMinute + 54) / 55;
        await r.Send(Rig.Signal("短暂的线索。", "b", score: 1, actionable: false,
            life: release + (alive ? 1 : 0)));
        if (alive) Assert.Equal(release, Next(r).At);
        await using var session = new MindSession(r.App, new Responses());
        Assert.Empty((await session.RunUntilAsync(TimeSpan.FromTicks(release - 1))).Events);
        Assert.Equal(55, r.Dynamics.Feeling.Arousal);
        var run = await session.RunUntilAsync(TimeSpan.FromSeconds(31));
        if (!alive) Assert.Empty(run.Events);
        else
        {
            var e = Assert.Single(run.Events);
            Assert.Equal(release, e.At.Ticks);
            Assert.Equal(54, r.LastFocus.Feeling.Arousal);
            Assert.Equal(2, r.LastFocus.Width);
            Assert.Contains("短暂的线索", e.Decision!.Experience);
        }
    }

    /// <summary>长时间无法注意时，熟悉与未见线索按到期时刻比较。新旧都没有永久优先权。</summary>
    /// <param name="arrival">新线索出现的秒数。</param>
    /// <param name="first">应先进入注意的主题。</param>
    /// <returns>两条线索的到期时刻相差一秒，均在十分钟之后才恢复意识。</returns>
    [Theory]
    [InlineData(569, "b")]
    [InlineData(571, "a")]
    public async Task CompareOverdueDeadlinesAcrossUnconsciousness(int arrival, string first)
    {
        await using var r = await Rig.Start(profile: Profile);
        await r.Send(Rig.Signal("旧线索。", score: 80, actionable: false));
        await r.Say((await r.Open()).Turn, "先等等");
        await r.Driver.ExecuteAsync(new("probe.span"), new { width = 0 });
        await r.At(arrival * TimeSpan.TicksPerSecond);
        await r.Send(Rig.Signal("新的弱线索。", "b", score: 10, actionable: false));
        Assert.Equal("Unconscious", Next(r).Cause);
        await r.At(12 * TimeSpan.TicksPerMinute);
        await r.Driver.ExecuteAsync(new("probe.span"), new { width = 4 });
        var opened = await r.Open();
        var selected = Assert.Single(r.LastFocus.Selected);
        Assert.Equal(first, selected.Topic);
        Assert.Equal("Overdue", selected.Priority);
        await r.Say(opened.Turn, "先等等");
        if (first == "a")
        {
            Assert.Equal("Reorient", Next(r).Cause);
            await r.At(Next(r).At!.Value);
            Assert.Contains("新的弱线索", (await r.Open()).Text);
        }
    }

    /// <summary>强烈感受压窄下一轮时，保留待确认的原机会，不能把确认改投同名新版。</summary>
    /// <param name="replace">是否在核对前换版。</param>
    /// <returns>原版仍在才能进入确认模式。仅提出解释绝不会执行。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClarificationHoldsTheActualSubjectOfTheQuestion(bool replace)
    {
        await using var r = await Rig.Start(semantic: true, profile: Profile with { Breadth = 2, Reactivity = 100 });
        await r.Send(Rig.Signal("强烈的感受。", score: 95, actionable: false) with { Tone = -90 });
        await r.Send(Rig.Signal("身旁的小事。", "b", score: 20));
        await r.Classify("想碰碰那个东西。", "now", 1);
        Assert.Equal("Proposed", r.Review.Stage);
        Assert.Equal(2, r.LastFocus.Width);
        if (replace) await r.Send(Rig.Signal("新版本。", "b", version: 2, score: 20));
        var question = await r.Open();
        Assert.Equal(1, r.LastFocus.Width);
        Assert.Equal(!replace, question.Verifying);
        if (!replace) Assert.Equal("b", Assert.Single(r.LastFocus.Selected).Topic);
        Assert.Equal(0, r.Count);
    }

    /// <summary>普通未选更新不修改冻结感觉，紧急新证据撤销旧轮。旧决定及其奖励不能沿用。</summary>
    /// <returns>同刻重排、原轮拒绝、焦点优先与无业务副作用。</returns>
    [Fact]
    public async Task UrgencyInvalidatesTheOldWindow()
    {
        await using var r = await Rig.Start(profile: Profile with { Persistence = 30 });
        await r.Send(Rig.Signal(score: 75));
        var first = await r.Open();
        await r.Send(Rig.Signal("未选内容。", "b", score: 25));
        Assert.Equal(first, r.Seen);
        await r.Send(Rig.Signal("突然的响动。", "c", score: 85, actionable: false));
        Assert.Equal(0, r.Seen.Turn);
        Assert.Equal(CallStatus.Rejected, await r.Say(first.Turn, "碰一下"));
        var second = await r.Open();
        Assert.Contains("突然的响动", second.Text);
        Assert.DoesNotContain("未选内容", second.Text);
        Assert.Equal("Urgent", Assert.Single(r.LastFocus.Selected).Priority);
        Assert.Equal(0, r.Count);
    }

    /// <summary>一次激烈感受只影响之后的可用注意，再强的动机也无法抵消失能。</summary>
    /// <param name="reactivity">角色情感反应强度。</param>
    /// <param name="width">预期下一轮注意宽度。</param>
    /// <returns>比较情绪前、情绪后、失去意识和自然恢复后的焦点。</returns>
    [Theory]
    [InlineData(100, 2)]
    [InlineData(0, 3)]
    public async Task EmotionCanNarrowButNeverGrantAwareness(int reactivity, int width)
    {
        await using var r = await Rig.Start(profile: Profile with { Reactivity = reactivity, Breadth = 3 });
        await r.Send(Rig.Signal(score: 96) with { Tone = -90 });
        var o = await r.Open();
        Assert.Equal(3, r.LastFocus.Width);
        Assert.Equal(reactivity == 0 ? 0 : -45, r.LastFocus.Feeling.Valence);
        await r.Say(o.Turn, "先等等");
        foreach (var id in new[] { "b", "c", "d" }) await r.Send(Rig.Signal("别的感觉。", id, actionable: false));
        var again = await r.Open();
        Assert.True(again.Turn > o.Turn);
        Assert.Equal(width, r.LastFocus.Width);
        Assert.Equal(width, r.LastFocus.Selected.Length);
        Assert.All(r.LastFocus.Selected, w => Assert.Equal(reactivity != 0, w.Emotion > 0));
        await r.Driver.ExecuteAsync(new("probe.span"), new { width = 0 });
        Assert.Equal("Unconscious", Next(r).Cause);
        Assert.Equal(0, (await r.Open()).Turn);
        await r.At(31 * TimeSpan.TicksPerMinute);
        await r.Driver.ExecuteAsync(new("probe.span"), new { width = 4 });
        await r.Open();
        Assert.Equal(3, r.LastFocus.Selected.Length);
        Assert.Equal(new Affect(0, 0, 0), r.LastFocus.Feeling);
    }

    /// <summary>明确计划只偏向确实绑定的当前首步，暂停或目标替换均可消除关联。</summary>
    /// <param name="replace">是否以同名但不同目标的新机会替换旧对象。</param>
    /// <returns>比较计划生效前后本人的选择依据，不自动发起活动。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheActiveBoundStepCanDrawAttention(bool replace)
    {
        var rhythm = new MindRhythm(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        await using var r = await Rig.Start(profile: Profile, rhythm: rhythm);
        await r.Send(Rig.Signal(score: 55));
        var o = await r.Open();
        async Task Edit(Observation view, ThoughtNote note)
        {
            const string text = "先等等";
            Assert.Equal(CallStatus.Committed, (await r.Driver.ExecuteAsync(new("lc.mind.stage_note"),
                new { turn = view.Turn, text, note })).Status);
            Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, text));
        }
        await Edit(o, new("", "start", "做一件事", ["碰一下"]));
        await r.At(2 * TimeSpan.TicksPerSecond);
        await r.Send(Rig.Signal("旁边的事。", "b", score: 50, actionable: false));
        var second = await r.Open();
        var preferred = Assert.Single(r.LastFocus.Selected);
        Assert.Equal("a", preferred.Topic);
        Assert.True(preferred.Commitment > 0);
        if (replace)
        {
            await r.Say(second.Turn, "先等等");
            await r.Send(Rig.Signal(version: 2, score: 82) with
                { Options = [new("use", "different", "碰一下")] });
        }
        else await Edit(second, new("", "pause", "", []));
        await r.At(4 * TimeSpan.TicksPerSecond);
        await r.Open();
        var current = Assert.Single(r.LastFocus.Selected);
        Assert.Equal(replace ? "a" : "b", current.Topic);
        Assert.Equal(0, current.Commitment);
        Assert.Equal(0, r.Count);
    }

    /// <summary>两个需要强度短暂交错时保留原主导方向，差距足够大后才改换重心。</summary>
    /// <returns>通过真实观察区分原始强度与焦点惯性。</returns>
    [Fact]
    public async Task LeadHasHysteresisAndCanChange()
    {
        var profile = new MindProfile([new("a", "独处片刻", 100, 60),
            new("b", "得到陪伴", 100, 57, TimeSpan.FromMinutes(10))], [], Persistence: 20);
        await using var r = await Rig.Start(profile: profile);
        foreach (var (version, seconds, expected) in new[] { (1, 0, "a"), (2, 30, "a"), (3, 120, "b") })
        {
            await r.At(seconds * TimeSpan.TicksPerSecond);
            await r.Send(Rig.Signal(version: version));
            var o = await r.Open();
            var m = r.LastFocus;
            Assert.Equal(expected, m.Lead);
            if (version == 2) Assert.True(m.Needs[1].Strength > m.Needs[0].Strength);
            if (version == 3) Assert.Contains("心思有些变化", m.Voice);
            await r.Say(o.Turn, "先等等");
        }
    }
}
