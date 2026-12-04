// ============================================================================
// 模块分层：Layer 1 - Scheduling（Avls.Kernel.Scheduling）
// 文件职责：定义时间推进相关的公开回调委托（边界预测、区间演化、边界协调）
//           及冻结后的内部调度注册条目（含 Int128 防溢出的固定采样网格计算）。
// ============================================================================

using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Scheduling;

/// <summary>
/// 表示用于预测下一连续阈值或隐式事件边界的纯只读同步委托。
/// </summary>
/// <param name="state">仅在本次同步调用期间有效的已提交基线只读状态视图，其 <see cref="IReadOnlyStateView.Instant"/> 为当前逻辑时刻。</param>
/// <param name="horizon">本次推进请求允许预测的最大逻辑时刻上界（包含）。</param>
/// <returns>
/// 若在半开区间 <c>(state.Instant, horizon]</c> 内存在预测边界，返回严格满足
/// <c>state.Instant &lt; t &lt;= horizon</c> 的逻辑时刻；若该范围内无预测边界，返回 <see langword="null"/>。
/// </returns>
/// <remarks>
/// <para>
/// 提供者<strong>必须</strong>保持纯函数、只读、短时同步且完全确定性：相同状态视图与相同 <paramref name="horizon"/>
/// 下必须给出相同结果，禁止修改外部可变状态，禁止缓存或跨线程逃逸 <paramref name="state"/>
/// （回调返回后临时视图会立即失效，后续访问将抛出 <see cref="InvalidOperationException"/>）。
/// </para>
/// <para>
/// 返回值<strong>必须</strong>为 <see langword="null"/> 或严格满足 <c>state.Instant &lt; t &lt;= horizon</c>。
/// 若返回小于等于 <c>state.Instant</c> 或大于 <paramref name="horizon"/> 的时刻，内核将视为无效模型/配置故障
/// 并立即停止时间推进，<strong>不会</strong>静默截断、忽略或修改权威提交根；抛出未处理异常同样视为提供者故障并保持提交根不变。
/// </para>
/// </remarks>
public delegate LogicalInstant? BoundaryPredictionProvider(IReadOnlyStateView state, LogicalInstant horizon);

/// <summary>
/// 表示在单个严格正时长半开区间 <c>[interval.Start, interval.End)</c> 上执行连续状态演化的同步处理器委托。
/// </summary>
/// <param name="context">绑定至当前演化参与者活动帧的受限事务上下文，其 <see cref="TransactionContext.CurrentInstant"/> 为 <see cref="LogicalInterval.End"/>。</param>
/// <param name="interval">本次推进对应的严格正时长半开逻辑时间区间。</param>
/// <param name="boundary">当前区间终点的完整边界来源归因信息。</param>
/// <returns>暂存阶段接受或携带结构化原因拒绝的 <see cref="ParticipantResult"/>。</returns>
/// <remarks>
/// 所有状态写入仅作用于当前时间推进边界事务的私有草稿，须与同边界内其他演化处理器及命中的边界协调器
/// 共同通过全局最终约束校验后，方可原子提交发布。
/// </remarks>
public delegate ParticipantResult IntervalEvolutionHandler(
    TransactionContext context,
    LogicalInterval interval,
    BoundaryInfo boundary);

/// <summary>
/// 表示在匹配其 <see cref="BoundaryTrigger"/> 的推进边界终点执行的离散协调处理器委托（对应 R05）。
/// </summary>
/// <param name="context">绑定至当前协调参与者活动帧的受限事务上下文，其 <see cref="TransactionContext.CurrentInstant"/> 为 <see cref="LogicalInterval.End"/>。</param>
/// <param name="boundary">触发本次协调的完整边界归因信息。</param>
/// <returns>暂存阶段接受或携带结构化原因拒绝的 <see cref="ParticipantResult"/>。</returns>
/// <remarks>
/// 当推进边界不满足协调器注册时声明的 <see cref="BoundaryTrigger"/> 时，调度器不会调用该委托。
/// 被调用的协调器在所有区间演化处理器完成后按确定性 <c>(Order, RegistrationIndex)</c> 顺序运行于同一边界事务草稿中。
/// </remarks>
public delegate ParticipantResult BoundaryCoordinatorHandler(
    TransactionContext context,
    BoundaryInfo boundary);

