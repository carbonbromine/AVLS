// ============================================================================
// 模块分层：Test / 外部心理状态插件（Avls.Life.Mind.Tests）
// 文件职责：核验无外部刺激时的压力折算、私有回想和线索授权边界。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind.Sdk;
using Avls.Life.Psyche;
using Xunit;

namespace Avls.Life.Mind.Tests;

/// <summary>从公开计算接口与角色侧可观察行为验证心理状态插件。</summary>
public sealed class PsycheTests
{
    /// <summary>四十五分钟的半衰期保持不变，静默九十分钟不要求中途采样。</summary>
    [Fact]
    public void QuietGrowthDoesNotRequirePolling()
    {
        var half = TimeSpan.FromMinutes(45);
        double first = PressureModel.Advance(40, 80, half);
        Assert.Equal(60, first, 9);
        Assert.Equal(70, PressureModel.Advance(first, 80, half), 9);
        Assert.Equal(70, PressureModel.Advance(40, 80, half + half), 9);
    }

    /// <summary>相同的心理趋势在中等投入时只预约一次，深度投入时完全不预约。</summary>
    [Fact]
    public void QuietRecallUsesConditionalTiming()
    {
        Assert.Equal(TimeSpan.FromMinutes(56), PressureModel.RecallAfter(40, 80, 40));
        Assert.Null(PressureModel.RecallAfter(40, 80, 90));
        Assert.Null(PressureModel.RecallAfter(64, 80, 40));
        Assert.Null(PressureModel.RecallAfter(40, 63, 40));
    }

    /// <summary>拒绝倒退的时钟和无穷大，避免把非法状态写回角色。</summary>
    [Fact]
    public void InvalidInputsAreRejectedBeforeProjection()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PressureModel.Advance(30, 60, TimeSpan.FromTicks(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => PressureModel.Advance(double.NaN, 60, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => PressureModel.RecallAfter(30, 60, -1));
    }

    private sealed record InputArgs(PsycheInput Input);

    [Plugin("stimulus")]
    private sealed class Stimulus(bool feedback = false) : IAvlsPlugin
    {
        public void Declare(PluginBuilder builder)
        {
            builder.RequireCommand<InputArgs, WriteAck>("psy.state.observe");
            builder.Transaction<InputArgs, WriteAck>("emit", "投递心理线索", Access.Execute, false, true,
                null, (ctx, args) => ctx.Invoke(new("psy.state.observe"), args).Result.ReadAs<WriteAck>(), false);
            builder.Grant("emit", "tester", Access.Execute);
            if (!feedback) return;
            builder.RequireCommand<ReadArgs, WriteAck>("psy.state.feedback");
            builder.Transaction<ReadArgs, WriteAck>("check", "触发一次授权核验", Access.Execute, false, true,
                null, (ctx, args) => ctx.Invoke(new("psy.state.feedback"), args).Result.ReadAs<WriteAck>(), false);
            builder.Grant("check", "tester", Access.Execute);
        }
    }

    /// <summary>手动推进框架时钟，仅一次私有预约可自行产生线索，读者无法获取私有感受。</summary>
    [Fact]
    public async Task RecallIsPrivateAndCueExpiresWithoutPolling()
    {
        var options = new PsycheOptions("stimulus", "tester", "R17", new(100, 50, 30, 100),
            "viewer", AutoRecall: true);
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.Zero)
            .AddPrincipal("tester").AddPrincipal("viewer").AddPlugin(new Stimulus())
            .AddPlugin(new PsychePlugin(options)).Build();
        await app.StartAsync();
        var owner = app.Client("tester");
        var reader = app.Client("viewer");
        var input = new PsycheInput(1, "R17", TimeSpan.FromMinutes(200).Ticks, 0, 40, true);
        var result = await owner.ExecuteAsync(new("stimulus.emit"), new InputArgs(input));
        Assert.Equal(CallStatus.Committed, result.Status);
        Assert.Equal("Recorded", result.Result.ReadAs<WriteAck>().Status);
        PsycheView Inspect() => owner.Query(new("psy.state.inspect")).Result.ReadAs<PsycheView>();
        CueView Cue() => reader.Query(new("psy.state.cue")).Result.ReadAs<CueView>();
        Assert.False(reader.Query(new("psy.state.inspect")).HasResult);
        Assert.False(owner.Query(new("psy.state.cue")).HasResult);
        Assert.False(Cue().Focused);
        Assert.Equal(TimeSpan.FromMinutes(56).Ticks, Inspect().RecallAt);
        await app.AdvanceToAsync(TimeSpan.FromMinutes(56));
        Assert.True(Cue().Focused);
        var first = Cue();
        Assert.Equal(first, Cue());
        Assert.Equal(1, Inspect().Recalls);
        Assert.Null(Inspect().RecallAt);
        await app.AdvanceToAsync(TimeSpan.FromMinutes(57));
        Assert.Equal("Hidden", Cue().Status);
        Assert.False(Cue().Focused);
        await app.AdvanceToAsync(TimeSpan.FromMinutes(120));
        Assert.Equal(1, Inspect().Recalls);
    }

