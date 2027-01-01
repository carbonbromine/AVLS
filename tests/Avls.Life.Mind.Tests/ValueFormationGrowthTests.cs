// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：验证新原则确由个人历史形成，并能在反例和长时间空白之后保持连续性。
// ============================================================================

using Avls.Framework;
using static Avls.Life.Mind.Tests.IdentityRig;
using static Avls.Life.Mind.Tests.ValueFormationRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>在相同起点下给出不同经历，独立核对时间边界、形成、削弱、兼顾和反向变化。</summary>
public sealed class ValueFormationGrowthTests
{
    /// <summary>重复经验最多贡献一个观察期。开窗与只读查询都不能增加票数。</summary>
    /// <param name="required">实际要求的完整期数。</param>
    /// <returns>检查首期关闭前一刻、连续印证和一百日的空白。</returns>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task SameDayCannotStandInForRepeatedExperience(int required)
    {
        await using var r = await Two(CreateProfile(periods: required));
        Assert.Empty(r.Values().Principles);
        await r.At(Day - Gap);
        for (int i = 1; i <= 12; i++) await r.Pick(i);
        Assert.Equal(8, r.Values().Recent.Length);
        Assert.Equal(1, r.Rule().Periods);
        Assert.Null(r.Rule().Origin);
        long start = Day - Gap;
        for (int i = 1; i < required; i++)
        {
            await r.At(start + i * Day);
            await r.Pick(12 + i);
        }
        await r.At(start + required * Day - 1);
        Assert.Null(r.Rule().Origin);
        await r.At(start + required * Day);
        var rule = r.Rule();
        Assert.Equal((required, -1, 0), (rule.Agreement, rule.Priority, rule.Care));
        Assert.Equal(new PrincipleChange(start, r.App.Now.Ticks, 0, 0, -1, 0,
            12, r.Operation, null), rule.Origin);
        Assert.Equal(rule.Origin, rule.Revision);
        long revision = r.App.Revision;
        for (int i = 0; i < 6; i++) Assert.Equal(rule, r.Rule());
        Assert.Equal(revision, r.App.Revision);
        await r.At(100 * Day);
        Assert.Empty(r.Values().Recent);
        Assert.Equal(rule with { Agreement = 0, Periods = 0, Pattern = "" }, r.Rule());
    }

    /// <summary>晚些才回顾仍按历史结点结清。没有新经历的时间不能创造或重放印证。</summary>
    /// <param name="expired">两期之间是否已经错过印证时限。</param>
    /// <returns>历史有效的两期保留偏好，无法衔接的旧候选彻底淡出。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingBeforeExpiryIsIndependentOfReads(bool expired)
    {
        await using var r = await Two(CreateProfile(memory: 3));
        await r.Pick(1);
        await r.At(2 * Day + (expired ? 1 : 0));
        await r.Pick(2);
        await r.At(80 * Day);
        if (expired) Assert.Empty(r.Values().Principles);
        else
        {
            var rule = r.Rule();
            Assert.Equal(3 * Day, rule.Origin!.At);
            Assert.Equal((0, 0, -1), (rule.Periods, rule.Agreement, rule.Priority));
            Assert.Null(rule.Pending);
        }
    }

    /// <summary>同一双向经历必须是看见实际获益之后再次取舍。超时的两次互利只能算混合表现。</summary>
    /// <param name="offset">第二次与时限相差的刻度数。</param>
    /// <returns>在到期前一刻、整点和后一刻分别核对来源和整合。</returns>
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task TimelyReturnIsAnIndependentChoice(int offset)
    {
        await using var r = await Two(CreateProfile(hours: 1));
        for (int i = 0; i < 2; i++)
        {
            await r.Pick(i * 2 + 1);
            var held = Assert.IsType<ValueClaim>(r.Rule().Pending);
            Assert.Equal("alpha", held.Need);
            Assert.Equal(r.Operation, held.OperationKey);
            await r.At(held.Until + offset);
            await r.Pick(i * 2 + 2, "use");
            var e = r.Values().Recent[^1];
            Assert.Equal(offset < 0 ? held.OperationKey : (long?)null, e.ReturnedFor);
            Assert.Equal(e.Trade.Claim, e.ReturnedFor);
            Assert.Equal(offset < 0 ? "Together" : "Mixed", r.Rule().Pattern);
            Assert.Equal(offset < 0, r.Rule().Pending is null);
            await r.At((i + 1) * Day);
        }
        Assert.Empty(r.Person().Recent);
        Assert.Equal(4, r.Values().Recent.Length);
        Assert.Equal(offset < 0 ? 1 : 0, r.Rule().Care);
        Assert.Equal(0, r.Rule().Priority);
        if (offset < 0)
            Assert.Equal(new PrincipleChange(0, 2 * Day, 0, 0, 0, 1, 2, 4, 3), r.Rule().Origin);
        else Assert.Null(r.Rule().Origin);
    }

