// ============================================================================
// 模块分层：Test / 外部问题形成
// 文件职责：覆盖客观提醒 P01 至 P04 和主观路径的互斥装配。
// ============================================================================

using Avls.Life.Motivation;
using IntegrationTests;
using Xunit;

namespace Avls.Life.Mind.Tests;

/// <summary>只装载可选客观提醒策略，禁止其自动接管心理路径。</summary>
public sealed class ObjectiveDeadlineTests
{
    /// <summary>一次装配不能同时用两条路径为同一目标发题。</summary>
    [Fact]
    public void NoPsychologicalDoubleDelivery() =>
        Assert.Throws<ArgumentException>(() =>
            new MotivationPlugin(new("source", "tester", 80, 50, 30), new ObjectiveDeadlineRule()));

    /// <summary>到点前保持静默，在安全启动时刻只登记一次，下一刻才由 Mind 求解。</summary>
    [Fact]
    public async Task FirstDeadline()
    {
        var steps = await IntegrationCases.ObjectiveAsync("normal");
        Assert.Equal(TimeSpan.FromMinutes(16 * 60 + 45).Ticks, steps[0].Motive.ReviewAt);
        Assert.True(steps[1] is { Motive.Reviews: 0, Pending: 0, Turns: 0 });
        Assert.True(steps[2] is { Motive.Reviews: 1, Motive.Submitted: 1, Pending: 1, Turns: 0 });
        Assert.True(steps[3] is { Motive.ReviewAt: null, Turns: 1, Calls: 1 });
        Assert.Equal("possible", steps[3].Answer);
        Assert.Equal(steps[3] with { Answer = "Hidden" }, steps[4]);
    }

    /// <summary>完成后旧提醒不能再发题。安全点提前到过去时立即复核，推迟时只等新预约。</summary>
    [Theory]
    [InlineData("finish", 60)]
    [InlineData("revise", 90)]
    [InlineData("revise", 20)]
    public async Task ReplaceOrCancel(string change, int minutes)
    {
        var steps = await IntegrationCases.ObjectiveAsync(change, minutes);
        if (change == "finish")
        {
            Assert.All(steps[1..], s => Assert.True(s is
                { Motive.ReviewAt: null, Motive.Reviews: 0, Motive.Submitted: 0, Turns: 0 }));
            return;
        }
        if (minutes == 90)
            Assert.True(steps[1] is { Motive.Reviews: 1, Pending: 1, Turns: 0 });
        else
        {
            Assert.Equal(TimeSpan.FromMinutes(17 * 60 + 25).Ticks, steps[1].Motive.ReviewAt);
            Assert.Equal(0, steps[4].Motive.Reviews);
        }
        Assert.True(steps[^1] is { Motive.Reviews: 1, Motive.Submitted: 1, Turns: 1, Calls: 1 });
    }

    /// <summary>十七点的相同进度只按最新耗时决定复核。未知估时登记后没有依据，不能派发判断。</summary>
    [Theory]
    [InlineData(10)]
    [InlineData(50)]
    [InlineData(120)]
    [InlineData(0)]
    public async Task DistinguishMissingEstimate(int minutes)
    {
        var steps = await IntegrationCases.ObjectiveAsync("window", minutes);
        Assert.Equal(minutes switch { 50 => "possible", 120 => "late", _ => "Hidden" }, steps[1].Answer);
        if (minutes == 10)
        {
            Assert.Equal(TimeSpan.FromMinutes(17 * 60 + 35).Ticks, steps[0].Motive.ReviewAt);
            Assert.Equal(0, steps[1].Turns);
            return;
        }
        Assert.True(steps[0] is { Motive.Question: "deadline_fit", Pending: 1, Turns: 0 });
        Assert.Equal(1, steps[1].Turns);
        Assert.Equal(minutes == 0 ? 0 : 1, steps[1].Calls);
    }
}
