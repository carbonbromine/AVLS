// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：定义角色如何校准自己的判断。只向受信驱动公开原估计、后果和调整依据。
// ============================================================================

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

/// <summary>以近期可核对的个人经历调整下一次判断。没有按地点、职业、动作或说法设定的习性。</summary>
/// <param name="MemoryDays">证据的最长有效天数，一至九十天。到端点立即失效。</param>
/// <param name="MinimumSamples">形成同类倾向至少要有多少次不同的真实尝试，二至六次。</param>
/// <param name="Adaptation">愿意参照自我经验的程度，零至一百。零只记录偏差，适合做同条件对照。</param>
/// <param name="Optimism">对自己完成把握的初始高估或低估，负三十至三十个百分点。不会改动真实结果。</param>
public sealed record ReflectionPolicy(int MemoryDays = 14, int MinimumSamples = 2, int Adaptation = 80,
    int Optimism = 0);

/// <summary>在同一目标尺度内比较事前预期、用于安排的数量和原键实际兑现量。</summary>
/// <param name="Need">本人目标对应的唯一量纲。不同目标分开判断。</param>
/// <param name="Expected">当时结合具体做法经验推算的有符号变化量。</param>
/// <param name="Budgeted">当时用于估算还得投入几次的变化量，不能用它更新余额或进度。</param>
/// <param name="Actual">只有核对个人变动后才会填写的有符号差额。</param>
public sealed record YieldComparison(string Need, long Expected, long Budgeted, long? Actual = null);

/// <summary>一次真正开始时保留的主观预测。搁置期间不能用新经验改写它。</summary>
/// <param name="FromTurn">本人作出原决定的轮次。</param>
/// <param name="OperationKey">原尝试身份，只供归因。</param>
/// <param name="Context">原决定的情绪和感受类别。</param>
/// <param name="Baseline">结合具体经验和气质，尚未反思时的完成把握。</param>
/// <param name="Confidence">应用当时个人校准后的完成把握。</param>
/// <param name="Effort">当时知道的预计有效投入刻度。没有明确正时长则为空。</param>
/// <param name="Reserve">当时愿意额外留出的时间百分比。</param>
/// <param name="Yield">原窗口仍有目标差距且能估算正向收益时才保留。</param>
public sealed record SelfForecast(long FromTurn, long OperationKey, string Context, int Baseline, int Confidence,
    long? Effort, int Reserve, YieldComparison? Yield = null);

/// <summary>自我判断的一次可核对结果。完成、耗时、折返与费力想起分别取证，互不冒充。</summary>
/// <param name="Aspect">未知时长的完成、已知时长的完成、额外用时、折返、提取困难或收益落差。</param>
/// <param name="FromTurn">最初发起这次尝试的个人决定。</param>
/// <param name="OperationKey">一次尝试对同一方面至多提供一份在用证据。</param>
/// <param name="At">核实后果或本人真正想起的逻辑时刻。</param>
/// <param name="Context">作出相关判断时的主观情境。</param>
/// <param name="Baseline">未作自我修正时的估计，百分制。</param>
/// <param name="Prediction">当时实际使用的估计或预留比例，百分制。</param>
/// <param name="Observed">二值事件取零或一百，额外用时按原估计的百分比限幅。</param>
/// <param name="Basis">可区分的亲历依据，不含业务原文或其他机会。</param>
/// <param name="Expected">用时比较的原始投入估计，其他方面为空。</param>
/// <param name="Spent">计量证据或排除解释不清的间隔后确认的投入刻度。</param>
/// <param name="Away">累计主动搁置的逻辑时长，单独列示，不记作业务劳动。</param>
/// <param name="Yield">同一计量目标的原预测和实际回报，仅用于收益校准。</param>
public sealed record ReflectionSample(string Aspect, long FromTurn, long OperationKey, long At, string Context,
    int Baseline, int Prediction, int Observed, string Basis, long? Expected = null, long? Spent = null, long? Away = null,
    YieldComparison? Yield = null);

/// <summary>针对当前情境的暂时判断。单个样本仍然可以看见误差，但不会据此确立倾向。</summary>
/// <param name="Aspect">被检验的判断类别。</param>
/// <param name="Samples">仍有效的独立尝试数，最多十二。</param>
/// <param name="Similar">与当前情境相同的尝试数。</param>
/// <param name="Error">相对原估计的加权平均有符号差，正值表示原先偏低。</param>
/// <param name="Improved">在已用过调整的样本中，预测比原估计更接近实际的次数。</param>
/// <param name="Worsened">预测反而更远的次数。两项都不证明调整导致了结果。</param>
/// <param name="Adjustment">在本情境采用的有界修正量，包含衰减、反证和个人接受程度。</param>
/// <param name="Need">收益校准限定的目标，其他判断为空。</param>
public sealed record ReflectionFinding(string Aspect, int Samples, int Similar, int Error, int Improved,
    int Worsened, int Adjustment, string? Need = null);

/// <summary>实际消费的普通或途中窗口在决定前持有的自我认识，不受本次行动的新后果污染。</summary>
/// <param name="Turn">当时真正使用的窗口号。</param>
/// <param name="At">冻结时刻。</param>
/// <param name="Watching">是否为在办决定。</param>
/// <param name="Context">本次决定的感受类别。</param>
/// <param name="Findings">仍有证据的各项判断。</param>
/// <param name="ReviewMinutes">新目标和到期目标下一次复盘的间隔上限，单位分钟。</param>
/// <param name="Reserve">预计耗时之外愿意多留的百分比。</param>
/// <param name="SwitchCaution">考虑未到期的替代做法时增加的切换代价上限。</param>
/// <param name="Earlier">下轮提醒间隔缩短的百分比。</param>
/// <param name="Voice">确实进入该窗口的反思原话。没有需要说的内容时为空。</param>
public sealed record ReflectionMoment(long Turn, long At, bool Watching, string Context, ReflectionFinding[] Findings,
    int ReviewMinutes, int Reserve, int SwitchCaution, int Earlier, string Voice)
{
    internal int Adjustment(string aspect, string? need = null) =>
        Findings.FirstOrDefault(x => x.Aspect == aspect && x.Need == need)?.Adjustment ?? 0;
}

/// <summary>受信核验视图。最近消费的判断、当下在办的预测与随后收到的证据分别标时。</summary>
/// <param name="At">查询时刻。</param>
/// <param name="Retained">仍然有效的独立证据总数，各方面分别限长。</param>
/// <param name="Recent">最近六条有效证据，依次排列，避免回放档案无界增长。</param>
/// <param name="Last">最后一次实际使用的认识，未表态时为空。</param>
/// <param name="Current">当前前台尝试的最初预估，已离开前台或未启用时为空。</param>
public sealed record ReflectionView(long At, int Retained, ReflectionSample[] Recent,
    ReflectionMoment? Last, SelfForecast? Current);
