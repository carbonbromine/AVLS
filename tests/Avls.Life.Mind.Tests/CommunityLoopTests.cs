// ============================================================================
// 模块分层：Tests - Avls.Life.Mind.Tests
// 文件职责：用真实应用复核个人授权、隔离的模型输入、并发推理、完整名单及共同推进预算。
// ============================================================================

using Avls.Framework;
using Avls.Life.Conductor;
using Avls.Life.Mind;
using Avls.MindLab;
using static Avls.Life.Mind.Tests.CommunityRig;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.RosterRig;

namespace Avls.Life.Mind.Tests;

/// <summary>角色实现只接受中文观察，测试门闩仅用于交换服务完成顺序。</summary>
public sealed class CommunityLoopTests
{
    private sealed class Delayed(string answer) : ICharacter
    {
        internal TaskCompletionSource<string> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>记录当事人的观察，在人工门闩打开后返回原表态。</summary>
        public async Task<string> DecideAsync(string experience, CancellationToken cancellation)
        {
            Entered.TrySetResult(experience);
            await Ready.Task.WaitAsync(cancellation);
            Returned.TrySetResult();
            return answer;
        }
    }

    private sealed class Say(string text) : ICharacter
    {
        /// <summary>受控实验只用于固定申请与时间，不代替在线模型。</summary>
        public Task<string> DecideAsync(string experience, CancellationToken cancellation) => Task.FromResult(text);
    }

    /// <summary>一人晚返回不改变分配。同一核里模型只能进入自己的两个入口，不能触及其他人的原话。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentDecisionsArePrivate(bool firstReturnsLast)
    {
        var seed = Seed();
        await using var app = await OpenWorld(seed, firstReturnsLast);
        var a = new Delayed(Work);
        var b = new Delayed(Work);
        await using var left = new MindSession(app, a, scope: seed.People[0].Scope());
        await using var right = new MindSession(app, b, scope: seed.People[1].Scope());
        var end = app.Now + TimeSpan.FromMinutes(6);
        var run = MindSession.RunTogetherAsync([right, left], end, 1);
        var words = await Task.WhenAll(a.Entered.Task, b.Entered.Task).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains("代号是a", words[0]);
        Assert.Contains("代号是b", words[1]);
        Assert.DoesNotContain("代号是a", words[1]);
        Assert.DoesNotContain("代号是b", words[0]);
        Assert.Equal(Nine, app.Now.Ticks);
        Assert.Equal(2, app.Client("a.actor").Discover().Count);
        Assert.Equal(CallStatus.Unauthorized, app.Client("a.actor").Query(new("b.lc.mind.observe")).Status);
        Assert.Equal(CallStatus.Unauthorized, app.Client("a.actor").Query(new("employer.audit")).Status);
        Assert.Equal(CallStatus.Unauthorized, app.Client("a.director").Query(new("b.commerce.audit")).Status);
        Assert.Equal(CallStatus.Rejected, (await app.Client("a.actor").ExecuteAsync(new("b.lc.dm.intend"),
            new { turn = 1L, text = Work })).Status);
        Assert.Throws<InvalidOperationException>(() => { _ = left.ThinkAsync(); });
        var earlier = firstReturnsLast ? b : a;
        var later = firstReturnsLast ? a : b;
        earlier.Ready.SetResult();
        await earlier.Returned.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(later.Returned.Task.IsCompleted);
        Assert.Equal(Nine, app.Now.Ticks);
        Assert.Equal(0, Firm(app).Reserved);
        later.Ready.SetResult();
        var result = await run;
        Assert.Equal(LifeStop.TurnLimit, result.Stop);
        Assert.Equal(2, result.Turns);
        Assert.Equal(1, result.Batches);
        Assert.Equal(["a", "b"], result.Events.Where(e => e.Event.Decision is not null).Select(e => e.Member));
        Assert.Equal("Held", Firm(app).Applicants[0].Claim.Phase);
        Assert.Equal("Denied", Firm(app).Applicants[1].Claim.Phase);
        Assert.Equal(1300, Firm(app).Reserved);
        Assert.Empty(Money(new(app, "a.")).Recent);
    }

