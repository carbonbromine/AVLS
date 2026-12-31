// ============================================================================
// 模块分层：Domain / 外部心理状态插件（Avls.Life.Psyche）
// 文件职责：按模拟时间折算基础压力，独立于框架、动机插件和认知调度。
// ============================================================================

namespace Avls.Life.Psyche;

/// <summary>提供确定性的主观压力折算。分值只用于模拟，不能用作事实证明或行为许可。</summary>
public static class PressureModel
{
    /// <summary>沿用过去区间的长期水平，静默时段允许一次推进，无需逐帧更新。</summary>
    /// <param name="current">最近计算时的基础压力，取零至一百。</param>
    /// <param name="level">过去区间内保持的长期压力水平，取零至一百。</param>
    /// <param name="elapsed">本次折算的非负模拟时间。</param>
    /// <returns>以四十五分钟为半衰期趋向原水平的基础压力。</returns>
    public static double Advance(double current, double level, TimeSpan elapsed)
    {
        Validate(current, level);
        if (elapsed < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(elapsed));
        return level + (current - level) * Math.Pow(.5, elapsed.TotalMinutes / 45);
    }

    /// <summary>在当前条件不变的前提下，推算压力单独促成一次关注的最早整分钟。</summary>
    /// <param name="current">当前基础压力，不含瞬时线索或反馈。</param>
    /// <param name="level">当前主观判断对应的长期压力水平。</param>
    /// <param name="attraction">当前活动吸引力，取零至一百。</param>
    /// <returns>到预计进入关注时的间隔。已经达到或不可达到时无需新增提醒。</returns>
    public static TimeSpan? RecallAfter(double current, double level, int attraction)
    {
        Validate(current, level);
        if (attraction is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(attraction));
        double threshold = 45 + .45 * attraction;
        if (current >= threshold || level <= threshold) return null;
        double minutes = 45 * Math.Log2((level - current) / (level - threshold));
        return TimeSpan.FromMinutes(Math.Max(1, Math.Ceiling(minutes)));
    }

    internal static double Attention(double pressure, int hint, int attraction) =>
        Math.Clamp(pressure + hint - .45 * attraction, 0, 100);

    internal static bool Focus(bool previously, double attention) => attention >= (previously ? 35 : 45);

    internal static double Evaluate(PsycheProfile profile, double risk) =>
        Math.Clamp(.45 * profile.Importance + .30 * profile.Uncertainty +
            .25 * (100 - profile.Confidence) + .35 * risk - 15, 0, 100);

    private static void Validate(double current, double level)
    {
        if (!double.IsFinite(current) || current is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(current));
        if (!double.IsFinite(level) || level is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(level));
    }
}
