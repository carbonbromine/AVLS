// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：通过真实业务所有者和授权路径，复核可见收入、体感、耗时、实际达标与未完成的界限。
// ============================================================================

using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Conductor;
using Avls.Life.Mind;
using Avls.MindLab.Archive;
using Avls.MindLab;

namespace Avls.Life.Mind.Tests;

/// <summary>每组从新应用的初态开始。脚本只固定表态，不能替业务结算，也不能指定学习内容。</summary>
public sealed class ValueIntegrationTests
{
    private const long Minute = TimeSpan.TicksPerMinute;
    private sealed class Reply(string first) : ICharacter
    {
        private int _index;

        /// <summary>第一轮回答给定原话，此后保持等待，便于区分由本人和环境导致的变化。</summary>
        /// <param name="experience">个人可读叙述。</param>
        /// <param name="cancellation">会话独占的取消信号。</param>
        /// <returns>本轮的一句自然语言。</returns>
        public Task<string> DecideAsync(string experience, CancellationToken cancellation) =>
            Task.FromResult(_index++ == 0 ? first : "先等等");
    }

    private static async Task<Rig> Build(Job[]? jobs = null, int awake = 0, int dry = 0,
        RecordedProfile? profile = null, bool reverse = false)
    {
        var app = LifeAssembly.Build(dry, awake, jobs: jobs, reverse: reverse, profile: profile ?? LifeAssembly.Intentional);
        await app.StartAsync();
        await LifeAssembly.OrientAsync(app);
        return new Rig(app);
    }

    private static Accounts Wallet(Rig r) => r.Driver.Query(new("commerce.audit")).Result.ReadAs<Accounts>();
    private static PersonalGoal Savings(Rig r) => r.Agenda.Goals.Single(g => g.Need == "security");

    /// <summary>工资为唯一自变量，工作同为五分钟。总预计次数、近期步骤和实际缓解分别计量。</summary>
    /// <param name="fen">转账金额，以分为单位。</param>
    /// <param name="times">达标预计还需成功几次。</param>
    /// <param name="relief">扣减的内在压力。</param>
    /// <param name="gap">收到余额信息后的差额。</param>
    /// <returns>完整检查工作开始、完成前一刻、刚收到结果以及看清余额后的状态。</returns>
    [Theory]
    [InlineData(100, 24, 2, 2300)]
    [InlineData(1200, 2, 35, 1200)]
    [InlineData(2400, 1, 69, 0)]
    [InlineData(3000, 1, 69, 0)]
    public async Task SameActionDifferentProceeds(int fen, int times, int relief, int gap)
    {
        await using var r = await Build([new("copy", "文字校对", "校对", 0, 3, 5, fen)]);
        var start = r.App.Now;
        await using var session = new MindSession(r.App, new Reply("做一份文字校对"));
        Assert.Equal(LifeStop.Horizon, (await session.RunUntilAsync(start)).Stop);
        Assert.Equal(times, Assert.Single(r.Valuation.Choices).Repetitions);
        Assert.Equal(Math.Min(6, times), r.Agenda.Steps.Length);
        Assert.Equal(fen, Assert.Single(r.Valuation.Choices).Delta);
        var due = start + TimeSpan.FromMinutes(5);
        Assert.Equal(LifeStop.Horizon, (await session.RunUntilAsync(due - TimeSpan.FromTicks(1))).Stop);
        Assert.Empty(Wallet(r).Recent);
        Assert.Empty(r.Purpose.Experience);
        Assert.Null(r.Valuation.Received);
        var ended = await session.RunUntilAsync(due);
        Assert.Equal(LifeStop.Horizon, ended.Stop);
        Assert.Equal(fen, Wallet(r).Balance);
        Assert.Equal(10000 - fen, Wallet(r).Treasury);
        Assert.Equal(1, Savings(r).Progress);
        Assert.Equal(relief, r.Agenda.Update!.Relief);
        var paid = r.Valuation.Received!;
        Assert.Equal(fen, paid.Delta);
        Assert.Equal(fen, paid.Expected);
        Assert.Equal(5 * Minute, paid.EffortTicks);
        Assert.Equal(relief, paid.Relief);
        Assert.Equal(0, paid.Surprise);
        Assert.Equal(1, paid.FromTurn);
        Assert.Equal(1, Assert.Single(r.Purpose.Experience).Successes);
        // 若刚才只收到个人报告，余额仍待注意。直到本人真正注意到对应版本才能宣告达标。
        if (Assert.Single(r.Valuation.Readings).State == "Unknown")
        {
            Assert.NotEqual("Achieved", Savings(r).Status);
            var later = await session.RunUntilAsync(due + TimeSpan.FromSeconds(32));
            Assert.Equal(LifeStop.Horizon, later.Stop);
            Assert.Null(r.Valuation.Received);
            Assert.Contains(later.Events, e => e.Decision?.Experience.Contains("已经达到了") == true);
        }
        Assert.Equal(gap, Assert.Single(r.Valuation.Readings).Remaining);
        Assert.Equal(gap == 0, Savings(r).Status == "Achieved");
        Assert.Single(Wallet(r).Recent);
        Assert.Equal(1, Assert.Single(r.Purpose.Experience).Successes);
    }

