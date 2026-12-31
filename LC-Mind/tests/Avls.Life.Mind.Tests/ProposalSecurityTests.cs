// ============================================================================
// 模块分层：Test / 外部提案授权与提交边界（Avls.Life.Mind.Tests）
// 文件职责：通过真实插件装配断言来源读写隔离、回滚、撤权、失效和跨路径预约。
// ============================================================================

using IntegrationTests;
using Xunit;

namespace Avls.Life.Mind.Tests;

/// <summary>验证公开 SDK 的调用者身份、根提交与受限读取。</summary>
public sealed class ProposalSecurityTests
{
    /// <summary>写者不能读取结果或状态。状态读者不能提交问题、获取答案或探测其他别名。</summary>
    [Fact]
    public async Task DifferentPluginsCannotBorrowEachOthersAuthority()
    {
        var proof = await ProposalSecurity.AuthorityAsync();
        Assert.Equal("Recorded", proof.Submit);
        Assert.Equal("Unauthorized/Unauthorized", proof.WriterProbe);
        Assert.Equal("Unauthorized", proof.ReaderWrite);
        Assert.Equal("Unauthorized", proof.ReaderResult);
        Assert.Equal("Closed", proof.Status);
        Assert.Equal("Hidden", proof.UnknownAlias);
        Assert.Equal("Hidden", proof.WrongInstance);
        Assert.Equal("allowed", proof.Answer);
        Assert.Equal("Hidden", proof.UnlistedAnswer);
    }

    /// <summary>外层拒绝取消全部草稿。原编号重投一次，感知和提案同刻到期时分别派发。</summary>
    [Fact]
    public async Task RootRollbackAndSharedWakePreserveBothRoutes()
    {
        var flow = await ProposalSecurity.RollbackAsync();
        Assert.Equal("Rejected", flow.Refusal);
        Assert.Equal("Hidden", flow.Before);
        Assert.Equal(0, flow.PendingBefore);
        Assert.Equal("Recorded", flow.Retry);
        Assert.Equal("Recorded", flow.Replay);
        Assert.Equal(2, flow.Pending);
        Assert.Equal(1, flow.First.Turns);
        Assert.Equal(1, flow.First.Pending);
        Assert.Equal("observed", flow.First.LastConclusion);
        Assert.Equal(2, flow.Second.Turns);
        Assert.Equal(0, flow.Second.Pending);
        Assert.Empty(flow.Second.LastConclusion);
        Assert.Equal(0, flow.Second.IntentId);
        Assert.Equal("allowed", flow.Answer);
    }

    /// <summary>提示序号与材料修订互不替代。读取上下文需要独立授权，失效后旧结果不可见。</summary>
    [Fact]
    public async Task HintReplayAndInvalidationRespectMaterialOwnership()
    {
        var flow = await ProposalSecurity.EvidenceAsync();
        Assert.Equal("Recorded", flow.First);
        Assert.Equal("Recorded", flow.Replay);
        Assert.Equal("Conflict", flow.Conflict);
        Assert.Equal("Gap", flow.Gap);
        Assert.Equal("Invalid", flow.Invalid);
        Assert.Equal("ready", flow.Context);
        Assert.Equal("allowed", flow.Answer);
        Assert.Equal("Recorded", flow.Removed);
        Assert.Equal("Stale", flow.OldMaterial);
        Assert.Equal("Hidden", flow.AfterContext);
        Assert.Equal("Hidden", flow.AfterResult);
    }

    /// <summary>停用一名结果读者只阻断相应读取，停用来源会撤掉支持并拒绝重放。</summary>
    [Fact]
    public async Task ReaderAndSourceRevocationAreCheckedIndependently()
    {
        var flow = await ProposalSecurity.RevokeAsync();
        // 外部 Execute 以根拒绝返回；随后仍能读到原结论证明此次未生效。
        Assert.Equal("Rejected", flow.Untrusted);
        Assert.Equal("allowed", flow.Before);
        Assert.True(flow.ReaderRevoked);
        Assert.Equal("Hidden", flow.After);
        Assert.Equal("Recorded", flow.WriterStillWorks);
        Assert.True(flow.SourceRevoked);
        Assert.Equal("Denied", flow.Replay);
        Assert.Equal("Hidden", flow.Status);
        Assert.Equal(0, flow.Pending);
    }

    /// <summary>不装心理插件，真实填满十六份支持。撤回一项后由动机插件按原号退避重投。</summary>
    [Fact]
    public async Task IndependentMotiveKeepsItsNumberAcrossCapacityBackoff()
    {
        var flow = await ProposalSecurity.CapacityAsync();
        Assert.Equal(16, flow.Filled);
        Assert.Equal("Busy", flow.Before.Status);
        Assert.Equal(0, flow.Before.Submitted);
        Assert.Equal("Recorded", flow.Released);
        Assert.Equal("Recorded", flow.After.Status);
        Assert.Equal(1, flow.After.Submitted);
        Assert.Equal(41, flow.After.ProposalNo);
        Assert.Equal(1, flow.After.Version);
        Assert.Equal("Conflict", flow.Conflict);
        Assert.Equal("Stale", flow.Stale);
        Assert.Equal(1, flow.Final.Updated);
        Assert.Equal(1, flow.Final.Withdrawn);
        Assert.Equal(0, flow.Final.ProposalNo);
    }
}
