// ============================================================================
// 模块分层：Domain - LC 注意与唤醒（Avls.LifeCore）
// 文件职责：按来源合并仍然突出的刺激，分别决定执行分心、认知唤醒和是否中断在途活动。
// ============================================================================

using Avls.LifeModel;

namespace Avls.LifeCore;

// 审计引用只在核心中伴随观察，不能作为外部模型能读取的全局计数器。
internal sealed record Noticed(Observation View, long Evidence);
internal sealed record Salience(int Score, int Threshold, Noticed[] Causes)
{
    internal bool Wake => Score >= Threshold;
    internal bool Urgent => Score >= 88;
}

/// <summary>认知竞争的纯规则。轻微、重复或已经处理过的提示不会累积成无限压力。</summary>
internal static class Attention
{
    private const long Window = 12 * TimeSpan.TicksPerMinute;

    // 同一类别用最新信号。只比较本次决定以来的两种主要刺激，防止重复低强度提示刷分。
    internal static Salience Evaluate(Personality personality, Noticed[] recent, long since, long now)
    {
        var signals = recent.Where(n => n.Evidence > since && now - n.View.At <= Window)
            .GroupBy(n => n.View.Signal.Kind).Select(g => g.Last())
            .OrderByDescending(n => n.View.Signal.Strength).ThenByDescending(n => n.Evidence).Take(2).ToArray();
        int score = signals.Length == 0 ? 0 : signals[0].View.Signal.Strength;
        if (signals.Length == 2) score += signals[1].View.Signal.Strength / 2;
        var traits = personality.Card.Traits;
        int threshold = 62 + traits.Diligence / 8 - traits.Sensitivity / 8 - personality.Stress / 10;
        return new(score, threshold, signals);
    }

    // 已经决定坚持也可能分心。压力影响近期的专注，身体限制则由独立的容量投影提供。
    internal static Capacity Allocate(Capacity body, Noticed[] recent, long now)
    {
        var distraction = recent.Where(n => now - n.View.At <= 6 * TimeSpan.TicksPerMinute)
            .Where(n => n.View.Signal.Kind is "dry" or "chill" or "ache" or "mistake" or "hungry" or "request")
            .MaxBy(n => n.View.Signal.Strength);
        if (distraction is null) return body;
        int cost = distraction.View.Signal.Strength / 5;
        return body with { Focus = Math.Max(0, body.Focus - cost), Distraction = distraction.Evidence };
    }
}
