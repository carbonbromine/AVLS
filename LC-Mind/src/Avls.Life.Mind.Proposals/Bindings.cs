// ============================================================================
// 模块分层：Domain / 提案与授权（Avls.Life.Mind.Proposals）
// 文件职责：定义宿主侧的通道、材料、题型与读取别名。装配方不得把绑定表交给投递者。
// ============================================================================

namespace Avls.Life.Mind.Proposals;

/// <summary>一个角色下的来源写通道。作用域与对象共同限定可引用的材料和同题合并范围。</summary>
/// <param name="Source">实际调用插件的身份。</param>
/// <param name="Channel">该来源本地通道键。</param>
/// <param name="Epoch">写入代次，重新授权时递增。</param>
/// <param name="Subject">获准的对象类别。</param>
/// <param name="Instance">唯一对象实例。</param>
/// <param name="Scope">允许共享输入的安全范围。</param>
/// <param name="Commands">逐项允许的本地命令名。</param>
/// <param name="Rules">题型与正式目标的静态映射。</param>
/// <param name="Materials">本来源实际拥有的材料槽。</param>
/// <param name="Lifetime">每份支持和材料从登记起的最大有效刻度数。</param>
public sealed record ProposalChannel(string Source, string Channel, long Epoch, string Subject, string Instance,
    string Scope, string[] Commands, ProposalRule[] Rules, MaterialSlot[] Materials, long Lifetime = long.MaxValue);

/// <summary>一项只允许引用列明材料的题型，正式求解主题由宿主选定。</summary>
/// <param name="Question">提问类型键。</param>
/// <param name="Topic">宿主受信主题。</param>
/// <param name="Required">必须随提案提供精确版本的别名，至少一条。</param>
/// <param name="Optional">允许省略的证据别名。</param>
public sealed record ProposalRule(string Question, string Topic, string[] Required, string[]? Optional = null);

/// <summary>一条可写入的事实。能力读取与结果披露使用不同身份集。</summary>
/// <param name="Alias">同一范围内唯一的事实键。</param>
/// <param name="Readers">受信规划能力白名单，空集拒绝派发给任何能力。</param>
/// <param name="Audiences">允许向其展示派生摘要的插件，仍需对应查询权。</param>
/// <param name="Grade">宿主认可的依据等级，不能通过载荷提高。</param>
public sealed record MaterialSlot(string Alias, string[] Readers, string[] Audiences, int Grade = 1);

/// <summary>固定一个读取者、操作与定位别名，读者不能在请求中选择真实来源。</summary>
/// <param name="Reader">实际发起查询的主体。</param>
/// <param name="Alias">本主体在指定查询上的不透明别名。</param>
/// <param name="Source">被读取的通道拥有者。</param>
/// <param name="Channel">来源通道。</param>
/// <param name="Operation">本地查询名。</param>
/// <param name="Answers">允许读取的确切结论码。省略时不披露任何结论。</param>
/// <param name="MaterialAlias">上下文查询绑定的单一材料别名。</param>
public sealed record ProjectionGrant(string Reader, string Alias, string Source, string Channel, string Operation,
    string[]? Answers = null, string? MaterialAlias = null);
