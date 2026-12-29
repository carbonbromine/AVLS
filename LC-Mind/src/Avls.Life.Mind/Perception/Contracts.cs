// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Perception）
// 文件职责：定义获准通道、观测、关注特征、连续性证明及接纳回执的交换结构。
//           宿主核验来源与代次并隔离角色，投递者不决定权限或资源额度。
// ============================================================================

namespace Avls.Life.Mind.Perception;

/// <summary>宿主为单一角色的一条观测通道指定的受信配置。</summary>
/// <remarks>由 <see cref="SenseGate.Apply"/> 校验。切换来源、对象或代次时由宿主新建状态槽，禁止把前一代回执当成新观测。</remarks>
/// <param name="Source">直接来源主体的非空标识，与调用帧严格匹配。</param>
/// <param name="Channel">角色内非空通道键，用于定位独立回执窗口。</param>
/// <param name="Subject">感知对象的非空标识，不允许普通投递跨对象改写。</param>
/// <param name="Threshold">普通关注门槛，取 1 至 100，默认 60。</param>
/// <param name="AllowHard">是否接受来源提交的强制保护，默认拒绝。</param>
/// <param name="Epoch">由宿主指定的正代次，初始为 1。</param>
/// <param name="TrackDrift">为真时按相对基准的变化评分，默认使用绝对强度。</param>
/// <param name="RequireCoverage">是否要求每次有效观测附带连续游标和时间证明，默认不要求。</param>
/// <param name="ProtectOnGap">覆盖中断时是否要求立即保护依赖项，默认只报告缺口。</param>
public sealed record SensePolicy(
    string Source, string Channel, string Subject, int Threshold = 60,
    bool AllowHard = false, long Epoch = 1, bool TrackDrift = false,
    bool RequireCoverage = false, bool ProtectOnGap = false);

/// <summary>描述一次带投递身份、事实版本和可选覆盖证明的观测。</summary>
/// <remarks>所有时刻使用同一宿主的逻辑单位。覆盖证明仅说明先前区间可观测，不能替代边界处的事实。</remarks>
/// <param name="Sequence">绑定内递增的正投递号，可跳号。重试须沿用完整输入。</param>
/// <param name="Version">同一事实的正版本，内容改变必须更新。</param>
/// <param name="At">非负观测时刻，不得晚于宿主当前逻辑时间。</param>
/// <param name="ExpiresAt">有效期右端点，须晚于观测时刻，到点即失效。</param>
/// <param name="Value">来源归一化后的强度，闭区间 0 至 100。</param>
/// <param name="Kind">默认 Level 为持续量，Pulse 为脉冲，Stopped 为明确停止，Fast 为反馈，Lost 为失联，Hard 为强制保护。</param>
/// <param name="Epoch">来源代次，默认 1，必须与绑定吻合。</param>
/// <param name="CoverageFrom">本次可证明连续观测的起点，含该点。与终点同为 −1 表示没有证明。</param>
/// <param name="CoveredUntil">覆盖终点，不含该点。有证明时晚于起点且不晚于受理时刻。</param>
/// <param name="Cursor">连续交付的独立游标，从 1 起相邻递增，0 表示未提供。</param>
public sealed record SenseInput(
    long Sequence, long Version, long At, long ExpiresAt, int Value,
    string Kind = "Level", long Epoch = 1,
    long CoverageFrom = -1, long CoveredUntil = -1, long Cursor = 0);

/// <summary>由宿主从获准的局部状态推导的评分分项，省略时各项为零。</summary>
/// <remarks>前三项与变化幅度的最大值限制在 0 至 100 分。不得由来源自行提高等待补偿。</remarks>
/// <param name="Deviation">对已登记预期的偏离分，与变化幅度取较大者。</param>
/// <param name="Relevance">对当前目标的相关度分，参与显著性比较。</param>
/// <param name="Novelty">相对近期同类摘要的新颖分。</param>
/// <param name="WaitIntervals">等待间隔数，计入 0 至 3 个间隔，每个加 5 分。</param>
/// <param name="RepeatDiscount">同类重复的折扣，计入 0 至 20 分。</param>
/// <param name="LoadPenalty">可选任务的负载扣分，计入 0 至 10 分。</param>
public readonly record struct SenseFeatures(
    int Deviation = 0, int Relevance = 0, int Novelty = 0,
    int WaitIntervals = 0, int RepeatDiscount = 0, int LoadPenalty = 0);

