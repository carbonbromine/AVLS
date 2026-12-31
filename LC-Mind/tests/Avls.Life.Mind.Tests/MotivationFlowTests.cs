// ============================================================================
// 模块分层：Test / 端到端回放
// 文件职责：以手动时钟和真实插件接口检查从心理线索到求解再到反馈的各个阶段。
// ============================================================================

using IntegrationTests;
using Xunit;

namespace Avls.Life.Mind.Tests;

/// <summary>各组场景独立装配，按授权后的实际观测判断通过条件。</summary>
public sealed class MotivationFlowTests
{
    /// <summary>撤销线索可见性同时保留提问权，旧通知和后续观察都不能借道触发求解。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevokeOnlyCueBeforeOrAfterRecall(bool after) =>
        Assert.True(await IntegrationCases.RevokeCueAsync(after));

    /// <summary>同名实例在不同宿主并发运行，全部观测必须和串行记录逐步相同。</summary>
    [Fact]
    public async Task ConcurrentActorsMatchTheirOwnTrace()
    {
        var load = await IntegrationCases.MotivationLoadAsync();
        Assert.Equal(48, load.Actors);
        Assert.Equal(0, load.DifferentActors);
        Assert.Equal(0, load.Missed);
        Assert.Equal(0, load.Extra);
        Assert.Equal(68, load.Submissions);
        Assert.Equal(68, load.Turns);
        Assert.Equal(100, load.Calls);
        Assert.Equal(0, load.Intents);
        Assert.True(load.Passed);
    }

    /// <summary>正常提交、反馈隔离、安静回想、不同动机和保护必须全部通过。</summary>
    [Fact]
    public async Task VerifyLiveProfilesAndDisclosure()
    {
        var report = await IntegrationCases.MotivationAsync();
        Assert.True(report.Passed, string.Join("\n", report.Scenarios.SelectMany(s =>
            s.Checks.Where(c => !c.Passed).Select(c => s.Name + " " + c.Label))));
    }
}
