// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：对照可以暂停的普通计划和有业务保留承诺的会话，验证确权、拒绝和资源释放。
// ============================================================================

using Avls.Framework;
using static Avls.Life.Activity.Tests.World;

namespace Avls.Life.Activity.Tests;

public sealed partial class InterruptionTests
{
    /// <summary>普通暂停仍可用。只有期限、投入、控制权与参与模式都满足时，才允许释放暂停的会话。</summary>
    /// <param name="by">提供者的期限。</param>
    /// <param name="done">已经投入的刻度。</param>
    /// <param name="total">需要的总刻度。</param>
    /// <param name="authority">原授权时限。</param>
    /// <param name="allow">是否允许中断。</param>
    /// <returns>不合格的暂停不能触达提前终止命令。</returns>
    [Theory]
    [InlineData(null, 5L, 25L, 100L, true)]
    [InlineData(0L, 5L, 25L, 100L, true)]
    [InlineData(50L, 0L, 25L, 100L, true)]
    [InlineData(50L, -1L, 25L, 100L, true)]
    [InlineData(50L, 5L, null, 100L, true)]
    [InlineData(50L, 5L, 5L, 100L, true)]
    [InlineData(50L, 5L, 3L, 100L, true)]
    [InlineData(101L, 5L, 25L, 100L, true)]
    [InlineData(50L, 5L, 25L, 100L, false)]
    public async Task AGeneralPauseDoesNotGrantRelease(long? by, long done, long? total, long authority, bool allow)
    {
        await using var w = await Begin(allow: allow, by: Nine.Ticks + by, reading: new(done, total),
            expires: Nine.Ticks + authority);
        Assert.Null(w.Status(1).Participation!.FinishBy);
        Assert.True((await w.Command(2, 1, Control.Pause)).Accepted);
        Assert.Null(w.Status(1).Participation);
        Assert.Equal("Stage", (await w.Command(3, 1, Control.ReleasePaused)).Code);
        Assert.Equal(0, w.Read<int>("sustain.count"));
        Assert.Equal(Phase.Paused, w.Status(1).Phase);
    }

    /// <summary>核对控制阶段、版本、原始证据及幂等重试，不能绕过审批，不能重复结算。</summary>
    /// <returns>不增加原授权次数，只有一次业务终态。</returns>
    [Fact]
    public async Task ReleaseIsBoundToTheOriginalParkedSession()
    {
        await using var w = await Begin(by: Nine.Ticks + 100, reading: new(5, 25), expires: Nine.Ticks + 100);
        var initial = w.Status(1);
        Assert.Equal(Nine.Ticks + 100, initial.Participation!.FinishBy);
        Assert.Equal(7, initial.Participation.SessionVersion);
        Assert.Equal("Stage", (await w.Command(2, 1, Control.ReleasePaused)).Code);
        Assert.True((await w.Command(3, 1, Control.Pause)).Accepted);
        var paused = w.Status(1);
        Assert.True(paused.Participation is { Engaged: false, CanInterrupt: false, SessionVersion: 7 });
        Assert.Equal(initial.Participation.FinishBy, paused.Participation.FinishBy);
        Assert.Equal("Stage", (await w.Command(4, 1, Control.Interrupt)).Code);
        var release = new ControlRequest(5, 1, paused.Revision, Control.ReleasePaused);
        Task<Receipt> Submit(ControlRequest request) => w.Execute<Receipt>("dm.control", new { request });
        Assert.Equal("Stale", (await Submit(release with { ExpectedRevision = initial.Revision })).Code);
        var result = await Submit(release);
        Assert.True(result.Accepted);
        Assert.Equal(result, await Submit(release));
        Assert.Equal("Conflict", (await Submit(release with { Operation = Control.Resume })).Code);
        Assert.Equal(Phase.Closed, w.Status(1).Phase);
        Assert.Null(w.Status(1).Participation);
        var last = w.Handoff(1).Last!;
        Assert.Equal(initial.OperationKey, last.OperationKey);
        Assert.Equal("original", last.ReceiptRef);
        Assert.Equal("Interrupted", last.Stage);
        Assert.Equal("Relinquished", last.Code);
        Assert.Equal(1, w.Read<int>("sustain.count"));
        Assert.Equal(1, w.Read<int>("auth.count"));
    }

    /// <summary>同键同会话都不足以证明已释放。故障时完整退回原暂停版本，仍能接续。</summary>
    /// <param name="fault">提供者制造的故障类型。</param>
    /// <returns>核对旧版本、重复、篡改与明确拒绝。</returns>
    [Theory]
    [InlineData("missing")]
    [InlineData("session")]
    [InlineData("key")]
    [InlineData("old")]
    [InlineData("eligible")]
    [InlineData("success")]
    [InlineData("duplicate")]
    [InlineData("reject")]
    public async Task ARejectedReleaseNeverLeaksAnAttempt(string fault)
    {
        await using var w = await Begin(fault, by: Nine.Ticks + 100, reading: new(5, 25));
        Assert.True((await w.Command(2, 1, Control.Pause)).Accepted);
        var before = w.Status(1);
        var request = new ControlRequest(3, 1, before.Revision, Control.ReleasePaused);
        var result = await w.Client.ExecuteAsync(new("dm.try_control"), new { request });
        Assert.Equal(CallStatus.Rejected, result.Status);
        Assert.Equal(before, w.Status(1));
        Assert.Equal(0, w.Read<int>("sustain.count"));
        Assert.True((await w.Command(3, 1, Control.Resume)).Accepted);
        Assert.Equal(before.OperationKey, w.Status(1).OperationKey);
        Assert.True(w.Status(1).Participation!.Engaged);
    }
}
