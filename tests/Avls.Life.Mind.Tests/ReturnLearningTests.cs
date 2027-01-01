// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：保持实际可用的做法不变，分别改变数量、时间、掌握程度与结算证据，核对真实选择和收益预期。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind;
using static Avls.Life.Mind.Tests.ScaleRig;

namespace Avls.Life.Mind.Tests;

/// <summary>在可辨认、真正做过且确有结果的前提下学习价值，不让成功次数替代收益。</summary>
public sealed class ReturnLearningTests
{
    /// <summary>已知数量越高未必越值得选。只需少量即可达标时，额外产量不抵扣时间。</summary>
    /// <param name="current">初始数量。</param>
    /// <param name="slow">较高预计收益需要的分钟数。</param>
    /// <param name="weight">角色对时间投入的敏感度。</param>
    /// <param name="answer">预计领先的可见短语。</param>
    /// <returns>交换选项枚举顺序后选择保持一致。</returns>
    [Theory]
    [InlineData(0, 10, 24, "沿甲路")]
    [InlineData(0, 120, 100, "沿乙路")]
    [InlineData(0, 120, 0, "沿甲路")]
    [InlineData(90, 120, 24, "沿乙路")]
    public async Task BenefitDependsOnGapAndTime(int current, int slow, int weight, string answer)
    {
        foreach (bool reverse in new[] { false, true })
        {
            await using var r = await Start(Profile with { Criteria = [Rule with { TimeWeight = weight }] }, reverse: reverse);
            Possibility[] options = [Act(amount: 90, effort: slow * Minute), Act("try", 25, Minute)];
            if (reverse) Array.Reverse(options);
            Assert.True(await r.Send(See(1, current, choices: options)));
            await r.Open();
            Assert.Equal(answer, r.Agenda.Steps[0]);
            Assert.Equal(2, r.Valuation.Choices.Length);
            Assert.All(r.Valuation.Choices, q => Assert.Equal(50, q.Confidence));
            Assert.Equal(answer, r.Valuation.Choices.MaxBy(v => v.Net)!.Phrase);
            Assert.Equal(0, r.Count);
        }
    }

    /// <summary>做成了也可能失望。名义收益高的办法一旦兑现不足，能够在相同条件下改选别的办法。</summary>
    /// <param name="actual">实际从零增长的数量。</param>
    /// <param name="next">复盘后仍可由本人覆盖的首选。</param>
    /// <returns>核对失望、意外、行动可靠性和按真实收益修正后的新建议。</returns>
    [Theory]
    [InlineData(0, "沿乙路")]
    [InlineData(5, "沿乙路")]
    [InlineData(65, "沿甲路")]
    [InlineData(80, "沿甲路")]
    public async Task RepriceOnActualReturn(int actual, string next)
    {
        await using var r = await Start(Profile with { Reactivity = 100 });
        Possibility[] options = [Act(amount: 65), Act("try", 45)];
        Assert.True(await r.Send(See(1, 0, choices: options)));
        await r.Open();
        Assert.Equal("沿甲路", r.Agenda.Steps[0]);
        var key = await Attempt(r, 0);
        await Settle(r, See(2, actual, key, options));
        var paid = r.Valuation.Received!;
        Assert.Equal(65L, paid.Expected);
        Assert.Equal(actual, paid.Delta);
        Assert.Equal(actual - 65, paid.Surprise);
        Assert.Equal(70 * actual / 100, paid.Relief);
        var learned = Assert.Single(r.Valuation.Choices, x => x.Phrase == "沿甲路");
        Assert.Equal(75, learned.Confidence);
        Assert.Equal(1, learned.Samples);
        Assert.Equal(actual, learned.Delta);
        Assert.Equal(0, Assert.Single(r.Valuation.Choices, x => x.Phrase == "沿乙路").Samples);
        Assert.Equal(next, r.Agenda.Steps[0]);
        Assert.Contains("按亲身经历看", r.Seen.Text);
        Assert.Contains("“沿乙路”可能让水平增加45格", r.Seen.Text);
        Assert.DoesNotContain("origin", r.Seen.Text);
        Assert.DoesNotContain("Confidence", r.Seen.Text);
        Assert.Equal(actual == 0 ? 0 : 28, Assert.Single(r.Purpose.Experience).Habit);
        Assert.Equal(actual < 65, r.LastFocus.Feeling.Valence < 0);
        Assert.Equal(1, r.Count);
    }