    /// <summary>遗漏、重复、混用另一世界和只让部分人进入同刻表态都会在执行前被拦下。</summary>
    [Fact]
    public async Task GroupCannotSkipSomeone()
    {
        var town = Seed(people: [Person("a"), Person("b"), Person("c")]);
        await using var app = await OpenWorld(town);
        await using var other = await OpenWorld(town);
        await using var a = new MindSession(app, new Say(Work), scope: town.People[0].Scope());
        await using var b = new MindSession(app, new Say(Work), scope: town.People[1].Scope());
        await using var c = new MindSession(app, new Say(Work), scope: town.People[2].Scope());
        await using var wrong = new MindSession(other, new Say(Work), scope: town.People[2].Scope());
        var end = app.Now + TimeSpan.FromMinutes(2);
        Assert.Throws<InvalidOperationException>(() => { _ = a.RunUntilAsync(end); });
        Assert.Throws<ArgumentException>(() => { _ = MindSession.RunTogetherAsync([a, b], end); });
        Assert.Throws<ArgumentException>(() => { _ = MindSession.RunTogetherAsync([a, b, b], end); });
        Assert.Throws<ArgumentException>(() => { _ = MindSession.RunTogetherAsync([a, b, wrong], end); });
        var partial = await MindSession.RunTogetherAsync([a, b, c], end, 1, 2);
        Assert.Equal(LifeStop.StepLimit, partial.Stop);
        Assert.Equal(0, partial.Turns);
        Assert.All(Firm(app).Applicants, p => Assert.Equal("None", p.Claim.Phase));
        var complete = await MindSession.RunTogetherAsync([b, c, a], end, 1);
        Assert.Equal(3, complete.Turns);
        Assert.Single(Firm(app).Applicants, p => p.Claim.Phase == "Held");
    }

    /// <summary>此刻不思考、取消进入和重建会话均不能推进时钟，后续仍能继续。</summary>
    [Fact]
    public async Task CancellationReleasesEveryDriver()
    {
        var town = Seed();
        await using var app = await OpenWorld(town);
        var delayed = new Delayed(Work);
        var second = new Delayed(Work);
        await using var a = new MindSession(app, delayed, scope: town.People[0].Scope());
        await using var b = new MindSession(app, second, scope: town.People[1].Scope());
        var target = app.Now + TimeSpan.FromMinutes(1);
        var zero = await MindSession.RunTogetherAsync([a, b], target, 0);
        Assert.Equal(LifeStop.TurnLimit, zero.Stop);
        Assert.Equal(0, zero.Turns);
        using var stop = new CancellationTokenSource();
        var pending = MindSession.RunTogetherAsync([a, b], target, cancellation: stop.Token);
        await Task.WhenAll(delayed.Entered.Task, second.Entered.Task).WaitAsync(TimeSpan.FromSeconds(30));
        await stop.CancelAsync();
        Assert.Equal(LifeStop.Cancelled, (await pending).Stop);
        Assert.Equal(Nine, app.Now.Ticks);
        Assert.Equal(0, Firm(app).Reserved);
        delayed.Ready.SetResult();
        second.Ready.SetResult();
        Assert.Equal(2, (await MindSession.RunTogetherAsync([a, b], target, 1)).Turns);
    }

