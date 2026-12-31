// ============================================================================
// 模块分层：Domain / 外部动机与问题形成插件（Avls.Life.Motivation）
// 文件职责：计算切换倾向，比较可信耗时区间和当前可接受的安排，不接触心理状态或认知调度。
// ============================================================================

namespace Avls.Life.Motivation;

/// <summary>根据 v0.5 比较立即开始与再等十分钟的交付可行性。</summary>
/// <remarks>只使用动机插件自己获准的参数和事实。阈值不授予任何行为权限。</remarks>
public sealed class DeadlineRule : IQuestionRule
{
    private const int Reserve = 15, Defer = 10;

    /// <summary>只在估时差异或精简许可会改变当前选择时形成候选问题。</summary>
    /// <param name="binding">当前动机的固定偏好。</param>
    /// <param name="observation">授权的工作量区间与当前活动。</param>
    /// <param name="remainingMinutes">主观剩余分钟，未知时为负数。</param>
    /// <param name="currentQuestion">已投出的题型。</param>
    /// <returns>切换倾向、候选题型及允许转交的引用。</returns>
    public QuestionChoice Evaluate(MotiveBinding binding, GoalObservation observation, long remainingMinutes,
        string currentQuestion = "")
    {
        double drive = MotiveState.DriveFor(binding, observation);
        if (!observation.Active || remainingMinutes <= 0 || observation.GoalVersion <= 0)
            return new(drive, "", []);

        long available = remainingMinutes - Reserve;
        // 已登记的选择不会随短期娱乐吸引力摆动，交付范围另按当前事实判断。
        bool start = currentQuestion switch
        {
            "deadline_fit" => false,
            "start_fit" => true,
            _ => drive >= 10
        };
        long window = available - (start ? 0 : Defer);
        if (observation.EstimateVersion <= 0 || observation.LowMinutes <= 0) return new(drive, "", []);
        if (observation.LowMinutes <= window && observation.HighMinutes > window)
            return new(drive, start ? "start_fit" : "deadline_fit",
                [new("goal_due", observation.GoalVersion), new("work_estimate", observation.EstimateVersion)]);

        // 延后已经不可行而现在开始可能赶上时，最多比较这一项相邻选择。
        if (!start && observation.LowMinutes > window && observation.LowMinutes <= available &&
            observation.HighMinutes > available)
            return new(drive, "start_fit",
                [new("goal_due", observation.GoalVersion), new("work_estimate", observation.EstimateVersion)]);
        if (observation.LowMinutes > available && observation.TrimmedMinutes > 0 &&
            observation.TrimmedMinutes <= available && observation.ScopeVersion > 0 && !observation.ScopeKnown)
            return new(drive, "scope_fit",
                [new("goal_due", observation.GoalVersion), new("scope", observation.ScopeVersion)]);

        return new(drive, "", []);
    }
}
