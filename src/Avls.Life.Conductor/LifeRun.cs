// ============================================================================
// 模块分层：Domain / Conductor（Avls.Life.Conductor）
// 文件职责：保留有界运行的停止原因、实际消费的预算和逐次决定或核对的证据，只供受信应用查看。
// ============================================================================

using System.Text.Json.Serialization;
using Avls.Life.Dm;
using Avls.Life.Mind;

namespace Avls.Life.Conductor;

/// <summary>一次有界自主运行的停止原因。只有到达目标并处理完可做的同刻工作才算正常抵达。</summary>
public enum LifeStop
{
    /// <summary>已经抵达绝对时间上界，在办的持续行动可以留待下一段。</summary>
    Horizon,
    /// <summary>下一次思考已经到点，本段没有剩余的思考名额。</summary>
    TurnLimit,
    /// <summary>本段处理步骤已用尽，保留实际进度。</summary>
    StepLimit,
    /// <summary>活动交接缺少证据或需要受信人员处理。</summary>
    ReviewRequired,
    /// <summary>推进或提交触及框架硬限制，驱动没有授额权。</summary>
    Blocked,
    /// <summary>角色、语义或提交未取得确定的消费回执，具体原因见本段诊断。</summary>
    Incomplete,
    /// <summary>调用方或会话取消本段，已提交效果保留。</summary>
    Cancelled,
    /// <summary>应用停止、故障或必需能力不可用。</summary>
    Unavailable
}

/// <summary>一次决定或核对。纯时间推进不抄录世界，也不会产生空白决策。</summary>
/// <param name="At">请求开始的逻辑时刻。</param>
/// <param name="Cause">受信侧触发动因。</param>
/// <param name="Latest">操作后最近已提交的 DM 判定，失败时可能仍属于上一轮。</param>
/// <param name="Decision">思考时本轮的观察与回答，独立核对时为空。可能含私密主观文字。</param>
/// <param name="Watch">在办期间本次真正发生的感知。零轮号不会触发服务调用。</param>
public sealed record LifeEvent(TimeSpan At, string Cause, Review Latest, Cycle? Decision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WatchMoment? Watch = null);

/// <summary>单段运行结果。继续时可向同一会话传入原目标，不重新投递外部输入。</summary>
/// <param name="Stop">实际停止原因。</param>
/// <param name="Detail">内部诊断或最近动因，不传给角色。</param>
/// <param name="Now">实际停止时刻。</param>
/// <param name="Target">本段所请求的绝对时间上界，包含边界。</param>
/// <param name="Steps">非空单步推进、版本冲突、决策和独立核对的合计次数。</param>
/// <param name="Turns">本段尝试思考或续交解释的次数，失败也占名额。</param>
/// <param name="Events">按先后次序保存的决定与核对证据，数量不超过步骤预算。</param>
/// <param name="Next">结束时仍可确认的下一步预测。中断或尚未结清时可为空。</param>
public sealed record LifeRun(LifeStop Stop, string Detail, TimeSpan Now, TimeSpan Target,
    int Steps, int Turns, IReadOnlyList<LifeEvent> Events, Direction? Next);
