// ============================================================================
// 模块分层：Test / 心理与动机交互（Avls.Life.Mind.Tests）
// 文件职责：通过公开命令验证连续观察的精度、同根回滚、重复投递和逐次线索授权。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind.Sdk;
using Avls.Life.Motivation;
using Avls.Life.Psyche;
using Xunit;

namespace Avls.Life.Mind.Tests;

/// <summary>仅从获准的调用者侧观察两个独立插件，禁止用测试钩子读取插件状态。</summary>
public sealed class InteractionTests
{
    private sealed record Input(PsycheInput InputValue, GoalObservation Goal, bool Rollback = false);
    private sealed record Observation(PsycheInput Input);
    private sealed record Reply(string Psyche, string Motive);

    [Plugin("stimulus")]
    private sealed class Source : IAvlsPlugin
    {
        /// <summary>用一条可回滚的根命令驱动两个真实调用，外部没有线索读权。</summary>
        public void Declare(PluginBuilder builder)
        {
            builder.RequireCommand<Observation, WriteAck>("psy.state.observe");
            builder.RequireCommand<GoalArgs, WriteAck>("motive.goal.observe");
            builder.Transaction<Observation, WriteAck>("feel", "仅观察心理输入", Access.Execute, false, true,
                null, (ctx, args) => ctx.Invoke(new("psy.state.observe"), args).Result.ReadAs<WriteAck>(), false);
            builder.Grant("feel", "tester", Access.Execute);
            builder.Transaction<Input, Reply>("send", "交互回放", Access.Execute, true, true, null,
                (ctx, args) =>
                {
                    var p = ctx.Invoke(new("psy.state.observe"), new Observation(args.InputValue));
                    var m = ctx.Invoke(new("motive.goal.observe"), new GoalArgs(args.Goal));
                    var reply = new Reply(p.Result.ReadAs<WriteAck>().Status, m.Result.ReadAs<WriteAck>().Status);
                    if (args.Rollback && reply == new Reply("Recorded", "Applied"))
                        ctx.Reject("ROLLBACK", "撤回该次交互");
                    return reply;
                }, false);
            builder.Grant("send", "tester", Access.Execute);
        }
    }

    /// <summary>先回想后收到目标时，空目标的预约正常消费，原始提示仍可用于幂等校验。</summary>
    [Fact]
    public async Task RecallBeforeFirstGoalRetainsOriginalInput()
    {
        var psyche = new PsycheOptions("stimulus", "tester", "R17", new(100, 50, 30, 100),
            "motive.goal", AutoRecall: true, NotifyRecall: true);
        var motive = new MotiveBinding("stimulus", "tester", 92, 30, 55, CanPropose: false);
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.Zero)
            .AddPrincipal("tester").AddPlugin(new Source()).AddPlugin(new PsychePlugin(psyche))
            .AddPlugin(new MotivationPlugin(motive)).Build();
        await app.StartAsync();
        var client = app.Client("tester");
        long due = TimeSpan.FromMinutes(200).Ticks;
        var first = new PsycheInput(1, "R17", due, 4, 40, true);
        async Task<string> Feel(PsycheInput input) =>
            (await client.ExecuteAsync(new("stimulus.feel"), new Observation(input))).Result.ReadAs<WriteAck>().Status;
        Assert.Equal("Recorded", await Feel(first));
        await app.AdvanceToAsync(TimeSpan.FromMinutes(56) + TimeSpan.FromTicks(1));
        var feeling = client.Query(new("psy.state.inspect")).Result.ReadAs<PsycheView>();
        Assert.True(feeling.Focused);
        Assert.Equal(1, feeling.Recalls);
        Assert.Equal("Recorded", await Feel(first));
        Assert.Equal("Conflict", await Feel(first with { Hint = 0 }));
        Assert.Equal(feeling, client.Query(new("psy.state.inspect")).Result.ReadAs<PsycheView>());
        var idle = client.Query(new("motive.goal.inspect")).Result.ReadAs<MotiveView>();
        Assert.Equal(0, idle.Sequence);
        Assert.Equal("Idle", idle.Status);
        var goal = new GoalObservation(1, due, 1, 1, 45, 140, 40, true);
        var call = await client.ExecuteAsync(new("stimulus.send"), new Input(first, goal));
        Assert.Equal(new Reply("Recorded", "Applied"), call.Result.ReadAs<Reply>());
        Assert.Equal("LocalOnly", client.Query(new("motive.goal.inspect")).Result.ReadAs<MotiveView>().Status);
    }

    /// <summary>在大整数时钟和版本号下验证同根回滚、失焦、撤权及重复输入均保持原有语义。</summary>
    [Fact]
    public async Task RollbackAndRevocationSurviveConsecutiveObservations()
    {
        const long start = 9_007_199_254_740_993L;
        long due = start + TimeSpan.FromMinutes(120).Ticks;
        var psyche = new PsycheOptions("stimulus", "tester", "R17", new(100, 50, 30, 100),
            "motive.goal", CueAdministrator: "tester");
        var motive = new MotiveBinding("stimulus", "tester", 92, 30, 55, CanPropose: false);
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.FromTicks(start))
            .AddPrincipal("tester").AddPlugin(new Source()).AddPlugin(new PsychePlugin(psyche))
            .AddPlugin(new MotivationPlugin(motive)).Build();
        await app.StartAsync();
        var client = app.Client("tester");
        PsycheView Feeling() => client.Query(new("psy.state.inspect")).Result.ReadAs<PsycheView>();
        MotiveView Goal() => client.Query(new("motive.goal.inspect")).Result.ReadAs<MotiveView>();
        async Task<Reply> Send(Input input) =>
            (await client.ExecuteAsync(new("stimulus.send"), input)).Result.ReadAs<Reply>();
        Input Step(long seq, bool clock, int hint) =>
            new(new(seq, "R17", due, hint, 72, clock, 12),
                new(seq, due, start, seq, 45, 105, 72, clock, TrimmedMinutes: 25, ScopeVersion: start));
        var accepted = new Reply("Recorded", "Applied");
        Assert.False(client.Query(new("psy.state.cue")).HasResult);
        Assert.Equal(accepted, await Send(Step(start, false, 0)));
        var first = (Feeling(), Goal());
        Assert.Equal(start, first.Item1.Sequence);
        Assert.Equal(0, first.Item1.Baseline);
        Assert.Equal("NoCue", first.Item2.Status);
        var next = Step(start + 1, true, 80);
        var rejected = await client.ExecuteAsync(new("stimulus.send"), next with { Rollback = true });
        Assert.Equal(CallStatus.Rejected, rejected.Status);
        Assert.Equal(first, (Feeling(), Goal()));
        Assert.Equal(accepted, await Send(next));
        var second = (Feeling(), Goal());
        Assert.True(second.Item1.Focused);
        Assert.Equal("deadline_fit", second.Item2.Question);
        Assert.Equal("LocalOnly", second.Item2.Status);
        Assert.Equal(accepted, await Send(next));
        Assert.Equal(new Reply("Conflict", "Conflict"), await Send(Step(start + 1, false, 80)));
        Assert.Equal(new Reply("Stale", "Stale"), await Send(Step(start, false, 0)));
        Assert.Equal(second, (Feeling(), Goal()));
        Assert.True((await client.ExecuteAsync(new("psy.state.revoke_cue"))).Result.ReadAs<bool>());
        Assert.Equal(accepted, await Send(Step(start + 2, false, 80)));
        Assert.True(Feeling().Focused);
        Assert.Equal("NoCue", Goal().Status);
        Assert.Equal(0, Goal().Submitted);
    }
}
