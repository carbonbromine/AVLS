// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Framework）
// 文件职责：声明角色的受限输入、回执、监督投影及仅由本角色写入的状态记录。
// ============================================================================

using Avls.Life.Mind.Perception;

namespace Avls.Life.Mind.Framework;

/// <summary>一个主体的一个通道只跟踪一个对象，运行时输入不能指定主题和代价。</summary>
/// <remarks>装配时检查对象和通道唯一性。所用时钟由当前实例提供，来源无权修改调度延迟。</remarks>
/// <param name="Policy">来源、通道、对象、门槛及连续性规则。每个通道的水位独立保存。</param>
/// <param name="Topic">交给推理器的固定主题，非空且最多 64 个字符。</param>
/// <param name="Delay">首次进入队列至可供派发的逻辑间隔，至少一个刻度。实际到期前仍须核验有效期。</param>
public sealed record ChannelBinding(SensePolicy Policy, string Topic, TimeSpan Delay);

/// <summary>可选的单步动作映射。决定方独立提供 Decision，禁止包透传命令和参数。</summary>
/// <remarks>该映射仅允许创建一项无参数动作。精确命中后也需要独立授权和活动提供者的接纳。</remarks>
/// <param name="Authority">唯一可查待审意图并提交许可的决定方，装配时绑定其主体名。</param>
/// <param name="Subject">唯一获准交接的感知对象，必须与某个已绑定通道一致。</param>
/// <param name="RequiredConclusion">要求与成功结论完全相同的文本。最长 64 个字符，不做模糊匹配。</param>
/// <param name="ActionKey">由活动方事先装配的动作键，最长 64 个字符。调用方不能指定业务命令。</param>
public sealed record ActionMapping(string Authority, string Subject, string RequiredConclusion, string ActionKey);

/// <summary>通过已绑定的感知提供者投递。实际主体取自 Framework 调用帧。</summary>
/// <remarks>仅作为来源侧的同构命令参数。主体取当前执行帧的直接调用方，不从载荷读取。</remarks>
/// <param name="Channel">直接调用方拥有的通道键。未装配的组合返回拒绝回执。</param>
/// <param name="Input">该通道本次提交的观测、序号和生效窗口。逻辑时间使用绝对刻度。</param>
public sealed record SenseEnvelope(string Channel, SenseInput Input);

/// <summary>摘要回执不披露内部计划和预算。</summary>
/// <remarks>回执先随当前草稿返回。只有外层根提交才确认状态生效，重复投递不会重复排期。</remarks>
/// <param name="Sequence">原通道投递序号，供来源按同一编号重试或核对。</param>
/// <param name="Status">接纳、断点或拒绝原因。<c>Busy</c> 时保留原投递内容和序号，不能当作已处理。</param>
public sealed record SenseAck(long Sequence, string Status);

/// <summary>授权方只看到待审意图。过期或无申请时 TurnId 为 0。</summary>
/// <remarks>意图编号仅用于复核本次申请，不授予行动权限。查询不会消费申请。</remarks>
/// <param name="TurnId">成功判断对应的本地问题号。零表示无有效意图。</param>
/// <param name="Subject">涉及的已绑定对象。无意图时为空字符串。</param>
/// <param name="Conclusion">需要决定方独立核实的结论。无意图时为空字符串。</param>
/// <param name="ExpiresAt">意图截止的绝对模拟刻度，等于此值时已经失效。空视图取零。</param>
public sealed record IntentView(long TurnId, string Subject, string Conclusion, long ExpiresAt);

