// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：定义本人对临时离开、剩余时间与恢复的认识。所有时间均来自逻辑时钟。
// ============================================================================

using System.Text.Json.Serialization;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

/// <summary>默认只有一个保留位置。多项管理另行启用，各自的硬期限由提供者给出。</summary>
/// <param name="RemindMinutes">初次想起未完事项的间隔，一至六十分钟。临近最晚恢复时刻会提早。</param>
/// <param name="ReentryCost">重新进入原思路的主观负担，零至四十。不会被计为实际业务耗时。</param>
/// <param name="BufferSeconds">愿意为重整思绪与耽搁预留的时间，一至六百秒。</param>
public sealed record ResumptionPolicy(int RemindMinutes = 5, int ReentryCost = 4, int BufferSeconds = 30)
{
    /// <summary>允许多项未完投入竞争本人的有限回忆。旧配置未设置时沿用单项机制。</summary>
    /// <value>只影响本人能保留、想起与重新选择的内容，不增加任何正式分配。</value>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PortfolioPolicy? Portfolio { get; init; }
}

/// <summary>受信驱动核对同一段经历的最近一次变化。不能作为控制、计时或业务完成凭证。</summary>
/// <param name="Stage">搁置、接续、明确放弃、条件改变、错过时限或交接结果。</param>
/// <param name="FromTurn">本人最初决定做这项事的轮次。</param>
/// <param name="Turn">这次改变所依据的本人表态。没有本人表态时为零。</param>
/// <param name="At">复核时刻。</param>
/// <param name="OperationKey">原有尝试，仅供调度侧对账。</param>
/// <param name="Phrase">最初亲自见过的做法。</param>
/// <param name="Saved">上次搁置时已经投入的总刻度。</param>
/// <param name="Remaining">上次搁置时尚需的总投入。</param>
/// <param name="FinishBy">原业务截止刻度。</param>
/// <param name="LatestStart">上次搁置时仍有希望按时完成的最晚起点。</param>
/// <param name="Due">下次想起这件事的时刻，空值表示不再安排提醒。</param>
/// <param name="Reminders">本人真正消费的提醒与主动唤回次数。</param>
/// <param name="Pauses">同一尝试累计搁置次数。</param>
/// <param name="Away">已经结束的搁置区间累计长度。不会计入业务投入。</param>
public sealed record ResumptionView(string Stage, long FromTurn, long Turn, long At, long OperationKey,
    string Phrase, long Saved, long Remaining, long FinishBy, long LatestStart, long? Due, int Reminders,
    int Pauses, long Away);