    /// <summary>单次机会不足以达标时不能推导出未来还能再做几次。</summary>
    /// <returns>本人仍有尝试的机会，也能看到成本与可能的进展。</returns>
    [Fact]
    public async Task OneOffCannotImplyFutureAttempts()
    {
        await using var r = await Start();
        Assert.True(await r.Send(See(1, 0, choices: [Act(amount: 20, effort: Minute * 5, repeatable: false)])));
        var view = await r.Open();
        Assert.Single(r.Agenda.Steps);
        Assert.Null(Assert.Single(r.Valuation.Choices).Repetitions);
        Assert.Contains("增加20格", view.Text);
        Assert.Contains("约5分钟", view.Text);
        Assert.DoesNotContain("成功约5次", view.Text);
        Assert.DoesNotContain("已经达到了", view.Text);
    }

    /// <summary>报价、历史投入与真实成本分别影响判断。久未印证的经验衰退到新条件下的初始预期。</summary>
    /// <returns>旧报价改变或经历过期时不沿用过时的偏差，不能靠重读续期。</returns>
    [Fact]
    public async Task EffortTermsAndAge()
    {
        await using var r = await Start(Profile with { Criteria = [Rule with { TimeWeight = 100 }],
            Planning = new(MemoryDays: 2) });
        Possibility[] options = [Act(amount: 55, effort: Minute), Act("try", 35, 2 * Minute)];
        Assert.True(await r.Send(See(1, 0, choices: options)));
        await r.Open();
        Assert.Equal("沿甲路", r.Agenda.Steps[0]);
        var proof = await Attempt(r, 0);
        await r.At(90 * Minute);
        await Settle(r, See(2, 40, proof with { EffortTicks = 90 * Minute }, options));
        var q = r.Valuation.Choices.Single(x => x.Phrase == "沿甲路");
        Assert.Equal(90 * Minute, q.EffortTicks);
        Assert.Equal(75, q.Cost);
        Assert.Equal("沿乙路", r.Agenda.Steps[0]);
        Assert.True(await r.Send(See(3, 40, choices: [Act(amount: 15, effort: 10 * Minute)])));
        await r.Open();
        var revised = Assert.Single(r.Valuation.Choices);
        Assert.Equal(0, revised.Samples);
        Assert.Equal(15L, revised.Delta);
        Assert.Equal(10 * Minute, revised.EffortTicks);
        await r.At(90 * Minute + TimeSpan.TicksPerDay);
        Assert.True(await r.Send(See(4, 40, choices: options)));
        await r.Open();
        var fading = r.Valuation.Choices.Single(x => x.Phrase == "沿甲路");
        Assert.InRange(fading.Delta!.Value, 47, 48);
        Assert.Equal(455 * Minute / 10, fading.EffortTicks);
        await r.At(90 * Minute + 2 * TimeSpan.TicksPerDay);
        await r.Open();
        var forgotten = r.Valuation.Choices.Single(x => x.Phrase == "沿甲路");
        Assert.Equal(0, forgotten.Samples);
        Assert.Equal(55L, forgotten.Delta);
        Assert.Equal(50, forgotten.Confidence);
        Assert.Equal(Minute, forgotten.EffortTicks);
    }

    /// <summary>预告和实收相差最小单位时，过一刻度不能让整次经验归零。</summary>
    /// <param name="unit">二值变化或带小数位的整数量。</param>
    /// <param name="actual">实际收到的数量。</param>
    /// <returns>在刚收到和过十一秒后看到同一数量，达到记忆期限后只保留公告。</returns>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(1800, 300)]
    public async Task FadeStartsAtObservedValue(int unit, int actual)
    {
        await using var r = await Start(Profile with { Planning = new(MemoryDays: 2),
            Criteria = [Rule with { Target = unit }] });
        Possibility[] options = [Act(amount: unit)];
        Assert.True(await r.Send(See(1, 0, choices: options)));
        await r.Open();
        await Settle(r, See(2, actual, await Attempt(r, 0), options));
        var original = Assert.Single(r.Valuation.Choices);
        Assert.Equal(actual, original.Delta);
        int version = 2;
        foreach (long elapsed in new[] { 1L, 11 * TimeSpan.TicksPerSecond })
        {
            await r.At(elapsed);
            Assert.True(await r.Send(See(++version, actual, choices: options)));
            await r.Open();
            var choice = Assert.Single(r.Valuation.Choices);
            Assert.Equal(actual, choice.Delta);
            Assert.Equal(original.Risk, choice.Risk);
            if (actual == 0) Assert.Empty(r.Agenda.Steps);
        }
        await r.At(2 * TimeSpan.TicksPerDay);
        await r.Open();
        Assert.Equal(unit, Assert.Single(r.Valuation.Choices).Delta);
        Assert.Equal(0, Assert.Single(r.Valuation.Choices).Samples);
    }