/// <summary>为同号重放保留原输入和当次判定，避免重复触发。</summary>
/// <param name="Input">原始观测，使用记录值比较识别异参重放。</param>
/// <param name="Status">初次接受时的 Applied 或 Gap。</param>
/// <param name="Score">当次评分，未评分时为 0。</param>
public sealed record SenseReceipt(SenseInput Input, string Status, int Score);

/// <summary>单个受信绑定的可序列化通道快照。</summary>
/// <remarks>使用 <see cref="Empty"/> 开始，由门控返回新快照。调用方必须把状态和相应排期放在同一提交范围内。</remarks>
/// <param name="Source">上次接纳的直接主体，空状态未绑定。</param>
/// <param name="Channel">本窗口所属通道，隔离来源投递号。</param>
/// <param name="Subject">通道对应对象，用于定位依赖。</param>
/// <param name="Epoch">已接纳的绑定代次，空状态为 0。</param>
/// <param name="Sequence">最新接纳的投递号，0 表示没有历史。</param>
/// <param name="Version">最新事实版本，防止旧内容覆盖新值。</param>
/// <param name="At">最近一次已接纳观测的逻辑时刻。</param>
/// <param name="ExpiresAt">该次观测的排他失效时刻。</param>
/// <param name="Value">最近强度，只有观测有效时才可使用。</param>
/// <param name="Kind">接纳时的类型，读取当前状态须另查缺口和时效。</param>
/// <param name="Baseline">持续量漂移的参考值，−1 表示尚未定基。</param>
/// <param name="Peak">持续量自本次进入高位以来的峰值。</param>
/// <param name="Armed">持续量能否再次越线触发，普通高位须先回落。</param>
/// <param name="Cursor">最近已见的连续游标上界，不能替代覆盖证明。</param>
/// <param name="CoverageFrom">当前能连续证明的起点，无证明为 −1。</param>
/// <param name="CoveredUntil">当前连续覆盖的排他终点，无证明为 −1。</param>
/// <param name="Gap">存在失联或缺序时为真，此时不得据此断言事件缺席。</param>
/// <param name="Receipts">按新到旧保存至多 16 个回执，调用者须按只读数据对待。</param>
public sealed record SenseState(
    string Source, string Channel, string Subject, long Epoch, long Sequence, long Version,
    long At, long ExpiresAt, int Value, string Kind, int Baseline, int Peak, bool Armed,
    long Cursor, long CoverageFrom, long CoveredUntil, bool Gap, SenseReceipt[] Receipts)
{
    /// <summary>取得未绑定、允许首次触发的初始快照。</summary>
    /// <value>共享的只读起点，投递号为 0 且没有历史记录。</value>
    public static SenseState Empty { get; } = new(
        "", "", "", 0, 0, 0, 0, 0, 0, "Unknown", -1, 0, true, 0, -1, -1, false, []);
}

/// <summary>返回本次门控的暂存结果，供宿主与队列变化一起提交。</summary>
/// <remarks>宿主不能因重放回执再次发起动作。若排队未能提交，保留原快照供同号重试。</remarks>
/// <param name="State">拟提交的通道快照。拒收或重放时返回原快照。</param>
/// <param name="Status">处理原因。重放可能返回原回执状态，是否新增须查接纳标记。</param>
/// <param name="Accepted">仅首次接受新观测时为真，尚未保证排期成功。</param>
/// <param name="Trigger">是否提出普通思考候选。覆盖缺口会阻止触发。</param>
/// <param name="Protect">是否要求所有者立即使旧依据失效，优先于普通评分。</param>
/// <param name="Score">普通项的最终关注分，其他类型为零。</param>
public sealed record SenseResult(
    SenseState State, string Status, bool Accepted, bool Trigger, bool Protect, int Score);