/// <summary>
/// 封装已注册固定采样网格的冻结元数据，并提供基于 <see cref="Int128"/> 向下取整除法的零溢出下一刻点计算。
/// </summary>
internal sealed class FixedSamplingGridEntry
{
    internal FixedSamplingGridEntry(BoundarySourceId id, LogicalInstant anchor, TimeSpan interval)
    {
        if (!id.IsValid || id.Kind != BoundarySourceKind.SamplingGrid)
        {
            throw new ArgumentException(
                "FixedSamplingGridEntry requires a valid SamplingGrid BoundarySourceId.",
                nameof(id));
        }

        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(interval),
                interval,
                "Sampling grid interval must be strictly greater than TimeSpan.Zero.");
        }

        Id = id;
        Anchor = anchor;
        Interval = interval;
    }

    /// <summary>该固定采样网格在所属运行实例内唯一的不可伪造句柄。</summary>
    internal BoundarySourceId Id { get; }

    /// <summary>网格相位锚点时刻（网格点集合为 <c>Anchor + k * Interval</c>，<c>k ∈ ℤ</c>）。</summary>
    internal LogicalInstant Anchor { get; }

    /// <summary>严格大于 <see cref="TimeSpan.Zero"/> 的固定采样步长。</summary>
    internal TimeSpan Interval { get; }

    /// <summary>
    /// 计算严格晚于 <paramref name="now"/> 且不晚于 <paramref name="horizon"/> 的最早网格刻点。
    /// </summary>
    /// <param name="now">当前已提交逻辑时刻（不包含）。</param>
    /// <param name="horizon">推进目标上界时刻（包含）。</param>
    /// <returns>若存在满足 <c>now &lt; g &lt;= horizon</c> 且位于 <see cref="long"/> 范围内的网格点则返回该时刻；否则返回 <see langword="null"/>。</returns>
    internal LogicalInstant? ComputeNext(LogicalInstant now, LogicalInstant horizon)
    {
        // 1. 若目标上界未严格晚于当前时刻，半开区间 (now, horizon] 为空，直接返回 null 避免无效算术。
        if (horizon <= now)
        {
            return null;
        }

        // 2. 将刻度差提升至 Int128 计算，防止 now 与 Anchor 分居 long.MinValue/long.MaxValue 两侧时发生 Int64 减法溢出。
        var diff = (Int128)now.Ticks - (Int128)Anchor.Ticks;
        Int128 step = Interval.Ticks; // 构造期已保证严格 > 0

        // 3. C# 整数除法向零截断；当 diff 为负且不能被 step 整除时，将商减 1 以获得数学向下取整商 q = floor(diff / step)，
        //    从而保证 q * step <= diff < (q + 1) * step 在正负相位与负坐标下统一成立。
        var q = diff / step;
        var r = diff % step;
        if (r < 0)
        {
            q -= 1;
        }

        // 4. 取最小满足 Anchor + k * step > now 的整数 k = q + 1；由于 nextTicks > now.Ticks >= long.MinValue 且
        //    nextTicks <= now.Ticks + step < 2^64，Int128 绝不会溢出，只需检查上界是否超过 long.MaxValue。
        var nextTicks = (Int128)Anchor.Ticks + (q + 1) * step;
        if (nextTicks > long.MaxValue)
        {
            return null;
        }

        // 5. 仅当候选网格点落在 (now, horizon] 内时返回，超出 horizon 说明本步推进尚未触及该网格。
        var candidate = new LogicalInstant((long)nextTicks);
        return candidate <= horizon ? candidate : null;
    }
}