    /// <summary>观察足够久后可重新试探零改善的办法，不掩盖已知的损失，也不挤掉其他可行做法。</summary>
    /// <param name="alternative">是否另有办法可以取得进展。</param>
    /// <returns>试探仍以零收益为先验，真正重试前没有新样本或新成功。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReassessWithoutForgetting(bool alternative)
    {
        await using var r = await Start(Profile with { Planning = new(ReviewMinutes: 5),
            Criteria = [Rule with { Target = 1 }] });
        var same = Act(amount: 1);
        Assert.True(await r.Send(See(1, 0, choices: [same])));
        await r.Open();
        await Settle(r, See(2, 0, await Attempt(r, 0), [same]));
        Assert.Equal("RetryLater", r.Agenda.Route);
        await r.At(5 * Minute - 1);
        Assert.True(await r.Send(See(3, 0, choices: [same])));
        await r.Open();
        Assert.Empty(r.Agenda.Steps);
        await r.At(5 * Minute);
        Assert.True(await r.Send(See(4, 0, choices: alternative ? [same, Act("try", 1)] : [same])));
        var reviewed = await r.Open();
        Assert.Equal(alternative ? "Direct" : "Recheck", r.Agenda.Route);
        Assert.Equal(alternative ? "沿乙路" : "沿甲路", Assert.Single(r.Agenda.Steps));
        Assert.Equal(0, r.Valuation.Choices.Single(q => q.Phrase == same.Phrase).Delta);
        Assert.Equal(1, Assert.Single(r.Purpose.Experience).Attempts);
        Assert.Equal(1, r.Count);
        if (alternative) return;
        Assert.Contains("再试一次", reviewed.Text);
        await Settle(r, See(5, 1, await Attempt(r, 0), [same]));
        Assert.Equal(0L, r.Valuation.Received!.Expected);
        Assert.Equal(1L, r.Valuation.Received.LearnedDelta);
        Assert.Equal("Achieved", Assert.Single(r.Agenda.Goals).Status);
        Assert.Equal(2, r.Count);
    }

    /// <summary>没有预告时可以从本人首次结算开始学习。再次兑现形成平滑估计，历史不能自行授权。</summary>
    /// <returns>变化样本不依赖报价，第二笔沿用本人当时的先验。</returns>
    [Fact]
    public async Task NoQuoteStillAllowsLearning()
    {
        await using var r = await Start();
        Possibility[] actions = [Act(amount: null)];
        Assert.True(await r.Send(See(1, 0, choices: actions)));
        await r.Open();
        Assert.Null(Assert.Single(r.Valuation.Choices).Delta);
        Assert.Single(r.Agenda.Steps);
        await Settle(r, See(2, 10, await Attempt(r, 0), actions));
        Assert.Null(r.Valuation.Received!.Expected);
        Assert.Equal(9L, Assert.Single(r.Valuation.Choices).Repetitions);
        Assert.Equal(6, r.Agenda.Steps.Length);
        await Settle(r, See(3, 40, await Attempt(r, 10), actions));
        Assert.Equal(10L, r.Valuation.Received!.Expected);
        Assert.Equal(20L, Assert.Single(r.Valuation.Choices).Delta);
        Assert.Equal(3, r.Agenda.Steps.Length);
        Assert.True(await r.Send(See(4, 40, choices: [])));
        await r.Open();
        Assert.Empty(r.Agenda.Steps);
        Assert.Empty(r.Valuation.Choices);
        Assert.Equal(2, r.Count);
    }

    /// <summary>估计变差导致的改选不能成为强制执行。即便仍选旧办法，逆向实际变化也须保留。</summary>
    /// <returns>一次真实损失带来更强压力，做法仍得到操作成功的事实。</returns>
    [Fact]
    public async Task SignedLossAndNoRewardBeyondGoal()
    {
        await using var r = await Start();
        Assert.True(await r.Send(See(1, 40)));
        await r.Open();
        await Settle(r, See(2, 0, await Attempt(r, 40)));
        Assert.Equal(-40, r.Valuation.Received!.Delta);
        Assert.Equal(-10, r.Valuation.Received.Relief);
        Assert.Equal(100, Assert.Single(r.LastFocus.Needs).Internal);
        Assert.Equal("Succeeded", r.Agenda.Update!.Kind);
        Assert.Empty(r.Agenda.Steps);
        Assert.Equal("RetryLater", r.Agenda.Route);
        await Settle(r, See(3, 125, await Attempt(r, 0)));
        Assert.Equal(70, r.Valuation.Received!.Relief);
        Assert.Equal(30, Assert.Single(r.LastFocus.Needs).Internal);
        Assert.Equal("Achieved", Assert.Single(r.Agenda.Goals).Status);
        await Settle(r, See(4, 145, await Attempt(r, 125)));
        Assert.Equal(0, r.Valuation.Received!.Relief);
        Assert.Equal(2, Assert.Single(r.Agenda.Goals).Progress);
        Assert.Equal(3, Assert.Single(r.Purpose.Experience).Successes);
    }

