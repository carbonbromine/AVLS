// ============================================================================
// 模块分层：K1 - Runtime.Scheduling（Avls.Kernel.Runtime.Scheduling）
// 文件职责：声明装配期与运行期使用的纯预测委托、正区间演化委托、可选边界末端协调
//           委托及其内部注册条目记录，严格区分只读预测与草稿写入职责。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;

namespace Avls.Kernel.Runtime.Scheduling;

/// <summary>
/// 表示外部插件注册的纯边界预测函数委托。
/// </summary>
/// <param name="state">受作用域与线程保护的基线只读状态视图（绑定到预测器所属所有者）。</param>
/// <param name="now">当前已提交根的逻辑时刻 <c>Before.Now</c>。</param>
/// <param name="horizon">本轮预测的视野上限（等于 <c>min(target, earliestScheduledWork)</c>）。</param>
/// <returns>零个或多个预测边界候选集合（不得返回 <see langword="null"/>）。</returns>
/// <remarks>
/// 预测函数必须保持纯函数语义：只读访问授权状态，不得修改权威状态、不得安排工作、不得读取墙钟。
/// 返回的任何候选时刻若不满足 <c>now &lt; At &lt;= horizon</c> 或参数/句柄非法，将直接触发运行时故障。
/// </remarks>
public delegate IEnumerable<PredictionCandidate> BoundaryPredictor(
    IReadOnlyStateView state,
    LogicalInstant now,
    LogicalInstant horizon);

/// <summary>
/// 表示在每次实际正时间推进区间 <c>[interval.Start, interval.End)</c> 内执行的区间演化回调委托。
/// </summary>
/// <param name="context">当前边界事务中绑定到该所有者的受控上下文（<c>Now == interval.End</c>）。</param>
/// <param name="interval">当前正半开逻辑时间区间。</param>
/// <remarks>
/// 区间演化回调应基于 <see cref="TransactionContext.ReadBefore{T}"/>（或 <c>Before</c> 基线）计算过去区间增量，
/// 避免误用边界末端新条件倒算过去区间；零长度事务（<c>Execute</c>、<c>Schedule</c>、<c>Cancel</c>）不会触发本回调。
/// </remarks>
public delegate void IntervalEvolutionHandler(TransactionContext context, LogicalInterval interval);

/// <summary>
/// 表示可选的正时间边界末端显式协调回调委托（依 R3 决策 D05，仅在区间演化与同刻预测之后运行）。
/// </summary>
/// <param name="context">当前边界事务中绑定到该所有者的受控上下文。</param>
/// <param name="interval">刚刚结算完毕的正半开逻辑时间区间。</param>
/// <remarks>
/// 此入口为狭窄的显式末端协调扩展，不用于实现通用反应式状态传播引擎。
/// </remarks>
public delegate void BoundaryCoordinationHandler(TransactionContext context, LogicalInterval interval);

/// <summary>内部记录已注册的预测器及其绑定所有者。</summary>
internal sealed record RegisteredPredictor(OwnerId Owner, BoundaryPredictor Predictor);

/// <summary>内部记录已注册的区间演化处理者及其绑定所有者。</summary>
internal sealed record RegisteredEvolver(OwnerId Owner, IntervalEvolutionHandler Handler);

/// <summary>内部记录已注册的可选边界末端协调处理者及其绑定所有者。</summary>
internal sealed record RegisteredBoundaryCoordinator(OwnerId Owner, BoundaryCoordinationHandler Handler);
