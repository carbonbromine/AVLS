// ============================================================================
// 模块分层：Layer 1 - 事件系统不可变契约层 (Avls.Kernel.Events.Contracts)
// 文件职责：定义两阶段匿名跨插件意图校验钩子（Anonymous Intent Hook）的提案、
//           选票、提交回执、最终裁决结果及拦截器契约接口。
// ============================================================================

using System.Collections.Frozen;
using Avls.Kernel.Common;

namespace Avls.Kernel.Events.Contracts;

/// <summary>
/// 表示由任一插件发起的匿名跨插件意图提案（例如旅游插件在买票前发起匿名扣款提案 <c>"resource.money.spend"</c>）。
/// </summary>
/// <remarks>
/// 发起插件无需知晓或引用任何下游插件（如 <c>economy</c> 或 <c>goals</c>），
/// 内核按 <see cref="IntentTopic"/> 匿名召集所有匹配的拦截器执行两阶段原子协议（先全员只读校验，全票通过后再依次提交）。
/// </remarks>
public sealed record IntentProposal
{
    /// <summary>获取本次意图提案的全局唯一标识。</summary>
    public string ProposalId { get; }

    /// <summary>获取发起该意图的源插件命名空间（如 <c>travel</c>）。</summary>
    public NamespaceId Source { get; }

    /// <summary>
    /// 获取与具体插件解耦的抽象意图主题名（如 <c>"resource.money.spend"</c>，不带特定目标插件前缀）。
    /// </summary>
    public string IntentTopic { get; }

    /// <summary>获取提案发起时的模拟世界时间戳。</summary>
    public DateTimeOffset SimTime { get; }

    /// <summary>获取只读冻结的意图参数黑盒字典（如金额 <c>amount: 260.0</c>、用途 <c>purpose: "高铁票"</c>）。</summary>
    public IReadOnlyDictionary<string, object?> Parameters { get; }

    /// <summary>获取可选的上游因果事件或动作 ID。</summary>
    public string? CausationId { get; }

    /// <summary>
    /// 构造一条不可变的匿名跨插件意图提案。
    /// </summary>
    /// <param name="source">发起方插件命名空间。</param>
    /// <param name="intentTopic">抽象意图主题字符串（不能为空白）。</param>
    /// <param name="simTime">提案模拟时刻。</param>
    /// <param name="parameters">可选意图参数字典（内部自动冻结）。</param>
    /// <param name="causationId">可选因果溯源 ID。</param>
    /// <param name="proposalId">可选显式提案 ID；默认自动生成。</param>
    public IntentProposal(
        NamespaceId source,
        string intentTopic,
        DateTimeOffset simTime,
        IReadOnlyDictionary<string, object?>? parameters = null,
        string? causationId = null,
        string? proposalId = null)
    {
        if (!source.IsValid)
        {
            throw new ArgumentException("意图提案发起方 Source 命名空间无效。", nameof(source));
        }

        if (string.IsNullOrWhiteSpace(intentTopic))
        {
            throw new ArgumentException("匿名意图主题 IntentTopic 不能为空白。", nameof(intentTopic));
        }

        ProposalId = string.IsNullOrWhiteSpace(proposalId) ? Guid.NewGuid().ToString("N") : proposalId.Trim();
        Source = source;
        IntentTopic = intentTopic.Trim();
        SimTime = simTime;
        CausationId = string.IsNullOrWhiteSpace(causationId) ? null : causationId.Trim();
        Parameters = parameters is null || parameters.Count == 0
            ? FrozenDictionary<string, object?>.Empty
            : parameters.ToFrozenDictionary(StringComparer.Ordinal);
    }
}

/// <summary>
/// 表示单个意图拦截器在第一阶段（只读校验阶段）投出的赞成或一票否决票。
/// </summary>
/// <param name="Kind">选票结论（<see cref="IntentVoteKind.Allow"/> 或 <see cref="IntentVoteKind.Veto"/>）。</param>
/// <param name="ReasonCode">机器可读的原因编码（如 <c>"INSUFFICIENT_FUNDS"</c>）。</param>
/// <param name="ReasonForAi">面向发起插件与大模型的自然语言拒绝说明（如 <c>"银行卡余额仅剩 82.5 元，不足以支付 300 元"</c>）。</param>
public readonly record struct IntentVote(
    IntentVoteKind Kind,
    string ReasonCode = "",
    string ReasonForAi = "")
{
    /// <summary>创建一张同意放行选票。</summary>
    /// <param name="note">可选放行备注。</param>
    /// <returns>放行态 <see cref="IntentVote"/>。</returns>
    public static IntentVote Allow(string note = "") => new(IntentVoteKind.Allow, "OK", note);

    /// <summary>创建一张一票否决选票。</summary>
    /// <param name="reasonCode">否决错误码（如 <c>"BUDGET_LOCKED"</c>）。</param>
    /// <param name="reasonForAi">反馈给 AI 的自然语言原因说明。</param>
    /// <returns>否决态 <see cref="IntentVote"/>。</returns>
    public static IntentVote Veto(string reasonCode, string reasonForAi) =>
        new(IntentVoteKind.Veto,
            string.IsNullOrWhiteSpace(reasonCode) ? "VETOED" : reasonCode,
            reasonForAi ?? string.Empty);
}

