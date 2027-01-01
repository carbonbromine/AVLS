// ============================================================================
// 模块分层：Tests - Avls.Life.Mind.Tests
// 文件职责：验证并发解释的提交次序、失败接续和单一选择对他人的影响。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.MindLab;
using static Avls.Life.Mind.Tests.CommunityRig;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.RosterRig;

namespace Avls.Life.Mind.Tests;

/// <summary>通过独立服务的完成信号交换时序。固定输入比较完整账本，只改变一个人的选择比较因果。</summary>
public sealed class CommunityDecisionTests
{
    private sealed class Speaker(string words) : ICharacter
    {
        internal int Calls { get; private set; }

        /// <summary>在测试中固定一次输入，重接未完成的语义解释时不应再次调用。</summary>
        public Task<string> DecideAsync(string experience, CancellationToken cancellation)
        {
            Calls++;
            return Task.FromResult(words);
        }
    }

    private sealed class Gate(bool fail) : IMeaningInterpreter
    {
        internal TaskCompletionSource Arrived { get; } = NewSignal();
        internal TaskCompletionSource Open { get; } = NewSignal();
        internal TaskCompletionSource Returned { get; } = NewSignal();
        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>只在当前窗口内匹配原选项。失败分支模拟服务给出了无法执行的序号。</summary>
        public async Task<Meaning> InterpretAsync(MeaningInput input, CancellationToken cancellation)
        {
            int index = Array.FindIndex(input.Options, p => p.Phrase == Work);
            Assert.True(index >= 0);
            Arrived.TrySetResult();
            await Open.Task.WaitAsync(cancellation);
            Returned.TrySetResult();
            return new("now", fail ? 0 : index + 1);
        }
    }

