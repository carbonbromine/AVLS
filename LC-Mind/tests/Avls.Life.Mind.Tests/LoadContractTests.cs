// ============================================================================
// 模块分层：Test / 负载优化回归
// 文件职责：从公开调用观察感知、权限及多角色隔离，不依赖内部数据结构。
// ============================================================================

using IntegrationTests;
using Avls.Life.Mind.Runtime;
using Xunit;

namespace Avls.Life.Mind.Tests;

/// <summary>验证多角色使用同一装配规则时仍有独立、一致的认知状态。</summary>
public sealed class LoadContractTests
{
    /// <summary>每秒每人恰有一个普通时段，角色序号轮换分布，不通过强制每帧启动推理来维持感知。</summary>
    [Fact]
    public void OptionalReviewsAreEvenlyPhasedAndRespectTheLastUsableTime()
    {
        var frames = new int[60];
        for (int actor = 0; actor < 120; actor++)
        {
            var schedule = new ReviewCadence(60, 60, actor);
            long slot = schedule.Align(0, 59);
            frames[slot]++;
            Assert.Equal(slot + 60, schedule.Align(60, 119));
            Assert.True(schedule.IsDue(slot));
            Assert.False(schedule.IsDue(slot + 1));
        }
        Assert.All(frames, count => Assert.Equal(2, count));
        var sparse = new ReviewCadence(10, 10, 6);
        Assert.Equal(4L, sparse.Align(1, 4));
        Assert.Equal(1L, sparse.Align(1, 3));
        Assert.Equal(long.MaxValue, sparse.Align(long.MaxValue, long.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReviewCadence(1, 2, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReviewCadence(0, 1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReviewCadence(10, 1, -1));
    }

    /// <summary>错峰只推迟有余量的自由回顾，保持内容、强制保护、撤回和临界窗口行为。</summary>
    [Fact]
    public async Task OnlyOptionalReviewsMayMoveAndProtectionStillRunsInTheInputRoot()
    {
        var slot = new ReviewCadence(10, 10, 6);
        var plain = await IntegrationCases.ReviewTimingAsync(null, 8, false);
        var shifted = await IntegrationCases.ReviewTimingAsync(slot, 8, false);
        var exact = await IntegrationCases.ReviewTimingAsync(slot, 0, false);
        var withdrawn = await IntegrationCases.ReviewTimingAsync(slot, 8, true);
        Assert.Equal(1L, plain.Due);
        Assert.Equal(4L, shifted.Due);
        Assert.Equal(1L, exact.Due);
        Assert.Equal(1L, shifted.Protected);
        Assert.Equal(0L, shifted.EarlyTurns);
        Assert.Equal(1L, shifted.End.Turns);
        Assert.Equal(plain.End, shifted.End);
        Assert.Equal(plain.End, exact.End);
        Assert.Equal(0L, withdrawn.End.Turns);
        Assert.Null(withdrawn.End.WakeAt);
    }

    /// <summary>同配置宿主的权限变更、判断和时钟相互独立，后续角色没有残留记录。</summary>
    [Fact]
    public async Task SharingRulesNeverSharesAnswersOrAuthority() =>
        Assert.True(await IntegrationCases.SharedRulesIsolationAsync());

    /// <summary>只保留最近十六次已提交的回执，重放和同根撤销都不能推进水位。</summary>
    [Fact]
    public async Task ReplayKeepsSixteenCommittedReceiptsAcrossWrapsAndRollback()
    {
        var (status, received) = await IntegrationCases.ReplayWindowAsync();
        string[] first = ["Expired", "Gap", "Conflict", "Stale", "Conflict", "Denied", "Gap", "Applied", "Expired", "Expired"];
        Assert.Equal(first.Concat(Enumerable.Repeat("Applied", 16)), status);
        Assert.Equal(82L, received);
    }
}