/// <summary>
/// 表示单个意图拦截器在第二阶段（状态提交阶段）执行完毕后返回的命名空间回执凭证。
/// </summary>
/// <param name="InterceptorNamespace">执行本次提交的拦截器所属插件命名空间（如 <c>economy</c>）。</param>
/// <param name="Summary">提交结果简述（如 <c>"已从活期账户扣除 260.00 元，剩余余额 740.00 元"</c>）。</param>
/// <param name="Metadata">可选结构化回执键值表（如交易流水号、扣后余额快照）。</param>
public sealed record IntentReceipt(
    NamespaceId InterceptorNamespace,
    string Summary,
    IReadOnlyDictionary<string, object?>? Metadata = null);

/// <summary>
/// 表示单个否决项的详细记录，保留否决方命名空间、错误码与面向 AI 的解释文本。
/// </summary>
/// <param name="VetoedBy">投出否决票的插件命名空间。</param>
/// <param name="ReasonCode">机器可读否决码。</param>
/// <param name="ReasonForAi">面向 AI 的自然语言否决原因。</param>
public sealed record IntentVetoDetail(
    NamespaceId VetoedBy,
    string ReasonCode,
    string ReasonForAi);

/// <summary>
/// 表示匿名意图提案经两阶段总线处理后的最终裁决结果。
/// </summary>
public sealed record IntentOutcome
{
    /// <summary>获取对应的原始提案 ID。</summary>
    public string ProposalId { get; init; } = string.Empty;

    /// <summary>指示该意图提案是否最终获准放行并完成提交。</summary>
    public bool IsApproved { get; init; }

    /// <summary>
    /// 指示是否在“零拦截插件监听”的自由免检状态下默认放行（体现插件可单独拆装运行的高度自由度）。
    /// </summary>
    public bool IsUnmanagedPassThrough { get; init; }

    /// <summary>获取被否决时的否决详情列表（放行时为空列表）。</summary>
    public IReadOnlyList<IntentVetoDetail> Vetoes { get; init; } = [];

    /// <summary>获取第二阶段各拦截器提交后汇总的回执列表（被否决或免检直通时为空列表）。</summary>
    public IReadOnlyList<IntentReceipt> Receipts { get; init; } = [];
}

/// <summary>
/// 定义插件向内核匿名意图总线注册的两阶段校验与提交拦截器契约接口。
/// </summary>
public interface IIntentInterceptor
{
    /// <summary>获取注册该拦截器的插件唯一命名空间（如 <c>economy</c>）。</summary>
    NamespaceId InterceptorNamespace { get; }

    /// <summary>获取要监听的意图主题匹配模式（支持精确匹配如 <c>"resource.money.spend"</c> 或前缀通配如 <c>"resource.money.*"</c>）。</summary>
    string TopicPattern { get; }

    /// <summary>获取多拦截器联合审批时的确定性执行顺序（数值越小越先执行校验与提交）。</summary>
    int Order => 0;

    /// <summary>
    /// 第一阶段（Validate）：执行纯粹只读的前置条件校验并投票。
    /// <b>契约铁律：本方法内严禁修改任何插件持久化状态！</b>
    /// </summary>
    /// <param name="proposal">当前待审核的匿名意图提案。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>赞成放行或一票否决的 <see cref="IntentVote"/>。</returns>
    ValueTask<IntentVote> ValidateAsync(IntentProposal proposal, CancellationToken cancellationToken = default);

    /// <summary>
    /// 第二阶段（Commit）：仅当所有匹配拦截器在第一阶段均投出 <see cref="IntentVoteKind.Allow"/> 后，
    /// 由内核按 <see cref="Order"/> 顺序调用以执行实际的状态扣减或变更。
    /// </summary>
    /// <param name="proposal">已获全票通过的匿名意图提案。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>可选的提交回执凭证 <see cref="IntentReceipt"/>。</returns>
    ValueTask<IntentReceipt?> CommitAsync(IntentProposal proposal, CancellationToken cancellationToken = default);
}
