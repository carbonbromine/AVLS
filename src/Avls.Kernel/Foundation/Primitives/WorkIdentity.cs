// ============================================================================
// 模块分层：K0 - Foundation.Primitives（Avls.Kernel.Foundation.Primitives）
// 文件职责：定义防 ABA 的永不复用工作身份 WorkId 与单一时间序确定性排序键
//           WorkOrderKey(DueAt, OrderSequence)，严格分离身份与执行顺序生命周期。
// ============================================================================

using System.Runtime.CompilerServices;

namespace Avls.Kernel.Foundation.Primitives;

/// <summary>
/// 表示单次待处理工作实例在所属运行实例内永不复用的身份。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="WorkId"/> 仅用于精确定位与取消特定工作实例，不授予跨 Owner 取消权限，
/// 也不参与同刻执行顺序的比较。即使发生事务回滚、取消或拒绝消费，已发行的 <see cref="IssuanceSerial"/>
/// 也绝不回收复用，从而彻底消除 ABA 误取消风险。
/// </para>
/// </remarks>
[KernelProvenImmutable]
public readonly record struct WorkId : IComparable<WorkId>
{
    internal WorkId(RuntimeScopeToken scope, long issuanceSerial)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(issuanceSerial);

        Scope = scope;
        IssuanceSerial = issuanceSerial;
    }

    /// <summary>
    /// 获取所属运行实例的私有作用域令牌。
    /// </summary>
    internal RuntimeScopeToken? Scope { get; }

    /// <summary>
    /// 获取单调递增且永不复用的发行序号（有效值严格大于 0）。
    /// </summary>
    public long IssuanceSerial { get; }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化时返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.RuntimeId ?? default;

    /// <summary>
    /// 获取一个值，指示当前 <see cref="WorkId"/> 是否有效绑定至某运行实例。
    /// </summary>
    public bool IsValid => Scope is not null && IssuanceSerial > 0;

    /// <summary>
    /// 按有效性、运行时标识与发行序号确定性比较两个 <see cref="WorkId"/>。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="WorkId"/>。</param>
    /// <returns>小于 0 表示当前在前，0 表示相等，大于 0 表示当前在后。</returns>
    public int CompareTo(WorkId other)
    {
        var validCompare = IsValid.CompareTo(other.IsValid);
        if (validCompare != 0)
        {
            return validCompare;
        }

        if (!IsValid)
        {
            return 0;
        }

        var runtimeCompare = RuntimeId.CompareTo(other.RuntimeId);
        if (runtimeCompare != 0)
        {
            return runtimeCompare;
        }

        var serialCompare = IssuanceSerial.CompareTo(other.IssuanceSerial);
        if (serialCompare != 0)
        {
            return serialCompare;
        }

        if (ReferenceEquals(Scope, other.Scope))
        {
            return 0;
        }

        return RuntimeHelpers.GetHashCode(Scope).CompareTo(RuntimeHelpers.GetHashCode(other.Scope));
    }

    /// <summary>
    /// 判断两个 <see cref="WorkId"/> 是否指向同一运行实例的同一工作发行序号。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="WorkId"/>。</param>
    /// <returns>若同属同一作用域且发行序号相等返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool Equals(WorkId other) =>
        ReferenceEquals(Scope, other.Scope) &&
        IssuanceSerial == other.IssuanceSerial;

    /// <summary>
    /// 返回基于作用域引用与发行序号的哈希码。
    /// </summary>
    /// <returns>当前实例的哈希码。</returns>
    public override int GetHashCode() =>
        HashCode.Combine(RuntimeHelpers.GetHashCode(Scope), IssuanceSerial);

    /// <summary>
    /// 返回用于诊断的可读工作身份文本。
    /// </summary>
    /// <returns>有效实例返回 <c>"{RuntimeId}:work#{IssuanceSerial}"</c>；未初始化返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() =>
        IsValid ? $"{RuntimeId}:work#{IssuanceSerial}" : SymbolRules.UninitializedDisplay;
}

/// <summary>
/// 表示待处理工作在调度索引中的全序比较键（仅由 <see cref="DueAt"/> 与 <see cref="OrderSequence"/> 组成）。
/// </summary>
/// <remarks>
/// 依 R3 决策 D03 移除所有独立微步优先级分层：首先按到期时刻 <see cref="DueAt"/> 升序，
/// 同刻按确定性安排序号 <see cref="OrderSequence"/> 升序（FIFO）。该排序键仅随合法事务提交生效，回滚后不留残留。
/// </remarks>
[KernelProvenImmutable]
public readonly record struct WorkOrderKey : IComparable<WorkOrderKey>
{
    /// <summary>
    /// 使用到期逻辑时刻与严格正值的确定性安排序号构造排序键。
    /// </summary>
    /// <param name="dueAt">工作到期执行的逻辑时刻。</param>
    /// <param name="orderSequence">在当前提交根内单调递增的正整数安排序号（必须大于 0）。</param>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="orderSequence"/> 小于或等于 0 时抛出。</exception>
    public WorkOrderKey(LogicalInstant dueAt, long orderSequence)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(orderSequence);
        DueAt = dueAt;
        OrderSequence = orderSequence;
    }

    /// <summary>
    /// 获取工作的预定到期逻辑时刻。
    /// </summary>
    public LogicalInstant DueAt { get; }

    /// <summary>
    /// 获取同刻工作内用于维持 FIFO 顺序的正整数安排序号。
    /// </summary>
    public long OrderSequence { get; }

    /// <summary>
    /// 获取一个值，指示当前排序键是否已通过正整数序号初始化。
    /// </summary>
    public bool IsValid => OrderSequence > 0;

    /// <summary>
    /// 按 <see cref="DueAt"/> 升序、同刻再按 <see cref="OrderSequence"/> 升序比较两个排序键。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="WorkOrderKey"/>。</param>
    /// <returns>小于 0 表示当前更早执行，0 表示相同，大于 0 表示当前更晚执行。</returns>
    public int CompareTo(WorkOrderKey other)
    {
        var dueCompare = DueAt.CompareTo(other.DueAt);
        return dueCompare != 0 ? dueCompare : OrderSequence.CompareTo(other.OrderSequence);
    }

    /// <summary>
    /// 返回用于诊断的排序键文本表示。
    /// </summary>
    /// <returns>格式为 <c>"({DueAt}, seq#{OrderSequence})"</c> 的文本。</returns>
    public override string ToString() =>
        IsValid ? $"({DueAt}, seq#{OrderSequence})" : SymbolRules.UninitializedDisplay;
}
