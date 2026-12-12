// ============================================================================
// 模块分层：Domain - 街区公开作息（Avls.LifeModel）
// 文件职责：提供工作与午餐机会的共同时间约定。第一天按周一计算，角色规划和现场校验使用同一逻辑时间。
// ============================================================================

namespace Avls.LifeModel;

/// <summary>本街区居民都知道的营业时间。各活动在开始时检查，到点已经开始的单元仍可完成。</summary>
public static class OfficeHours
{
    /// <summary>周一至周五的八点至十八点开放工作。</summary>
    /// <param name="time">准备开始的非负模拟时刻。</param>
    /// <param name="minutes">预计还需多少完整分钟。零表示只检查能否开始。</param>
    /// <returns>时刻处于营业区间且剩余时间够用时为真。</returns>
    public static bool CanWork(TimeSpan time, int minutes = 0) =>
        time.Days % 7 < 5 && time.Hours is >= 8 and < 18 && minutes >= 0 &&
        18 * TimeSpan.TicksPerHour - (time.Ticks % TimeSpan.TicksPerDay) >= minutes * TimeSpan.TicksPerMinute;

    /// <summary>食堂在工作日七点半至十八点接单，另须现场确实提供餐饮服务。</summary>
    /// <param name="time">预计就餐的逻辑时刻。</param>
    /// <returns>是否处于接单时段。</returns>
    public static bool ServesMeals(TimeSpan time) =>
        time.Days % 7 < 5 && time.Hours * 60 + time.Minutes >= 450 && time.Hours < 18;
}