/// <summary>仅用于已授权的运行监督，不导出预约凭据、决定引用或原始感知。</summary>
/// <remarks>代表当前只读帧可见的角色摘要。最近结论、待审意图与实际活动分别记录，
/// 最近一次判断不能证明已经取得许可或完成工作。</remarks>
/// <param name="Received">首次接纳的感知条数，包含断点及轻量吸收。重放不增加计数。</param>
/// <param name="Protected">触发强制失效的已接纳感知条数，不占用推理次数。</param>
/// <param name="Turns">已进入推理器并记账的次数，未形成问题的轻查不计数。</param>
/// <param name="Calls">累计采纳的包调用次数。非法回执按零次记账。</param>
/// <param name="Spent">累计认知成本单位，用于核对预算，不是角色的活动投入。</param>
/// <param name="Pending">当前有限日程里的项数，包含尚未到期的内部条件。</param>
/// <param name="Scheduling">当前预约状态，区分空闲、初始、已排、待补排和阻塞。</param>
/// <param name="WakeAt">下次预约或补排的绝对逻辑刻度。空闲时为空，阻塞时仅保留原时刻。</param>
/// <param name="WakeGeneration">淘汰过期回调的代次。不能用作预约取消凭据。</param>
/// <param name="LastSubject">最近记账的问题对象。尚未推理时为空字符串。</param>
/// <param name="LastStatus">最近判断的状态。非法回执为 <c>InvalidResult</c>，初始为空字符串。</param>
/// <param name="LastConclusion">最近记账的结论，最长 1024 个字符。无有效文本时为空字符串。</param>
/// <param name="IntentId">当前仍有效的待审编号，无有效申请时为零。</param>
/// <param name="ActivityId">最近接纳的活动编号，尚未接纳时为零。</param>
/// <param name="ActivityPhase">活动查询所见阶段，未提交时为 <c>None</c>，不可见时为 <c>Hidden</c>。</param>
/// <param name="Dropped">因截止无法派发或清理过期项的累计数。普通吸收和重复投递不计入。</param>
public sealed record MindView(long Received, long Protected, long Turns, long Calls, long Spent, int Pending,
    string Scheduling, long? WakeAt, long WakeGeneration, string LastSubject, string LastStatus,
    string LastConclusion, long IntentId, long ActivityId, string ActivityPhase, int Dropped);

/// <summary>角色私有的累计感知与推理统计。计数使用受检运算，同根中的最新结论随计数一并提交。</summary>
/// <param name="Received">首次接纳的感知总数，包含只更新水位的输入。</param>
/// <param name="Protected">已触发强制保护的次数。</param>
/// <param name="Turns">累计思考次数，兼作最新问题号。</param>
/// <param name="Calls">所有已记账问题的包调用数之和。</param>
/// <param name="Spent">所有已记账问题的有效成本之和。</param>
/// <param name="Subject">最近一次思考对应的对象，初始为空。</param>
/// <param name="Status">最近判断的结果状态，初始为空。</param>
/// <param name="Conclusion">最近判断的结论，初始为空。</param>
/// <param name="Dropped">过期或无法在截止前派发的事项数。</param>
internal sealed record DecisionBook(long Received = 0, long Protected = 0, long Turns = 0, long Calls = 0,
    long Spent = 0, string Subject = "", string Status = "", string Conclusion = "", int Dropped = 0);

/// <summary>待审意图和上一次成功交接分开保存。撤回待审项不抹掉旧活动号及重放所需的许可引用。</summary>
/// <param name="Pending">尚待核实的申请，可为空。可见性还受当前逻辑时刻约束。</param>
/// <param name="LastTurn">最近成功交接的问题编号，初始为零。</param>
/// <param name="LastDecision">该问题获准使用的许可引用，不随监督视图公开。</param>
/// <param name="ActivityId">最近成功创建的活动编号，初始为零。</param>
/// <param name="RequestNo">最近被接纳的请求号，下次提交使用其后继。</param>
/// <param name="Revision">接纳时的活动版本，重放不读取当前版本。</param>
/// <param name="Code">接纳时的原始结果码，初始为空。</param>
internal sealed record Delivery(IntentView? Pending = null, long LastTurn = 0, string LastDecision = "",
    long ActivityId = 0, long RequestNo = 0, long Revision = 0, string Code = "");

/// <summary>预约代次和时间摘要只归本角色。仅已排期时保存物理凭据，退避期间保留到期刻度和重试次数。</summary>
/// <param name="Generation">只对当前代次的排期回调开放消费。</param>
/// <param name="State">逻辑预约阶段，决定是否预测边界、补排或等待回调。</param>
/// <param name="Due">下次处理的绝对模拟刻度，空闲时无值。</param>
/// <param name="Ticket">仅由当前帧用于撤销已有预约，不向外部主体公开。</param>
/// <param name="Retries">已使用的补排次数，最多三次。</param>
internal sealed record Wake(long Generation = 0, string State = "Idle", long? Due = null,
    string? Ticket = null, int Retries = 0);
