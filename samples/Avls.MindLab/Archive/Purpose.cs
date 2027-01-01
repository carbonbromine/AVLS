// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：声明目标生命周期、计划审计与经验投影。全部诊断只供受信方使用。
// ============================================================================

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

/// <summary>自主目标的时间尺度与约束，不包含领域行为或事件名称。</summary>
/// <param name="FormAt">动机综合分达到此值时形成目标，二十至一百。</param>
/// <param name="SettleAt">没有独立计量条件时，主观压力不高于此值即缓解。必须低于形成阈值。</param>
/// <param name="ReviewMinutes">没有其他刺激时，重新考虑仍挂心目标的间隔，五至一千四百四十分钟。</param>
/// <param name="HorizonDays">单次目标最长持续天数，一至三十天。</param>
/// <param name="PracticeMinutes">同一情境两次习惯强化的最短间隔，一至一千四百四十分钟。</param>
/// <param name="MemoryDays">一次经验保留与回归中性所用天数，二至九十天。</param>
public sealed record PlanningPolicy(int FormAt = 50, int SettleAt = 24, int ReviewMinutes = 360,
    int HorizonDays = 14, int PracticeMinutes = 30, int MemoryDays = 30);

/// <summary>一项需要在某次窗口形成的主观目标。目标缓解与业务完成分别核验。</summary>
/// <param name="Need">所关心的需要。</param>
/// <param name="Born">形成时的窗口号，和需要联合表示该次追求。</param>
/// <param name="Since">开始时刻。</param>
/// <param name="Until">最晚检查点，成功、回顾和提醒都不能无限续期。</param>
/// <param name="ReviewAt">下次应当复盘的时刻。结束后为零或冷静期终点。</param>
/// <param name="Initial">形成时的压力。</param>
/// <param name="Current">上次评价的压力。</param>
/// <param name="Score">上次评价时的综合优先度，含已形成的多项可比较目标之间的机会差异。</param>
/// <param name="Progress">已实际完成的关联尝试数，包含为以后做准备的步骤。</param>
/// <param name="Setbacks">已经尝试但没有完成的次数。</param>
/// <param name="Status">当下主导、等待条件、暂置、缓解、到期、已达标或原达标证据待复核。</param>
/// <param name="Forecast">到下一复盘间隔末的内在压力估计，只考虑本人自然累积及重要度。</param>
/// <param name="Anticipated">本次追求是否因为提前准备的价值才达到形成点。</param>
public sealed record PersonalGoal(string Need, long Born, long Since, long Until, long ReviewAt, int Initial,
    int Current, int Score, int Progress, int Setbacks, string Status, int Forecast, bool Anticipated);

/// <summary>同一做法与对象的经验，按当前时刻投影。习惯只显示当前相应情境下的强度。</summary>
/// <param name="Source">原感知来源。</param>
/// <param name="Topic">原主题。</param>
/// <param name="Option">做法类别。</param>
/// <param name="Target">原对象。</param>
/// <param name="Phrase">曾亲自选过的短语，无引语与正文。</param>
/// <param name="Attempts">有效记忆内的累计真实尝试数。</param>
/// <param name="Successes">其中已完成的次数。</param>
/// <param name="Confidence">个人对同一做法能够完成的估计，五十为未知基准。</param>
/// <param name="Habit">在当前感受下的熟练倾向，零至一百。</param>
/// <param name="LastAt">最后一次获悉结果的时刻。</param>
/// <param name="RetryAt">失败后暂不主动推荐的截止刻度，成功为零。</param>
public sealed record LearnedApproach(string Source, string Topic, string Option, string Target, string Phrase,
    int Attempts, int Successes, int Confidence, int Habit, long LastAt, long RetryAt);

/// <summary>本轮真正交付的终态与对过往预期的修正。预测误差按学习前的个人估计计算。</summary>
/// <param name="FromTurn">原决定轮号。</param>
/// <param name="Decided">本人实际提交决定的时刻，和开窗、结算与获知反馈的时刻分开。</param>
/// <param name="Settled">实际核对时刻，可能早于开窗。</param>
/// <param name="Phrase">原做法短语。</param>
/// <param name="Kind">成功、失败或未开始。</param>
/// <param name="Error">完成与预估的有符号差，未开始为零。</param>
/// <param name="Relief">本轮结果实际减去的内在压力总量，不含同时变化的外在感受。</param>
/// <param name="Reinforced">是否满足本次习惯强化的间隔和成功条件。</param>
public sealed record LearningEvent(long FromTurn, long Decided, long Settled, string Phrase, string Kind, int Error, int Relief,
    bool Reinforced);

/// <summary>先后亲自完成且出现目标缓解的两项做法。时间先后仅提供联想，无法证明因果。</summary>
/// <param name="Need">当时正在追求的方向。</param>
/// <param name="First">那时没有明确直接手段时实际做成的事。</param>
/// <param name="Next">下一轮亲自做成且确实减轻内在压力的事。</param>
/// <param name="Times">记忆有效期内连续两步都符合条件的次数。</param>
/// <param name="At">最近一次获得第二步有效反馈的时刻。</param>
/// <param name="PauseUntil">再次探索后暂缓重复推荐的期限，零表示无。</param>
public sealed record LearnedPath(string Need, string First, string Next, int Times, long At, long PauseUntil);

/// <summary>某次开窗产生的目标和学习快照。此后发生的行动不会改写本轮证据。</summary>
/// <param name="Turn">真实开窗轮号。</param>
/// <param name="At">开窗刻度。</param>
/// <param name="Focus">此刻主导目标对应的需要，空串表示没有主导目标。</param>
/// <param name="Context">当时主观的情境类别。</param>
/// <param name="Goals">本轮实际评价的各项追求。</param>
/// <param name="Experience">本轮的个人经验估计，最多三十二种做法。</param>
/// <param name="Paths">本人经历过的两步关联，最多八种，不会变成当前可执行做法。</param>
/// <param name="Update">本轮交付的真实结果，若无则为空。</param>
/// <param name="Route">本轮计划的形成方式。</param>
/// <param name="Steps">工作计划里余下的短语，没有任何执行参数。</param>
/// <param name="Review">本轮是否到了某项目标应当复盘的时刻。</param>
/// <param name="Voice">经由挂念分区交付给角色的自然语言。</param>
public sealed record PurposeMoment(long Turn, long At, string Focus, string Context, PersonalGoal[] Goals,
    LearnedApproach[] Experience, LearnedPath[] Paths, LearningEvent? Update, string Route, string[] Steps,
    bool Review, string Voice);

/// <summary>受信读者对照现在和最近一次真实开窗。查询本身不触发学习和目标生成。</summary>
/// <param name="At">当前逻辑刻度。</param>
/// <param name="Experience">按当前情境和经过时间投影的经验。</param>
/// <param name="Last">最近一次实际窗口，尚未启用规划或没有开过窗时为空。</param>
public sealed record MindPurpose(long At, LearnedApproach[] Experience, PurposeMoment? Last);