    /// <summary>先后获益的证据只能配对一次，不能把回头本身再作为下一次的起点。</summary>
    /// <returns>同一天反复交替仍不能形成稳定的价值观。</returns>
    [Fact]
    public async Task AReturnCannotBeCountedTwice()
    {
        await using var r = await Two(CreateProfile());
        for (int i = 1; i <= 6; i++) await r.Pick(i, i % 2 == 1 ? "try" : "use");
        Assert.Equal(new long?[] { null, 1, null, 3, null, 5 }, r.Values().Recent.Select(e => e.ReturnedFor));
        await r.At(3 * Day);
        Assert.Null(r.Rule().Origin);
        Assert.Equal(1, r.Rule().Agreement);
    }

    /// <summary>原来坚持一方的人先学会兼顾，再逐渐转向另一方。中途反例不改写出生经历。</summary>
    /// <returns>每个分量每次至多改变一格，最多八期，长期保留初次形成的依据。</returns>
    [Fact]
    public async Task IntegrationAndReversalKeepTheSameHistory()
    {
        await using var r = await Two(CreateProfile(memory: 30));
        await r.Practice(false, 6);
        var first = Assert.IsType<PrincipleChange>(r.Rule().Origin);
        Assert.Equal(-4, r.Rule().Priority);
        int index = 6;
        for (int i = 6; i < 21; i++)
        {
            var prior = r.Rule();
            if (i < 11) await r.Pick(++index);
            await r.Pick(++index, "use");
            if (i == 6) Assert.True(r.Rule().Reconsidering);
            Assert.Equal(prior.Revision, r.Rule().Revision);
            await r.At((i + 1) * Day);
            var next = r.Rule();
            Assert.True(Math.Abs(prior.Priority - next.Priority) <= 1);
            Assert.True(Math.Abs(prior.Care - next.Care) <= 1);
            Assert.Equal(first, next.Origin);
            Assert.InRange(next.Periods, 1, 8);
            Assert.InRange(r.Values().Recent.Length, 1, 8);
            if (i == 6) Assert.Equal((-4, 0), (next.Priority, next.Care));
            if (i == 7) Assert.Equal((-3, 1), (next.Priority, next.Care));
            if (i == 10) Assert.Equal((0, 4), (next.Priority, next.Care));
        }
        Assert.Equal((4, 0), (r.Rule().Priority, r.Rule().Care));
        Assert.Equal(16 * Day, r.Rule().Revision!.At);
        Assert.Equal(index, r.Count);
    }

    /// <summary>连续的真实失败可以削弱原先的信念，但不能把另一种未经尝试的生活认定为更优。</summary>
    /// <returns>相反方向没有足够证据时仅退到中性。</returns>
    [Fact]
    public async Task RepeatedSetbackDoesNotInventTheOpposite()
    {
        await using var r = await Two(CreateProfile(), "OK|OK|No");
        await r.Practice(false);
        var original = r.Rule().Origin;
        Assert.Equal(-1, r.Rule().Priority);
        for (int i = 3; i <= 6; i++)
        {
            await r.Pick(i);
            Assert.Equal("Failed", r.Values().Recent[^1].Basis);
            if (i == 3) Assert.True(r.Rule().Reconsidering);
            await r.At(i * Day);
        }
        Assert.Equal((0, 0), (r.Rule().Priority, r.Rule().Care));
        Assert.Equal(original, r.Rule().Origin);
        Assert.Equal(4 * Day, r.Rule().Revision!.At);
    }
}