    /// <summary>把同一计量接口交给身体，目标方向相反。短休是否真的改善疲劳由身体的最终状态决定。</summary>
    /// <param name="awake">开始时的清醒分钟数。</param>
    /// <param name="improved">休息后是否真的不再疲惫。</param>
    /// <returns>未减轻时仍算付出了时间且操作完成，但没有达标或虚构缓解。</returns>
    [Theory]
    [InlineData(120, true)]
    [InlineData(199, true)]
    [InlineData(200, false)]
    [InlineData(215, false)]
    public async Task SameContractForAFallingMeasure(int awake, bool improved)
    {
        var p = new RecordedProfile([new("rested", "恢复精神", 100, 80)],
            [new("rested", "body", "feeling", 100, "rest")], Planning: new(),
            Criteria: [new("rested", "body", "feeling", "tired", "疲惫程度", "级", 1, 0)]);
        await using var r = await Build(awake: awake, profile: p);
        var turn = await r.Open();
        Assert.Equal(1L, Assert.Single(r.Valuation.Choices).Repetitions);
        Assert.Equal(CallStatus.Committed, await r.Say(turn.Turn, "休息一会儿"));
        await r.At(r.App.Now.Ticks + 10 * Minute);
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
        Assert.Empty(r.Purpose.Experience);
        await r.Open();
        var gain = r.Valuation.Received!;
        Assert.Equal(-1L, gain.Expected);
        Assert.Equal(improved ? -1 : 0, gain.Delta);
        Assert.Equal(10 * Minute, gain.EffortTicks);
        Assert.Equal(improved ? 70 : 0, gain.Relief);
        Assert.Equal(improved ? 0 : -100, gain.Surprise);
        Assert.Equal(improved ? "Achieved" : "Waiting", Assert.Single(r.Agenda.Goals).Status);
        Assert.Equal(75, Assert.Single(r.Purpose.Experience).Confidence);
        Assert.Equal(improved ? 28 : 0, Assert.Single(r.Purpose.Experience).Habit);
        Assert.Empty(r.Agenda.Steps);
    }

    /// <summary>不同职位同等时长，只交换报酬。收益改变建议，角色仍可以明确选择另一份工作。</summary>
    /// <param name="reverse">交换相对收益与安装顺序。</param>
    /// <returns>只有实际承担的工作改变账本和个人估计。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompetingOffersCannotOverrideActualChoice(bool reverse)
    {
        Job[] jobs = [new("alpha", "初稿整理", "编辑", 0, 3, 4, reverse ? 1900 : 300),
            new("beta", "条目复核", "编辑", 0, 3, 4, reverse ? 300 : 1900)];
        await using var r = await Build(jobs, reverse: reverse);
        var turn = await r.Open();
        Assert.Equal(2, r.Valuation.Choices.Length);
        Assert.Equal("做一份" + jobs[reverse ? 0 : 1].Title, r.Agenda.Steps[0]);
        var chosen = jobs[reverse ? 1 : 0];
        Assert.Equal(CallStatus.Committed, await r.Say(turn.Turn, "做一份" + chosen.Title));
        await r.At(r.App.Now.Ticks + 4 * Minute);
        await r.Reconcile();
        await r.Open();
        Assert.Equal(300, r.Valuation.Received!.Delta);
        Assert.Equal(300L, r.Valuation.Received.Expected);
        Assert.Equal(300, Wallet(r).Balance);
        Assert.Equal(chosen.Id, Assert.Single(Wallet(r).Recent).Job);
        Assert.Equal("做一份" + chosen.Title, Assert.Single(r.Purpose.Experience).Phrase);
        Assert.Equal(1, Savings(r).Progress);
    }