/// <summary>
/// 封装已注册边界预测提供者的确定性排序元数据与委托引用。
/// </summary>
internal sealed class PredictionProviderEntry
{
    internal PredictionProviderEntry(
        BoundarySourceId id,
        int order,
        int registrationIndex,
        BoundaryPredictionProvider handler)
    {
        if (!id.IsValid || id.Kind != BoundarySourceKind.Prediction)
        {
            throw new ArgumentException(
                "PredictionProviderEntry requires a valid Prediction BoundarySourceId.",
                nameof(id));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(registrationIndex);
        ArgumentNullException.ThrowIfNull(handler);

        Id = id;
        Order = order;
        RegistrationIndex = registrationIndex;
        Handler = handler;
    }

    /// <summary>该预测提供者的不可伪造边界来源句柄。</summary>
    internal BoundarySourceId Id { get; }

    /// <summary>显式声明的求值顺序（升序）。</summary>
    internal int Order { get; }

    /// <summary>装配期注册序号（用于打破相同 <see cref="Order"/> 的平局）。</summary>
    internal int RegistrationIndex { get; }

    /// <summary>纯只读预测委托。</summary>
    internal BoundaryPredictionProvider Handler { get; }
}

/// <summary>
/// 封装已注册区间演化处理器的确定性排序元数据、所属参与者与委托引用。
/// </summary>
internal sealed class IntervalEvolverEntry
{
    internal IntervalEvolverEntry(
        int order,
        int registrationIndex,
        SymbolName name,
        ParticipantId participant,
        IntervalEvolutionHandler handler)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(registrationIndex);
        if (!name.IsValid)
        {
            throw new ArgumentException("SymbolName must be valid.", nameof(name));
        }

        if (!participant.IsValid)
        {
            throw new ArgumentException("ParticipantId must be valid.", nameof(participant));
        }

        ArgumentNullException.ThrowIfNull(handler);

        Order = order;
        RegistrationIndex = registrationIndex;
        Name = name;
        Participant = participant;
        Handler = handler;
    }

    /// <summary>显式声明的演化阶段顺序（升序）。</summary>
    internal int Order { get; }

    /// <summary>装配期注册序号（用于打破相同 <see cref="Order"/> 的平局）。</summary>
    internal int RegistrationIndex { get; }

    /// <summary>演化处理器的可读诊断符号名。</summary>
    internal SymbolName Name { get; }

    /// <summary>执行该演化处理器时绑定的权威参与者身份（决定写入与调用权限）。</summary>
    internal ParticipantId Participant { get; }

    /// <summary>区间演化处理器委托。</summary>
    internal IntervalEvolutionHandler Handler { get; }
}

/// <summary>
/// 封装已注册边界协调器的确定性排序元数据、所属参与者、选择性触发条件与委托引用。
/// </summary>
internal sealed class BoundaryCoordinatorEntry
{
    internal BoundaryCoordinatorEntry(
        int order,
        int registrationIndex,
        SymbolName name,
        ParticipantId participant,
        BoundaryTrigger trigger,
        BoundaryCoordinatorHandler handler)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(registrationIndex);
        if (!name.IsValid)
        {
            throw new ArgumentException("SymbolName must be valid.", nameof(name));
        }

        if (!participant.IsValid)
        {
            throw new ArgumentException("ParticipantId must be valid.", nameof(participant));
        }

        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(handler);

        Order = order;
        RegistrationIndex = registrationIndex;
        Name = name;
        Participant = participant;
        Trigger = trigger;
        Handler = handler;
    }

    /// <summary>显式声明的边界协调阶段顺序（升序）。</summary>
    internal int Order { get; }

    /// <summary>装配期注册序号（用于打破相同 <see cref="Order"/> 的平局）。</summary>
    internal int RegistrationIndex { get; }

    /// <summary>边界协调器的可读诊断符号名。</summary>
    internal SymbolName Name { get; }

    /// <summary>执行该协调器时绑定的权威参与者身份（决定写入与调用权限）。</summary>
    internal ParticipantId Participant { get; }

    /// <summary>声明式选择性触发条件；不匹配时不会调用 <see cref="Handler"/>。</summary>
    internal BoundaryTrigger Trigger { get; }

    /// <summary>边界协调处理器委托。</summary>
    internal BoundaryCoordinatorHandler Handler { get; }
}
