// ============================================================================
// 模块分层：Test / Mind 行为契约验收（Avls.Life.Mind.Tests）
// 文件职责：验证真实活动交接的重放与拒绝状态，区分装配期类型错误和运行期业务冲突。
// ============================================================================

using IntegrationTests;
using Xunit;

namespace Avls.Life.Mind.Tests;

/// <summary>独立验证活动提交契约，保留原有模拟日与控制台验收的编号和轨迹。</summary>
public sealed class ActivityContractTests
{
    /// <summary>同一申请重放返回原回执，换许可和活动重叠分别拒绝，原活动与新意图均保留。</summary>
    /// <returns>完成真实框架交接、最终状态核对和宿主释放后的任务。</returns>
    [Fact]
    public async Task ReplayAndConflictsPreserveActivityAndPendingIntent()
    {
        // 1. 先证明已接纳且有实际活动号，再逐字段核对重放，避免两个空回执相等造成假通过。
        var result = await IntegrationCases.ObserveActivityConflictsAsync();
        Assert.Equal(1L, result.FirstIntent);
        Assert.True(result.First.Accepted);
        Assert.True(result.First.ActivityId > 0);
        Assert.Equal(result.First, result.Replay);

        // 2. 同号异参和新意图遇到未结束活动是两个拒绝原因，均不得替换原活动。
        Assert.False(result.Changed.Accepted);
        Assert.Equal("Conflict", result.Changed.Code);
        Assert.Equal(2L, result.NextIntent);
        Assert.False(result.Overlap.Accepted);
        Assert.Equal("AlreadyActive", result.Overlap.Code);
        Assert.Equal(result.First.ActivityId, result.Final.ActivityId);
        Assert.Equal(result.NextIntent, result.Final.IntentId);
    }

    /// <summary>错误的请求类型必须在装配时被精确定位到提交能力和请求类型字段。</summary>
    /// <returns>完成异常类型、能力名和请求字段路径断言后的任务。</returns>
    [Fact]
    public async Task BuildRejectsIncompatibleSubmitRequest()
    {
        // 1. 只接受装配器约定的异常类型，处理器抛错或未拒绝都应失败。
        var error = await Assert.ThrowsAsync<InvalidOperationException>(IntegrationCases.BuildIncompatibleActivityAsync);
        // 2. 同时匹配能力名和类型路径，避免把授权或其他装配错误算作通过。
        Assert.Contains("lc.activity.submit", error.Message, StringComparison.Ordinal);
        Assert.Contains("request.type", error.Message, StringComparison.Ordinal);
    }
}
