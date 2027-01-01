// ============================================================================
// 模块分层：Domain / Mind（Avls.Life.Mind）
// 文件职责：兼容历史在办估值契约。当前可保留进度在 TaskInView 中只报告时间事实。
// ============================================================================

namespace Avls.Life.Mind;

/// <summary>保留进度与放弃进度分别比较。没有替代项时仍可以暂时让位，不虚构收益。</summary>
/// <param name="FinishBy">原提供者的硬性收尾刻度，搁置和恢复均不重置。</param>
/// <param name="LatestStart">按眼下的剩余投入、乐观假设全程获配，最晚仍能完成的开始刻度。</param>
/// <param name="Confidence">考虑另一个做法所需时间、未知耗时和缓冲后，按时回来的主观把握。</param>
/// <param name="Retained">对本人仍有用、按把握折算的剩余价值。</param>
/// <param name="Reentry">预期回来时的额外负担，暂离越久，重新投入时越难接上。</param>
/// <param name="Advantage">相对一直做下去的主观优势。没有可比较的其他做法时为空。</param>
/// <param name="Preferred">在继续、直接放弃、保留进度三者之间，本人当前是否更倾向于保留。</param>
public sealed record PauseOption(long FinishBy, long LatestStart, int Confidence, int Retained, int Reentry,
    int? Advantage, bool Preferred)
{
    /// <summary>替代项要占用同一个位置。若选择它就不能同时保留原投入。</summary>
    /// <value>选择搁置时仍可考虑其他机会。</value>
    public bool Exclusive { get; init; }
}