    private static async Task<string> Race(bool reverse, bool simultaneous)
    {
        var seed = Seed(people: [Person("a"), Person("b"), Person("c")], order: 1);
        await using var app = await OpenWorld(seed, reverse, semantic: true);
        var gates = seed.People.Select(_ => new Gate(false)).ToArray();
        var sessions = seed.People.Select((p, i) =>
            new MindSession(app, new Speaker(Work), gates[i], scope: p.Scope())).ToArray();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            var run = MindSession.RunTogetherAsync(reverse ? sessions.Reverse() : sessions,
                app.Now + TimeSpan.FromMinutes(5), 1, cancellation: deadline.Token);
            await Task.WhenAll(gates.Select(g => g.Arrived.Task)).WaitAsync(deadline.Token);
            // 三个解释服务必须能重叠，任一解释等待中都不能向前推进世界。
            if (simultaneous)
            {
                foreach (var gate in gates) gate.Open.SetResult();
            }
            else
            {
                foreach (var gate in reverse ? gates.Reverse() : gates)
                {
                    Assert.Equal(Nine, app.Now.Ticks);
                    gate.Open.SetResult();
                    await gate.Returned.Task.WaitAsync(deadline.Token);
                }
            }
            var result = await run;
            Assert.Equal(LifeStop.TurnLimit, result.Stop);
            Assert.Equal(3, result.Turns);
            Assert.Equal(["Denied", "Held", "Denied"], Firm(app).Applicants.Select(x => x.Claim.Phase));
            return JsonSerializer.Serialize(new { result, cash = Firm(app), supplies = Square(app), app.Revision });
        }
        finally
        {
            await deadline.CancelAsync();
            foreach (var session in sessions) await session.DisposeAsync();
        }
    }

    /// <summary>依次、反向和同刻返回三次，表态、每一步预算、版本、时间与公共快照都相等。</summary>
    [Fact]
    public async Task ReversedOrSimultaneousInterpretationsReproduceSteps()
    {
        var expected = await Race(false, false);
        Assert.Equal(expected, await Race(true, false));
        Assert.Equal(expected, await Race(true, true));
    }

    /// <summary>两份解释遇错只重试解释。中间成员原申请有效，不重投或提前领薪。</summary>
    [Fact]
    public async Task RetryOnlyUnsettledInterpretations()
    {
        var seed = Seed(people: [Person("a"), Person("b"), Person("c")]);
        await using var app = await OpenWorld(seed, semantic: true);
        var speakers = seed.People.Select(_ => new Speaker(Work)).ToArray();
        var target = app.Now + TimeSpan.FromMinutes(4);
        async Task<CommunityRun> Segment(bool fail)
        {
            var sessions = seed.People.Select((p, i) =>
            {
                var gate = new Gate(fail && i != 1);
                gate.Open.SetResult();
                return new MindSession(app, speakers[i], gate, scope: p.Scope());
            }).ToArray();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try { return await MindSession.RunTogetherAsync(sessions, target, 1, cancellation: stop.Token); }
            finally
            {
                await stop.CancelAsync();
                foreach (var session in sessions) await session.DisposeAsync();
            }
        }

        var failed = await Segment(true);
        Assert.Equal(LifeStop.Incomplete, failed.Stop);
        Assert.Equal(["InvalidMeaning", "Committed", "InvalidMeaning"],
            failed.Events.Select(e => e.Event.Decision?.Status));
        Assert.Equal(Nine, app.Now.Ticks);
        Assert.Equal(0, Firm(app).Reserved);
        var resumed = await Segment(false);
        Assert.Equal(LifeStop.TurnLimit, resumed.Stop);
        Assert.Equal(["a", "c"], resumed.Events.Where(e => e.Event.Decision is not null).Select(e => e.Member));
        Assert.All(speakers, s => Assert.Equal(1, s.Calls));
        Assert.Equal(["Held", "Denied", "Denied"], Firm(app).Applicants.Select(x => x.Claim.Phase));
        Assert.Equal(1300, Firm(app).Reserved);
    }

    /// <summary>两次实验中甲的感知和原话相同。只改乙的原话，甲的工资和乙的身体都随之变化。</summary>
    [Fact]
    public async Task OneDecisionChangesTheOtherPersonsActualIncome()
    {
        var water = SharedSupplyTests.Water();
        var seed = Seed([water], order: 1);
        async Task<(Cycle First, long Income, long Water, long Cash)> Follow(string second)
        {
            await using var app = await OpenWorld(seed);
            await using var a = new MindSession(app, new Speaker(Work), scope: seed.People[0].Scope());
            await using var b = new MindSession(app, new Speaker(second), scope: seed.People[1].Scope());
            var end = app.Now + TimeSpan.FromMinutes(4);
            var run = await MindSession.RunTogetherAsync([a, b], end, 1);
            Assert.Equal(2, run.Turns);
            await Pass(app, (end - app.Now).Ticks);
            var first = Assert.Single(run.Events, e => e.Member == "a" && e.Event.Decision is not null);
            return (first.Event.Decision!, Money(new(app, "a.")).Balance - 400,
                VitalsOf(new(app, "b.")).State.IngestedWater, Firm(app).Cash);
        }

        var both = await Follow(Work);
        var other = await Follow(water.Use);
        Assert.Equal(both.First, other.First);
        Assert.Equal((0L, 0L, 3700L), (both.Income, both.Water, both.Cash));
        Assert.Equal((1300L, 190L, 3700L), (other.Income, other.Water, other.Cash));
    }

    /// <summary>乙只改变应聘决定。先影响甲的工资，再影响丙能否买到唯一的饮品。</summary>
    /// <param name="reverse">交换安装和提交顺序，保持初始顺位不变。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneBidChangesAThirdResidentsPurchase(bool reverse)
    {
        var drink = SharedSupplyTests.Water() with { Price = new("drink", "小摊", 401) };
        // 固定三人的感知倾向，两次都让岗位与现场物资进入注意范围。没有扩大感知窗口。
        var focus = new MindProfile([new("daily", "留意收入和饮食", 95)],
            [new("daily", "commerce", "desk", 95), new("daily", "world", "item_" + drink.Id, 95)]);
        var town = Seed([drink], people: [Person("a", profile: focus), Person("b", profile: focus),
            Person("c", cash: 401, profile: focus)]) with { JobOffset = 1 };
        const string purchase = "花4.01元接一杯水喝";
        async Task<(Cycle Start, string BeforeSale, long Balance, long Intake)> Follow(bool enters)
        {
            await using var app = await OpenWorld(town, reverse);
            await using var a = new MindSession(app, new Speaker(Work), scope: town.People[0].Scope());
            await using var b = new MindSession(app, new Speaker(enters ? Work : "先等等"), scope: town.People[1].Scope());
            await using var c = new MindSession(app, new Speaker("先等等"), scope: town.People[2].Scope());
            var end = app.Now + TimeSpan.FromMinutes(4);
            var run = await MindSession.RunTogetherAsync(reverse ? [c, b, a] : [a, b, c], end, 1);
            Assert.Equal(3, run.Turns);
            Assert.Equal(LifeStop.TurnLimit, run.Stop);
            await Pass(app, (end - app.Now).Ticks);

            var first = new Rig(app, "a.");
            var last = new Rig(app, "c.");
            Assert.Equal(enters ? 400 : 1700, Money(first).Balance);
            Assert.Equal(enters ? 1700 : 400, Money(new(app, "b.")).Balance);
            Assert.Equal(3700, Firm(app).Cash);
            Assert.Equal(401, Money(last).Balance);
            var before = await last.Open();
            Assert.Contains(purchase, last.Desk.Choices);
            if (reverse) Assert.Equal("Running", await Choose(last, purchase));
            Assert.Equal(enters ? "Declined" : "Running", await Choose(first, purchase));
            if (!reverse) Assert.Equal("Running", await Choose(last, purchase));
            Assert.Equal(end, app.Now);
            await Pass(app, 45 * Second);

            Assert.Equal(1, Square(app).Supplies[0].Taken);
            Assert.Equal(enters ? 0 : 190, VitalsOf(first).State.IngestedWater);
            Assert.Equal(401, Money(first).Market!.Spent + Money(last).Market!.Spent);
            var start = Assert.Single(run.Events, e => e.Member == "c" && e.Event.Decision is not null);
            return (start.Event.Decision!, before.Text, Money(last).Balance, VitalsOf(last).State.IngestedWater);
        }

        var twoBids = await Follow(true);
        var oneBid = await Follow(false);
        Assert.Equal(twoBids.Start, oneBid.Start);
        Assert.Equal(twoBids.BeforeSale, oneBid.BeforeSale);
        Assert.Equal((0L, 190L), (twoBids.Balance, twoBids.Intake));
        Assert.Equal((401L, 0L), (oneBid.Balance, oneBid.Intake));
    }
}
