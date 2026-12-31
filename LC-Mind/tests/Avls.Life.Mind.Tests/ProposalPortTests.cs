// ============================================================================
// 模块分层：Test / 跨插件契约
// 文件职责：通过公开 SDK 检查写回执的最小字段与读写隔离。
// ============================================================================

using Avls.Life.Mind.Sdk;
using Xunit;

namespace Avls.Life.Mind.Tests;

/// <summary>外部提案边界的契约回归。</summary>
public sealed class ProposalPortTests
{
    /// <summary>工作建议需要另行授权，旧依据失效、受伤和停读都禁止交接。</summary>
    [Theory]
    [InlineData("valid")]
    [InlineData("invalidate")]
    [InlineData("revoke")]
    [InlineData("injury")]
    [InlineData("before")]
    [InlineData("expired")]
    public async Task ProposalHandoffRevalidatesProof(string change) =>
        Assert.True(await IntegrationTests.IntegrationCases.ProposalApprovalAsync(change), change);

    /// <summary>即使中间能力未声明额外限制，派生材料也不能把读权扩大至下游。</summary>
    [Fact]
    public void DerivedFactCannotWidenReaders()
    {
        var planner = new Planning.PlanningReasoner([new("time", new("answer"))],
        [
            new("read", "time", "window", [new("due")], p => new(p.Inputs["due"])),
            new("judge", "time", "answer", [new("window")], p => new(p.Inputs["window"]))
        ]);
        var denied = planner.Simulate("time", "report", [new("due", "report", "secret", Readers: ["read"])]);
        Assert.NotEqual("Resolved", denied.Result.Status);
        Assert.Equal(0, denied.Result.Calls);
        var granted = planner.Simulate("time", "report", [new("due", "report", "ok", Readers: ["read", "judge"])]);
        Assert.Equal("ok", granted.Result.Conclusion);
    }

    /// <summary>写方只能读取自己的输入标识和登记回执。</summary>
    [Fact]
    public void WriteReceiptDoesNotExposeTurnOrAnswer()
    {
        var ack = new WriteAck(41, 1, "Recorded");
        Assert.Equal(new[] { "ProposalNo", "Version", "Status" },
            ack.GetType().GetProperties().Select(property => property.Name));
    }
}
