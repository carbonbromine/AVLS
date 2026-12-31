// ============================================================================
// 模块分层：Domain / 可选客观承诺策略
// 文件职责：在明确关闭心理路径的实例中按权威时钟和最新最长估时计算一次复核时刻。
// ============================================================================

namespace Avls.Life.Motivation;

/// <summary>独立于心理线索的单次复核策略。仅受信装配可提供，提案或投递者不能指定预约。</summary>
public interface IObjectiveReviewRule : IQuestionRule
{
    /// <summary>计算本次观察的复核刻度。零或已过时刻表示现在核对。</summary>
    /// <param name="observation">当前活跃承诺的合法快照。</param>
    /// <returns>绝对模拟刻度。</returns>
    long ReviewAt(GoalObservation observation);
}

/// <summary>可选的客观提醒基线。预留十五分钟，采用授权估时上限，未知耗时立即请求核实。</summary>
public sealed class ObjectiveDeadlineRule : IObjectiveReviewRule
{
    private const long Reserve = 15;

    /// <summary>按权威截止时刻反推最晚安全启动点。</summary>
    public long ReviewAt(GoalObservation observation) => observation.EstimateVersion == 0 ? 0 :
        Math.Max(0, observation.DueAt - (observation.HighMinutes + Reserve) * TimeSpan.TicksPerMinute);

    /// <summary>仅在需要核对时提出可行性问题，估时未知就只提供目标引用。</summary>
    public QuestionChoice Evaluate(MotiveBinding binding, GoalObservation observation, long remainingMinutes,
        string currentQuestion = "")
    {
        if (!observation.Active || remainingMinutes < 0 || observation.GoalVersion <= 0 ||
            observation.EstimateVersion > 0 && remainingMinutes > observation.HighMinutes + Reserve)
            return new(0, "", []);
        if (observation.EstimateVersion == 0)
            return new(0, "deadline_fit", [new("goal_due", observation.GoalVersion)]);
        return new(0, "deadline_fit",
            [new("goal_due", observation.GoalVersion), new("work_estimate", observation.EstimateVersion)]);
    }
}
