// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：区分实际未完投入、回忆强度、进入注意的选择和本人已经听到的调度建议。
// ============================================================================

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

/// <summary>个人处理未完成事务的能力与记忆特征。</summary>
/// <remarks>只有一个前台，保留位置再多也不能同时投入。参数不影响原授权、实际工作量或世界时钟。</remarks>
/// <param name="Capacity">本人允许保留的未完投入数，一至四。</param>
/// <param name="RecallWidth">一次最多有几件旧事能浮现，一至保留容量，还受此次注意宽度限制。</param>
/// <param name="RetentionMinutes">无干扰时一条新记忆的强度降至一半需要的逻辑分钟数，一至一千四百四十。</param>
/// <param name="RecallThreshold">自发想起的最低强度，一至九十。低于此值仍能因明确回顾等线索再想起。</param>
public sealed record PortfolioPolicy(int Capacity = 3, int RecallWidth = 2, int RetentionMinutes = 20,
    int RecallThreshold = 35)
{
    /// <summary>每人最多四项，保证每次比较所有可行顺序的计算量和存储上界。</summary>
    public const int Maximum = ActionAwareness.Maximum;
}

/// <summary>一项原投入在指定时刻的主观可提取程度和排序依据。仅供受信方复核。</summary>
/// <param name="Work">原业务进度和最后可恢复刻度。</param>
/// <param name="RecalledAt">最近一次真正复述、唤回或搁下的逻辑时刻。</param>
/// <param name="Interference">其后未复述该事项的个人决定数，有上界。</param>
/// <param name="Strength">按时间、复述和干扰重算的强度，零至一百。</param>
/// <param name="Pressure">此刻有关需要的最强牵引。</param>
/// <param name="Urgency">剩余余量与所需投入共同产生的时间压力。</param>
/// <param name="Value">离开时自己对继续的估值，不是已经得到的收益。</param>
/// <param name="Reentry">此刻接回的个人负担。</param>
/// <param name="Commitment">正在追求同一需要时的额外牵引。</param>
/// <param name="Priority">叠加需要、估值、时限、等待和记忆后的比较分。</param>
/// <param name="Dormant">强度不足，失去自发想起的能力。提供者的进度不受影响。</param>
/// <param name="Cue">当前可能唤起此项的依据，没有线索时为空字符串。</param>
/// <param name="Recalled">本次竞争中能想起，尚须确认当时真的有机会。</param>
public sealed record PendingThought(ResumptionView Work, long RecalledAt, int Interference, int Strength,
    int Pressure, int Urgency, int Value, int Reentry, int Commitment, int Priority, bool Dormant, string Cue, bool Recalled);

/// <summary>从本次允许重新作决定的时刻起，全程获配且没有新干扰时的条件性估计。</summary>
/// <param name="OperationKey">只用于内部核对同一次原投入。</param>
/// <param name="Start">预计开始刻度。</param>
/// <param name="Finish">预计完成刻度。</param>
/// <param name="Worth">按预计等待折减的主观价值。</param>
public sealed record TentativeStep(long OperationKey, long Start, long Finish, int Worth);

/// <summary>最近一次真正消费的决定窗口。权衡期间重新读取不会写入本记录。</summary>
/// <remarks>包含实际呈现的范围和当时未能想起的反例。只有叙述及明确列出的机会交给角色。</remarks>
/// <param name="Turn">实际表态的轮号。</param>
/// <param name="At">作出观察的时刻。</param>
/// <param name="Watching">是否仍在另一项行动中。</param>
/// <param name="Ranked">竞争时所有尚在保留的原投入，按当时优先级排序。</param>
/// <param name="Visible">本人同时想起且真正看清的原尝试。</param>
/// <param name="Reminded">本人被明确提醒或主动回想的原尝试，只有这些记忆得到强化。</param>
/// <param name="Order">从眼下可辨认事项中估计的可行顺序，不签发未来的任何决定。</param>
/// <param name="Missed">在这个估计中未排入的可见原尝试。</param>
/// <param name="LatestFirst">仍能按该顺序接回至少两项的最晚首项起点。其他顺序可能另有余量。</param>
/// <param name="ReviewAt">本人下一次应该复核这个组合的时刻，只有真正消费本轮后才生效。</param>
/// <param name="AfterCurrent">假如先完成手头的事，再重排可见项目时的预估。尚不知道耗时或没有前台行动时为空。</param>
public sealed record PortfolioDecision(long Turn, long At, bool Watching, PendingThought[] Ranked, long[] Visible,
    long[] Reminded, TentativeStep[] Order, long[] Missed, long? LatestFirst, long? ReviewAt,
    TentativeStep[]? AfterCurrent);

/// <summary>受信驱动查询的未完事务状况。只有最近一次实际决定可以说明本人当时获得了什么信息。</summary>
/// <param name="At">查询时刻。</param>
/// <param name="Capacity">本人的最大保留数量，未启用时为零。</param>
/// <param name="Pending">按眼下情况重新估计的候选，查询不构成回忆。</param>
/// <param name="Last">本人上次已经消费的决定快照，尚无时为空。</param>
/// <param name="Recent">最近十六次搁置、接续和终态变化，供核对同刻多份结果。</param>
public sealed record PortfolioView(long At, int Capacity, PendingThought[] Pending, PortfolioDecision? Last,
    ResumptionView[] Recent);