    /// <summary>同一句话指向两个对象时不能按报价替角色消歧，也不能为新对象沿用旧收益。</summary>
    /// <returns>旧方法有经验，新对象没有相同预期。</returns>
    [Fact]
    public async Task DuplicateOrChangedObject()
    {
        await using var r = await Start();
        Assert.True(await r.Send(See(1, 0)));
        await r.Open();
        var other = Act(amount: 99) with { Target = "unfamiliar" };
        await Settle(r, See(2, 5, await Attempt(r, 0), [Act(), other]));
        Assert.Empty(r.Valuation.Choices);
        Assert.Empty(r.Agenda.Steps);
        Assert.True(await r.Send(See(3, 5, choices: [other])));
        await r.Open();
        var next = Assert.Single(r.Valuation.Choices);
        Assert.Equal(0, next.Samples);
        Assert.Equal(50, next.Confidence);
        Assert.Equal(99L, next.Delta);
    }

    /// <summary>本人知道以前能得到多少，却暂时看不到当前缺口时，不能把缺失的比较量当成零效益。</summary>
    /// <returns>对方目标的优先度与没有可比较路线时一致，原估计依然存在。</returns>
    [Fact]
    public async Task LearnedQuantityCannotReplaceUnknownGap()
    {
        var profile = Profile with
        {
            Needs = [.. Profile.Needs, new("other", "另外的追求", 100, 80)],
            Links = [.. Profile.Links, new("other", "probe", "b", 100, "try")],
            Criteria = [Rule, new("other", "probe", "b", "scale2", "完成量", "份", 0, 10)]
        };
        await using var r = await Rig.Start(profile: profile, keys: ["use", "try"], metric: "level", secondMetric: "scale2");
        Assert.True(await r.Send(new("b", 1, "另一项从头开始。", 55, 10 * Minute,
            [Act("try", 10, Minute)], Measure: new("scale2", 0))));
        await r.Open();
        int unadjusted = r.Agenda.Goals.Single(g => g.Need == "other").Score;
        var method = Act(amount: 10, effort: Minute);
        // 新主题必须先真正进入注意，弱刺激不能撤掉刚刚读过的窗口。
        Assert.True(await r.Send(See(1, 0, choices: [method]) with { Salience = 90 }));
        await r.Open();
        var proof = await Attempt(r, 0);
        await r.At(Minute);
        await Settle(r, See(2, 10, proof with { EffortTicks = Minute }, [method]));
        Assert.True(r.Agenda.Goals.Single(g => g.Need == "other").Score > unadjusted);
        Assert.True(await r.Send(See(3, 10) with { Text = "现在看不清。", Measure = null, Options = [Act(amount: null)] }));
        await r.Open();
        Assert.Equal("Unknown", r.Valuation.Readings.Single(q => q.Need == "progress").State);
        var retained = r.Valuation.Choices.Single(q => q.Need == "progress");
        Assert.Equal(10L, retained.Delta);
        Assert.Null(retained.Repetitions);
        Assert.Equal(unadjusted, r.Agenda.Goals.Single(g => g.Need == "other").Score);
    }

    /// <summary>三十二项长短语的实际收益共用经验容量，被淘汰的方法不能从另一个表找回旧估计。</summary>
    /// <returns>旧方法重新出现时保持中性，最近的一项仍然有自己的收益与实际投入。</returns>
    [Fact]
    public async Task LearnedReturnsLeaveWithTheirOwnLesson()
    {
        await using var r = await Start();
        static Possibility Method(int i) =>
            Act(amount: 10, effort: Minute, phrase: new string('甲', 38) + i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture));
        int revision = 0;
        for (int i = 1; i <= 33; i++)
        {
            var item = Method(i);
            Assert.True(await r.Send(See(++revision, i - 1, choices: [item])));
            var seen = await r.Open();
            Assert.Equal(CallStatus.Committed, await r.Say(seen.Turn, item.Phrase));
            await r.At(r.App.Now.Ticks + Minute);
            var proof = new PersonalChange(r.Operation, "use", "origin", i - 1, Minute);
            await Settle(r, See(++revision, i, proof, [item]));
            Assert.Equal(1L, r.Valuation.Received!.Delta);
        }
        Assert.Equal(32, r.Purpose.Experience.Length);
        Assert.True(await r.Send(See(++revision, 33, choices: [Method(1)])));
        await r.Open();
        Assert.Equal(0, Assert.Single(r.Valuation.Choices).Samples);
        Assert.Equal(10, Assert.Single(r.Valuation.Choices).Delta);
        Assert.True(await r.Send(See(++revision, 33, choices: [Method(33)])));
        await r.Open();
        Assert.Equal(1, Assert.Single(r.Valuation.Choices).Samples);
        Assert.Equal(1, Assert.Single(r.Valuation.Choices).Delta);
    }
}