    /// <summary>同一份估算公告下改变结算底数。第一次选择前不允许从结构或叙述猜出隐藏值。</summary>
    /// <param name="settled">仅由账本持有的单次结算额。</param>
    /// <param name="next">亲自收到结果后重新比较得出的建议。</param>
    /// <returns>低于预估时调整下一步，不降低对已经完成过这项工作的把握。</returns>
    [Theory]
    [InlineData(300, "做一份条目复核")]
    [InlineData(1800, "做一份初稿整理")]
    public async Task EstimatedIsNotSettled(int settled, string next)
    {
        Job[] jobs = [new("alpha", "初稿整理", "编辑", 0, 3, 5, settled, EstimatedPayFen: 1800),
            new("beta", "条目复核", "编辑", 0, 3, 5, 1200)];
        // 只比较同一需要下的两条路线，防止压力降低后别的心愿接手计划。
        var profile = LifeAssembly.Intentional;
        await using var r = await Build(jobs, profile: profile with
        {
            Needs = profile.Needs.Where(n => n.Key == "security").ToArray(),
            Links = profile.Links.Where(l => l.Need == "security").ToArray()
        });
        var initial = await r.Open();
        Assert.Contains("每份预估18.00元", initial.Text);
        Assert.DoesNotContain("3.00元", initial.Text);
        Assert.Equal("做一份初稿整理", r.Agenda.Steps[0]);
        Assert.Equal(1800, r.Valuation.Choices.Single(c => c.Phrase == r.Agenda.Steps[0]).Delta);
        Assert.Equal(CallStatus.Committed, await r.Say(initial.Turn, "做一份初稿整理"));
        await r.At(r.App.Now.Ticks + 5 * Minute);
        await r.Reconcile();
        await r.Open();
        var receipt = r.Valuation.Received!;
        Assert.Equal(1800L, receipt.Expected);
        Assert.Equal(settled, receipt.Delta);
        Assert.Equal(settled, Wallet(r).Balance);
        Assert.Equal(settled, receipt.LearnedDelta);
        Assert.Equal(75, Assert.Single(r.Purpose.Experience).Confidence);
        if (Assert.Single(r.Valuation.Readings).State == "Unknown")
        {
            await r.Say(r.Seen.Turn, "先等等");
            await r.At(r.App.Now.Ticks + TimeSpan.TicksPerSecond * 32);
            await r.Open();
        }
        Assert.Equal("security", r.Agenda.Focus);
        Assert.Equal(next, r.Valuation.Choices.MaxBy(c => c.Net)!.Phrase);
        Assert.NotEmpty(r.Agenda.Steps);
        Assert.Equal(next, r.Agenda.Steps[0]);
        Assert.Equal(2400 - settled, Assert.Single(r.Valuation.Readings).Remaining);
    }

    /// <summary>两项追求同时成立时，跨量纲比较能补上的差距。机会只影响优先度，不能创造需要。</summary>
    /// <param name="fen">五分钟的预估收入。</param>
    /// <param name="fatigue">对恢复精神的个人压力。</param>
    /// <param name="focus">主导追求。</param>
    /// <returns>个人压力接近时由相对机会改变焦点，压力悬殊时保留强烈动机。</returns>
    [Theory]
    [InlineData(100, 80, "comfort")]
    [InlineData(2400, 80, "security")]
    [InlineData(2400, 100, "comfort")]
    public async Task CompareDifferentUnitsAfterFormation(int fen, int fatigue, string focus)
    {
        var p = new RecordedProfile([new("security", "留下积蓄", 100, 80), new("comfort", "恢复精神", 100, fatigue)],
            [new("security", "commerce", "desk", 100, "work"), new("comfort", "body", "feeling", 100, "rest")],
            Reactivity: 0, Planning: new(), Criteria: [LifeAssembly.Intentional.Criteria![0],
                new("comfort", "body", "feeling", "tired", "疲倦程度", "级", 1, 0, TimeWeight: 100)]);
        await using var r = await Build([new("alpha", "初稿整理", "编辑", 0, 3, 5, fen)], awake: 120, profile: p);
        await r.Open();
        Assert.Equal(2, r.Valuation.Choices.Length);
        Assert.All(r.Valuation.Readings, g => Assert.Equal("Short", g.State));
        Assert.Equal(2, r.Agenda.Goals.Length);
        Assert.Equal(focus, r.Agenda.Focus);
        Assert.Equal(focus, r.Agenda.Goals.MaxBy(g => g.Score)!.Need);
        Assert.Equal(0, Wallet(r).Balance);
        Assert.Empty(r.Purpose.Experience);
    }

    /// <summary>没有工作资格时只考虑准备，学习不获得工资，也不算零收益劳动。</summary>
    /// <returns>真实结算后新的报价才可进入规划。</returns>
    [Fact]
    public async Task PreparationIsNotPaidWork()
    {
        await using var r = await Build();
        var turn = await r.Open();
        Assert.Equal("Prepare", r.Agenda.Route);
        Assert.Empty(r.Valuation.Choices);
        Assert.Equal(CallStatus.Committed, await r.Say(turn.Turn, "练习校对"));
        await r.At(r.App.Now.Ticks + 3 * Minute);
        await r.Reconcile();
        await r.Open();
        Assert.Null(r.Valuation.Received);
        Assert.Equal(0, Wallet(r).Balance);
        Assert.Equal(1, Assert.Single(Wallet(r).Skills).Level);
        Assert.Equal(2L, Assert.Single(r.Valuation.Choices).Repetitions);
        Assert.Equal(0, Assert.Single(r.Valuation.Choices).Samples);
        Assert.Equal("Short", Assert.Single(r.Valuation.Readings).State);
    }
}
