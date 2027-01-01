// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：定义主观量、目标尺度与可审计的估计，分开已知条件、实际结算和本人的评价。
// ============================================================================

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

/// <summary>本人对一个可观察量的具体要求。基准和目标的相对大小确定提高或降低方向。</summary>
/// <param name="Need">个人需要。达标不会自动抹除这一需要。</param>
/// <param name="Source">唯一可提供本量的感知来源。</param>
/// <param name="Topic">被授权的主题，每个主题至多一项个人条件。</param>
/// <param name="Metric">双方同意的计量名称。匹配依赖契约，不解析叙述。</param>
/// <param name="Label">本人能够理解的名称。</param>
/// <param name="Unit">本人使用的显示单位。</param>
/// <param name="Baseline">衡量价值时的参考起点，不能当作当前值。</param>
/// <param name="Target">终点。高于起点要求至少达到，低于起点要求至多达到。</param>
/// <param name="FullRelief">完整走过参考区间能缓解的内在压力，零至一百。</param>
/// <param name="Decimals">显示时小数位数，零至六。内部始终使用整数。</param>
/// <param name="TimeWeight">个人对耗时的敏感度，零至一百。</param>
public sealed record GoalCriterion(string Need, string Source, string Topic, string Metric, string Label,
    string Unit, long Baseline, long Target, int FullRelief = 70, int Decimals = 0, int TimeWeight = 24);

/// <summary>实际开窗时可用于判断的目标证据，未见时没有值、版本和剩余量。</summary>
/// <param name="Need">已声明的需要。</param>
/// <param name="State">当前达标、尚有差距或缺少有效证据。</param>
/// <param name="Value">已注意且有效的实际读数。</param>
/// <param name="Remaining">朝目标方向仍缺的非负数量。达到或超过时为零。</param>
/// <param name="Version">已经注意的来源版本。无有效证据时为零。</param>
/// <param name="Until">独占失效端点。没有有效证据时为零。</param>
/// <param name="Transition">新近达标、再次出现差距或没有变化。</param>
public sealed record GoalReading(string Need, string State, long? Value, long? Remaining, long Version,
    long Until, string Transition);

/// <summary>当前可辨认做法的价值估计，未提供或从未学到的量保留未知。仅受信侧可读。</summary>
/// <param name="Need">对应的需要。</param>
/// <param name="Phrase">本轮在场且唯一的做法。</param>
/// <param name="Delta">本人的预计有符号变化，按已经获知的条件与经验估计。</param>
/// <param name="EffortTicks">预计有效投入刻度。</param>
/// <param name="Samples">对当前条件仍适用的变动样本数。</param>
/// <param name="Confidence">该做法的完成预期，独立于实际回报。</param>
/// <param name="Benefit">预计能弥补的差距，按完整区间的百分数计算，可为负。</param>
/// <param name="Cost">按本人时间偏好折算的代价。</param>
/// <param name="Risk">历次兑现偏差产生的不确定性折扣。</param>
/// <param name="Net">综合完成预期、效益、代价和不确定性的额外分值。</param>
/// <param name="Repetitions">预计尚需的成功次数，单次变化不能推算时为空。</param>
public sealed record ActionValue(string Need, string Phrase, long? Delta, long? EffortTicks, int Samples,
    int Confidence, int Benefit, int Cost, int Risk, int Net, long? Repetitions)
{
    /// <summary>反思后用于安排成功次数的保守数量，仅在与原估计有区别时提供。</summary>
    /// <value>与原估计同一单位和方向，不能替代已兑现收益。</value>
    public long? BudgetedDelta { get; init; }
}

/// <summary>原窗口的预期和本人本轮刚刚获悉的收益。缺少凭据时不虚构零变动样本。</summary>
/// <param name="Need">该变动关乎的需要。</param>
/// <param name="FromTurn">原决定轮号。</param>
/// <param name="Version">提供者结算投影版本，与之后的现值版本可能不同。</param>
/// <param name="Expected">决定时预计变化，没有先验时为空。</param>
/// <param name="Delta">原键结算前后实际差额。</param>
/// <param name="EffortTicks">实际投入刻度，未报告时为空。</param>
/// <param name="Relief">该项变动实际消除的内在压力，负数代表恶化。</param>
/// <param name="Surprise">朝向目标的预期偏差，以参考区间百分数限幅。</param>
/// <param name="LearnedDelta">本次更新后的数量估计。</param>
/// <param name="LearnedEffort">本次更新后的投入估计。</param>
public sealed record ReturnObservation(string Need, long FromTurn, long Version, long? Expected, long Delta,
    long? EffortTicks, int Relief, int Surprise, long LearnedDelta, long? LearnedEffort);

/// <summary>最后一次真实开窗时本人的目标判断和取舍。查询不会改变任何情绪或经验。</summary>
/// <param name="Turn">实际窗口号，零代表尚无评价。</param>
/// <param name="At">实际开窗刻度。</param>
/// <param name="Readings">个人条件与当前可用证据，最多八项。</param>
/// <param name="Choices">可辨识且关联到条件的直接做法，最多十六项。</param>
/// <param name="Received">实际尝试得到的可归因变动。没有时为空。</param>
public sealed record ValueMoment(long Turn, long At, GoalReading[] Readings, ActionValue[] Choices,
    ReturnObservation? Received);
