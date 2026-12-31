// ============================================================================
// 模块分层：Test / 动机与问题形成（Avls.Life.Mind.Tests）
// 文件职责：按报告场景检验局部决策的差异，独立于心理插件与 Mind 求解结果。
// ============================================================================

using Avls.Life.Motivation;
using Xunit;

namespace Avls.Life.Mind.Tests;

/// <summary>通过公开的动机规则核对延后、立即开始和可否精简三种安排。</summary>
public sealed class MotivationTests
{
    private static readonly GoalObservation Report = new(1, TimeSpan.FromHours(18).Ticks,
        8, 5, 45, 105, 72, true);
    private static readonly MotiveBinding Hesitant = new("source", "monitor", 92, 30, 55);

    /// <summary>同一时刻只改变局部偏好，延后与立即开始应产生不同的待解条件。</summary>
    [Fact]
    public void ChangingPreferenceChangesTheQuestionAtTheSameTime()
    {
        var rule = new DeadlineRule();
        var puttingOff = rule.Evaluate(Hesitant, Report, 120);
        Assert.Equal("deadline_fit", puttingOff.Question);
        Assert.Equal(-34.6, puttingOff.Drive, 8);
        var ready = Hesitant with { Importance = 85, Confidence = 76, Friction = 18 };
        Assert.Empty(rule.Evaluate(ready, Report, 120).Question);
        Assert.Equal("start_fit", rule.Evaluate(ready, Report, 105).Question);
    }

    /// <summary>主观倾向摆动时保留此前的选择对象，不制造彼此矛盾的新问题。</summary>
    [Fact]
    public void ExistingArrangementSurvivesChangesInAttraction()
    {
        var rule = new DeadlineRule();
        var choice = rule.Evaluate(Hesitant, Report with { Attraction = 0 }, 120, "deadline_fit");
        Assert.Equal("deadline_fit", choice.Question);
        Assert.True(choice.Drive > 10);
    }

    /// <summary>新事实已排除完整版，只有精简版能完成且范围仍未知时才值得另提一题。</summary>
    [Fact]
    public void AShorterDeliverableNeedsAnUnresolvedPermission()
    {
        var rule = new DeadlineRule();
        var late = Report with { LowMinutes = 75, HighMinutes = 120, TrimmedMinutes = 25, ScopeVersion = 7 };
        var choice = rule.Evaluate(Hesitant, late, 50, "deadline_fit");
        Assert.Equal("scope_fit", choice.Question);
        Assert.Equal("scope", choice.Evidence[1].Alias);
        Assert.Equal(7L, choice.Evidence[1].Revision);
        Assert.Empty(rule.Evaluate(Hesitant, late with { ScopeKnown = true }, 50).Question);
        Assert.Empty(rule.Evaluate(Hesitant, late with { ScopeVersion = 0 }, 50).Question);
        Assert.Empty(rule.Evaluate(Hesitant, late with { TrimmedMinutes = 36 }, 50).Question);
        Assert.Empty(rule.Evaluate(Hesitant, late, -1).Question);
    }

    /// <summary>装配拒绝无效偏好、伪造的序号起点以及混淆普通输入与监督读取的绑定。</summary>
    [Fact]
    public void InvalidBindingFailsBeforeAnyFactsCanBeDelivered()
    {
        Assert.Throws<ArgumentException>(() => new MotivationPlugin(Hesitant with { Confidence = 101 }));
        Assert.Throws<ArgumentException>(() => new MotivationPlugin(Hesitant with { FirstProposalNo = 0 }));
        Assert.Throws<ArgumentException>(() => new MotivationPlugin(Hesitant with { Supervisor = "source" }));
    }
}
