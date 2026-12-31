// ============================================================================
// 模块分层：SDK / 插件公共契约
// 文件职责：定义跨插件小型记录，只传递可序列化参数，不依赖插件实现与框架。
// ============================================================================

namespace Avls.Life.Mind.Sdk;

/// <summary>精确的材料引用，不授予读取或转交许可。</summary>
/// <param name="Alias">受信材料别名。</param>
/// <param name="Revision">事实修订。</param>
public sealed record EvidenceRef(string Alias, long Revision);

/// <summary>候选问题快照，来源取自框架调用帧。</summary>
/// <param name="Channel">绑定通道。</param>
/// <param name="Epoch">装配代次。</param>
/// <param name="ProposalNo">本地编号。</param>
/// <param name="Version">提案修订。</param>
/// <param name="Subject">对象类别。</param>
/// <param name="Instance">目标实例。</param>
/// <param name="Question">获准题型。</param>
/// <param name="Evidence">授权引用。</param>
/// <param name="ExpiresAt">排他截止刻度。</param>
public sealed record Proposal(string Channel, long Epoch, long ProposalNo, long Version, string Subject,
    string Instance, string Question, EvidenceRef[] Evidence, long ExpiresAt);

/// <summary>仅撤回本人的一份支持。</summary>
/// <param name="Channel">绑定通道。</param>
/// <param name="Epoch">装配代次。</param>
/// <param name="ProposalNo">本地编号。</param>
/// <param name="Version">下一修订。</param>
public sealed record Withdrawal(string Channel, long Epoch, long ProposalNo, long Version);

/// <summary>有限写回执，只确认本次输入，根提交后有效。</summary>
/// <param name="ProposalNo">本地输入编号。</param>
/// <param name="Version">本地修订。</param>
/// <param name="Status">登记状态。</param>
public sealed record WriteAck(long ProposalNo, long Version, string Status);

/// <summary>按事先装配的别名定位获准版本。</summary>
/// <param name="Alias">读取别名。</param>
/// <param name="ProposalNo">来源编号。</param>
/// <param name="Version">提案修订。</param>
public sealed record ReadKey(string Alias, long ProposalNo, long Version);

/// <summary>不携带结论或内部计划的状态投影。</summary>
/// <param name="Status">单份提案的公开阶段。</param>
public sealed record StatusView(string Status);

/// <summary>受材料披露与查询授权共同限制的结果。</summary>
/// <param name="Status">可见性。</param>
/// <param name="Answer">获准答案代码。</param>
/// <param name="Revision">本投影修订。</param>
/// <param name="ExpiresAt">排他截止刻度。</param>
public sealed record ResultView(string Status, string Answer, long Revision, long ExpiresAt);

/// <summary>提交对应修订的参考提示，不直接控制调度。</summary>
/// <param name="Channel">绑定通道。</param>
/// <param name="Epoch">装配代次。</param>
/// <param name="ProposalNo">本地编号。</param>
/// <param name="Version">当前修订。</param>
/// <param name="Sequence">提示序号。</param>
/// <param name="Importance">重要性。</param>
/// <param name="Urgency">紧迫度。</param>
public sealed record Suggestion(string Channel, long Epoch, long ProposalNo, long Version, long Sequence,
    int Importance, int Urgency);

/// <summary>事实拥有者登记的一份许可材料。</summary>
/// <param name="Channel">绑定通道。</param>
/// <param name="Epoch">装配代次。</param>
/// <param name="Alias">绑定材料。</param>
/// <param name="Revision">材料修订。</param>
/// <param name="Value">类型所允许的文本值。</param>
/// <param name="ExpiresAt">排他截止刻度。</param>
public sealed record Material(string Channel, long Epoch, string Alias, long Revision, string Value,
    long ExpiresAt);

/// <summary>事实拥有者提交材料失效水位。</summary>
/// <param name="Channel">绑定通道。</param>
/// <param name="Epoch">装配代次。</param>
/// <param name="Alias">材料别名。</param>
/// <param name="Revision">失效水位。</param>
public sealed record Invalidation(string Channel, long Epoch, string Alias, long Revision);

/// <summary>指定当前主体有权读取的局部上下文。</summary>
/// <param name="Alias">投影别名。</param>
/// <param name="Instance">目标实例。</param>
public sealed record ContextKey(string Alias, string Instance);

/// <summary>读取已授权的单项上下文。</summary>
/// <param name="Status">可见性。</param>
/// <param name="Value">允许披露的值。</param>
/// <param name="ExpiresAt">排他截止刻度。</param>
public sealed record ContextView(string Status, string Value, long ExpiresAt);

/// <summary>用于一次局部复核的心理线索，不交付私有分数。</summary>
/// <param name="Status">可见性。</param>
/// <param name="Instance">对象实例。</param>
/// <param name="Revision">线索修订。</param>
/// <param name="Focused">是否值得复核。</param>
/// <param name="ExpiresAt">排他截止刻度。</param>
public sealed record CueView(string Status, string Instance, long Revision, bool Focused, long ExpiresAt);

/// <summary>供框架校验的命令或查询参数封装。</summary>
/// <param name="Request">已绑定的请求。</param>
public sealed record ProposalArgs(Proposal Request);

/// <summary>供框架校验的命令或查询参数封装。</summary>
/// <param name="Request">已绑定的请求。</param>
public sealed record WithdrawArgs(Withdrawal Request);

/// <summary>供框架校验的命令或查询参数封装。</summary>
/// <param name="Request">已绑定的请求。</param>
public sealed record ReadArgs(ReadKey Request);

/// <summary>供框架校验的命令或查询参数封装。</summary>
/// <param name="Request">已绑定的请求。</param>
public sealed record SuggestArgs(Suggestion Request);

/// <summary>供框架校验的命令或查询参数封装。</summary>
/// <param name="Request">已绑定的请求。</param>
public sealed record MaterialArgs(Material Request);

/// <summary>供框架校验的命令或查询参数封装。</summary>
/// <param name="Request">已绑定的请求。</param>
public sealed record InvalidateArgs(Invalidation Request);

/// <summary>供框架校验的命令或查询参数封装。</summary>
/// <param name="Request">已绑定的请求。</param>
public sealed record ContextArgs(ContextKey Request);