    // 仅测试接收者行为。完整提案、授权与求解由集成场景使用实际 Mind 验证。
    [Plugin("lc.mind")]
    private sealed class ResultSource : IAvlsPlugin
    {
        public void Declare(PluginBuilder builder)
        {
            builder.Query<ReadArgs, ResultView>("problem_result", "按修订读取测试摘要", true, null,
                (ctx, args) => args.Request == new ReadKey("r17", 1, 1) && ctx.Now < TimeSpan.FromMinutes(10)
                    ? new("View", "feasible", 1, TimeSpan.FromMinutes(100).Ticks)
                    : new("Hidden", "", 0, 0), false);
            builder.Grant("problem_result", "psy.state", Access.Query);
        }
    }

    /// <summary>同一结果重复到达不延长缓解。到期前读权限失效时，私有状态与公开线索同时复核。</summary>
    /// <param name="derived">允许本次摘要影响公开线索的独立用途授权。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FeedbackIsRevocableAndNeverImplicitlyShared(bool derived)
    {
        var options = new PsycheOptions("stimulus", "tester", "R17", new(100, 50, 30, 100),
            "viewer", "r17", AllowDerived: derived, CueLifetimeTicks: TimeSpan.TicksPerHour);
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.Zero)
            .AddPrincipal("tester").AddPrincipal("viewer").AddPlugin(new Stimulus(true))
            .AddPlugin(new ResultSource()).AddPlugin(new PsychePlugin(options)).Build();
        await app.StartAsync();
        var owner = app.Client("tester");
        PsycheView Inspect() => owner.Query(new("psy.state.inspect")).Result.ReadAs<PsycheView>();
        CueView Cue() => app.Client("viewer").Query(new("psy.state.cue")).Result.ReadAs<CueView>();
        var input = new PsycheInput(1, "R17", TimeSpan.FromMinutes(200).Ticks, 10, 0, true);
        var key = new ReadArgs(new ReadKey("r17", 1, 1));
        await owner.ExecuteAsync(new("stimulus.emit"), new InputArgs(input));
        Assert.True(Cue().Focused);
        var hidden = await owner.ExecuteAsync(new("stimulus.check"), new ReadArgs(new("r17", 2, 1)));
        Assert.Equal(0d, Inspect().Relief);
        var accepted = await owner.ExecuteAsync(new("stimulus.check"), key);
        Assert.Equal(accepted.Result.ReadAs<WriteAck>(), hidden.Result.ReadAs<WriteAck>());
        Assert.Equal(24d, Inspect().Relief);
        await owner.ExecuteAsync(new("stimulus.emit"), new InputArgs(input with { Sequence = 2 }));
        Assert.False(Inspect().Focused);
        Assert.Equal(!derived, Cue().Focused);
        await app.AdvanceToAsync(TimeSpan.FromMinutes(5));
        await owner.ExecuteAsync(new("stimulus.check"), key);
        Assert.InRange(Inspect().Relief, 20.89, 20.90);
        await app.AdvanceToAsync(TimeSpan.FromMinutes(10));
        Assert.Equal(0d, Inspect().Relief);
        Assert.True(Cue().Focused);
    }
}
