// ============================================================================
// 模块分层：Domain / 提案与授权（Avls.Life.Mind.Proposals）
// 文件职责：描述按角色和根事务保存的有界账本快照。所有数组按只读约定访问。
// ============================================================================

using Avls.Life.Mind.Sdk;

namespace Avls.Life.Mind.Proposals;

/// <summary>全部状态随所属角色的根事务提交，不能在多个角色之间共享或复用。</summary>
/// <param name="Supports">最多十六条当前支持。</param>
/// <param name="Facts">每个装配材料键至多一条事实及失效水位。</param>
/// <param name="Marks">每个写通道的创建水位和最近撤回回执。</param>
/// <param name="Disabled">已停用的装配主体，旧支持及查询均不可用。</param>
/// <param name="Generation">本快照的变更计数，拒绝失配的旧求解。</param>
/// <param name="Cursor">下一轮来源轮换的起始位置。</param>
/// <param name="ReadBlocked">只停用查询的主体，现有写权限仍独立有效。</param>
/// <param name="WriteBlocked">只停止新写入的主体，原有合法支持仍依其有效期处理。</param>
public sealed record ProposalState(Support[] Supports, Fact[] Facts, SourceMark[] Marks,
    string[] Disabled, long Generation, int Cursor, string[] ReadBlocked, string[] WriteBlocked)
{
    /// <summary>一个新角色的空账本。</summary>
    public static ProposalState Empty { get; } = new([], [], [], [], 0, 0, [], []);
}

/// <summary>一份支持的完全替换快照。到期、失效或撤回均不能用于旧结论交接。</summary>
/// <param name="Source">直接写来源。</param>
/// <param name="Item">原始提案快照，复制传入证据数组。</param>
/// <param name="Until">收紧后的排他截止刻度。</param>
/// <param name="Hint">最近一次合法提示，更新提案后清空。</param>
/// <param name="Decision">当前版本的判断，未尝试时为空。</param>
public sealed record Support(string Source, Proposal Item, long Until, Hint? Hint, Outcome? Decision);

/// <summary>独立序列的有限提示，不能覆盖截止或行为权限。</summary>
/// <param name="Sequence">本版内单调序号。</param>
/// <param name="Importance">来源报告的重要性。</param>
/// <param name="Urgency">来源报告的紧迫性。</param>
public sealed record Hint(long Sequence, int Importance, int Urgency);

/// <summary>按提案记录求解次数与可披露摘要，合并关系变化后须重新判断。</summary>
/// <param name="Revision">本地修订，无权推断其他提案数量。</param>
/// <param name="Answer">受限答复码，空串表示无可用结论。</param>
/// <param name="Until">结论的排他截止刻度。</param>
/// <param name="Members">当时共同支持此题的来源条目数。</param>
public sealed record Outcome(long Revision, string Answer, long Until, int Members);

/// <summary>一份受信来源的事实槽，失效水位可独立于材料投递先行到达。</summary>
/// <param name="Source">事实提供方。</param>
/// <param name="Item">最近登记的内容。初始占位版本为零。</param>
/// <param name="Until">受通道时限约束的排他截止。</param>
/// <param name="InvalidThrough">不能再使用的最大事实版本。</param>
public sealed record Fact(string Source, Material Item, long Until, long InvalidThrough);

/// <summary>创建编号永不回绕。历史撤回回执淘汰后仍有创建水位拦截旧编号。</summary>
/// <param name="Source">写入主体。</param>
/// <param name="Channel">本地通道。</param>
/// <param name="Epoch">装配代次。</param>
/// <param name="High">已登记的最大本地提案号。</param>
/// <param name="Last">最近一次撤回，支持相同请求的幂等确认。</param>
public sealed record SourceMark(string Source, string Channel, long Epoch, long High, Withdrawal? Last);