    /// <summary>一方服务故障仍保留另一人的已交意向。重接后未推进到竞争刻度，原人无需再回答。</summary>
    [Fact]
    public async Task ReconnectOneChannel()
    {
        var town = Seed();
        await using var app = await OpenWorld(town);
        await using var b = new MindSession(app, new Say(Work), scope: town.People[1].Scope());
        var target = app.Now + TimeSpan.FromMinutes(4);
        await using (var a = new MindSession(app, new Say(""), scope: town.People[0].Scope()))
        {
            var failed = await MindSession.RunTogetherAsync([a, b], target, 1);
            Assert.Equal(LifeStop.Incomplete, failed.Stop);
            Assert.Equal("InvalidReply", failed.Detail);
            Assert.Equal(Nine, app.Now.Ticks);
            Assert.Equal(["InvalidReply", "Committed"], failed.Events.Select(x => x.Event.Decision?.Status));
            Assert.Equal(0, Firm(app).Reserved);
        }
        await using var replacement = new MindSession(app, new Say(Work), scope: town.People[0].Scope());
        var resumed = await MindSession.RunTogetherAsync([b, replacement], target, 1);
        Assert.Equal(LifeStop.TurnLimit, resumed.Stop);
        Assert.Equal("a", Assert.Single(resumed.Events, e => e.Event.Decision is not null).Member);
        Assert.Equal(["Held", "Denied"], Firm(app).Applicants.Select(x => x.Claim.Phase));
        Assert.Equal(1300, Firm(app).Reserved);
    }

    /// <summary>最大装配规模下，后返回或较晚注册的角色仍处于共同批次。每份工资都有本人考勤。</summary>
    [Fact]
    public async Task LargestGroupSharesThreeJobs()
    {
        var people = "hcfbagde".Select(letter => Person(letter.ToString())).ToArray();
        var setup = Seed(jobs: [JobAt(limit: 3)], people: people, order: 6);
        await using var app = await OpenWorld(setup, true);
        var group = people.Select(p => new MindSession(app, new Say(Work), scope: p.Scope())).ToArray();
        try
        {
            var run = await MindSession.RunTogetherAsync(group, app.Now + TimeSpan.FromMinutes(5), 1);
            Assert.Equal(8, run.Turns);
            Assert.Equal(1, run.Batches);
            Assert.Equal(LifeStop.TurnLimit, run.Stop);
            var firm = Firm(app);
            Assert.Equal(["a", "g", "h"], firm.Applicants.Where(p => p.Claim.Phase == "Held").Select(p => p.Member));
            Assert.Equal(3900, firm.Reserved);
            Assert.Equal(5000, firm.Cash);
            await app.AdvanceToAsync(TimeSpan.FromTicks(Nine + 4 * Minute));
            Assert.Equal(1100, Firm(app).Cash);
            Assert.Equal(3, Firm(app).Payroll[0].Total);
            foreach (var p in firm.Applicants)
            {
                var r = new Rig(app, p.Member + ".");
                Assert.Equal(p.Claim.Phase == "Held" ? 1700 : 400, Money(r).Balance);
                Assert.Equal(p.Claim.Key, Duty(r).OperationKey);
            }
        }
        finally
        {
            foreach (var s in group) await s.DisposeAsync();
        }
    }

    /// <summary>把一段生活切成三段并重建会话，交换插件和会话次序，真实事件、身体及两张表保持相同。</summary>
    [Fact]
    public async Task SplitAtDecisionBoundaries()
    {
        static async Task<string> Trace(bool split)
        {
            var town = Seed();
            await using var app = await OpenWorld(town, split);
            var horizon = app.Now + TimeSpan.FromMinutes(5);
            List<ResidentEvent> events = [];
            for (int n = 0; n < (split ? 3 : 1); n++)
            {
                await using var a = new MindSession(app, new Say(Work), scope: town.People[0].Scope());
                await using var b = new MindSession(app, new Say(Work), scope: town.People[1].Scope());
                var run = await MindSession.RunTogetherAsync(split ? [b, a] : [a, b], horizon, split ? 1 : 3);
                Assert.Equal(LifeStop.TurnLimit, run.Stop);
                Assert.Equal(split ? 1 : 3, run.Batches);
                events.AddRange(run.Events);
            }
            var residents = app.ModelScopes.Select(s =>
            {
                var r = new Rig(app, s.Name + ".");
                return new { s.Name, r.Review, Wallet = Money(r), Body = VitalsOf(r) };
            });
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                app.Now, events, residents, Jobs = Firm(app), Goods = Square(app)
            });
        }
        Assert.Equal(await Trace(false), await Trace(true));
    }
}
