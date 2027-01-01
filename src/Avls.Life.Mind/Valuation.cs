// ============================================================================
// 模块分层：Domain / Mind（Avls.Life.Mind）
// 文件职责：定义提供者可展示的计量条件和变动凭据，不计算目标或行动收益。
// ============================================================================

namespace Avls.Life.Mind;

/// <summary>行动前本人能预计的一次变化和有效投入。未知与明确为零含义不同。</summary>
/// <param name="Delta">本线路计量单位下的有符号预估变化。正数表示数量增加。</param>
/// <param name="EffortTicks">预计有效投入的逻辑刻度，零到一天。与经过的墙钟时间无关。</param>
public sealed record ActionEstimate(long? Delta, long? EffortTicks);

/// <summary>提供者结算时可由本人获知的变动。只有 DM 再次核准真实尝试后才可归因。</summary>
/// <param name="OperationKey">Activity 发放且提供者亲自持有的原尝试键。</param>
/// <param name="Option">原做法在本线路中的类别。</param>
/// <param name="Target">原提供者局部对象，不得换成相邻目标。</param>
/// <param name="Before">这次结算前的可见量，必须与本线路上一个版本相同。</param>
/// <param name="EffortTicks">实际投入刻度，无法确认时留空。暂停和等待不应充作投入。</param>
public sealed record PersonalChange(long OperationKey, string Option, string Target, long Before, long? EffortTicks);

/// <summary>本人可以知道的一个现值。外界自行引发的改变不附带个人贡献。</summary>
/// <param name="Metric">端口声明的计量名称，与装配方采用的最小单位一致。</param>
/// <param name="Value">非负的可见数量，没有这项证据时不交付整个记录。</param>
/// <param name="Change">本次变动的个人依据，不能代替 DM 的结果。</param>
public sealed record VisibleMeasure(string Metric, long Value, PersonalChange? Change = null);
