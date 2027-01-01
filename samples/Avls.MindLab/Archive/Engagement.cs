// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：把本人投入、未来机会损失、受限表态与诊断分开。不携带任何可执行的新决定。
// ============================================================================

using System.Text.Json.Serialization;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

/// <summary>在办期间的注意节律和取舍倾向。需要启用长期规划。</summary>
/// <param name="ReviewMinutes">没有明显变化时主动检查的间隔，一至六十分钟。</param>
/// <param name="QuietSeconds">普通线索合并的最短间隔，一至三百秒，不能长于主动检查间隔。</param>
/// <param name="SwitchCost">改变当前安排的主观摩擦，零至五十。</param>
/// <param name="Margin">两种选择相近时维持原决定的额外余量，零至三十。</param>
/// <param name="RetryMinutes">主动放弃后，暂缓自动推荐同一做法的时间，一至六十分钟。</param>
public sealed record EngagementPolicy(int ReviewMinutes = 10, int QuietSeconds = 20, int SwitchCost = 8,
    int Margin = 6, int RetryMinutes = 3)
{
    /// <summary>本人是否考虑临时搁置，及其记起和返回的习惯。行动还须得到提供者的保留承诺。</summary>
    /// <value>空值保持原有继续、放弃两种表态。</value>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResumptionPolicy? Resumption { get; init; }
}
