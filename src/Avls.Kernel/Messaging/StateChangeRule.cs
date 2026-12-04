// ============================================================================
// 模块分层：Layer 1 - Messaging（Avls.Kernel.Messaging）
// 文件职责：定义 R06 静态状态变化路由规则的不可变标识 StateChangeRuleId 与冻结内部
//           规则项 StateChangeRuleEntry，支持按 (Order, Index) 确定性排序及单次提交内
//           多键变更去重合并匹配。本文件不执行事务提交或工作队列修改。
// ============================================================================

using System.Collections.Immutable;
using System.Globalization;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Messaging;

/// <summary>
/// 表示静态装配的 R06 状态变化路由规则的不可变标识与确定性排序键。
/// </summary>
/// <remarks>
/// 规则求值严格按 <c>(<see cref="Order"/>, <see cref="Index"/>)</c> 升序排列：
/// <see cref="Order"/> 表示显式声明的阶段优先级（允许负值、零或正值），
/// <see cref="Index"/> 为装配期分配的唯一非负注册序号，用于确定性地打破相同 <see cref="Order"/> 的平局。
/// 未初始化默认值（<c>default</c>）的 <see cref="IsValid"/> 为 <see langword="false"/>，在排序中位于所有有效标识之前。
/// </remarks>
[KernelProvenImmutable]
public readonly record struct StateChangeRuleId : IComparable<StateChangeRuleId>
{
    /// <summary>
    /// 构造一条状态变化路由规则标识。
    /// </summary>
    /// <param name="index">运行实例内唯一的非负规则注册序号。</param>
    /// <param name="name">已校验有效的规则诊断符号名。</param>
    /// <param name="order">显式声明的求值顺序（升序执行，允许任意 32 位有符号整数）。</param>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="index"/> 小于 0 时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="name"/> 为未初始化无效值时抛出。</exception>
    public StateChangeRuleId(int index, SymbolName name, int order)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        if (!name.IsValid)
        {
            throw new ArgumentException("StateChangeRuleId requires a valid SymbolName.", nameof(name));
        }

        Index = index;
        Name = name;
        Order = order;
    }

    /// <summary>
    /// 获取规则在运行实例内的非负注册序号（同时写入派生工作的 <see cref="WorkIssuer.RuleIndex"/>）。
    /// </summary>
    public int Index { get; }

    /// <summary>
    /// 获取规则的可读诊断符号名。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取规则的显式求值顺序（升序执行）。
    /// </summary>
    public int Order { get; }

    /// <summary>
    /// 获取一个值，指示当前规则标识是否为已初始化的有效实例。
    /// </summary>
    public bool IsValid => Index >= 0 && Name.IsValid;

    /// <summary>
    /// 按 <c>(<see cref="Order"/>, <see cref="Index"/>)</c> 升序比较两个规则标识；未初始化值排在所有有效值之前。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="StateChangeRuleId"/>。</param>
    /// <returns>小于 0 表示当前规则先求值，0 表示相同位置，大于 0 表示当前规则后求值。</returns>
    public int CompareTo(StateChangeRuleId other)
    {
        if (!IsValid && !other.IsValid)
        {
            return 0;
        }

        if (!IsValid)
        {
            return -1;
        }

        if (!other.IsValid)
        {
            return 1;
        }

        var orderCmp = Order.CompareTo(other.Order);
        return orderCmp != 0 ? orderCmp : Index.CompareTo(other.Index);
    }

    /// <summary>
    /// 返回与文化无关的可读诊断字符串。
    /// </summary>
    /// <returns>包含规则名、求值顺序与注册序号的文本；未初始化时返回 <c>"&lt;uninitialized-rule-id&gt;"</c>。</returns>
    public override string ToString() =>
        IsValid
            ? string.Create(CultureInfo.InvariantCulture, $"rule:{Name}[order={Order},idx={Index}]")
            : "<uninitialized-rule-id>";
}

/// <summary>
/// 封装运行期冻结的单条 R06 状态变化路由规则元数据、订阅槽位集合与载荷冻结求值器。
/// </summary>
/// <remarks>
/// 所有字段构造后彻底只读，支持在最终提交收口阶段无锁、确定性地匹配显式已写状态槽位。
/// 即使同一提交中显式写入了该规则订阅的多个状态键，规则也只会合并求值一次，最多生成一条派生命令。
/// </remarks>
internal sealed class StateChangeRuleEntry
{
    /// <summary>
    /// 使用已封装好的冻结求值器初始化状态变化路由规则项。
    /// </summary>
    /// <param name="id">有效的规则标识与排序键。</param>
    /// <param name="watchedStateSlots">非空的已订阅状态槽位索引有序集合。</param>
    /// <param name="targetCommand">有效的目标命令操作令牌。</param>
    /// <param name="defaultRejectionDisposition">目标命令的默认拒绝处置策略。</param>
    /// <param name="allowManualExecutionWhenBlocked">目标命令在存在阻塞项时是否允许人工显式执行。</param>
    /// <param name="evaluator">接收双版本只读校验视图并返回“是否派生及已冻结载荷”的纯函数。</param>
    internal StateChangeRuleEntry(
        StateChangeRuleId id,
        ImmutableSortedSet<int> watchedStateSlots,
        OperationToken targetCommand,
        CommandRejectionDisposition defaultRejectionDisposition,
        bool allowManualExecutionWhenBlocked,
        Func<TransactionValidationView, (bool ShouldEmit, object? FrozenPayload)> evaluator)
    {
        if (!id.IsValid)
        {
            throw new ArgumentException("StateChangeRuleEntry requires a valid StateChangeRuleId.", nameof(id));
        }

        ArgumentNullException.ThrowIfNull(watchedStateSlots);
        if (watchedStateSlots.IsEmpty)
        {
            throw new ArgumentException("StateChangeRuleEntry must watch at least one state slot.", nameof(watchedStateSlots));
        }

        if (!targetCommand.IsValid)
        {
            throw new ArgumentException("StateChangeRuleEntry requires a valid target command OperationToken.", nameof(targetCommand));
        }

        ArgumentNullException.ThrowIfNull(evaluator);

        Id = id;
        WatchedStateSlots = watchedStateSlots;
        TargetCommand = targetCommand;
        DefaultRejectionDisposition = defaultRejectionDisposition;
        AllowManualExecutionWhenBlocked = allowManualExecutionWhenBlocked;
        Evaluator = evaluator;
    }

    /// <summary>获取规则标识与 <c>(Order, Index)</c> 确定性排序键。</summary>
    internal StateChangeRuleId Id { get; }

    /// <summary>获取当前规则监听的状态槽位稠密索引集合（非空且不可变）。</summary>
    internal ImmutableSortedSet<int> WatchedStateSlots { get; }

    /// <summary>获取命中并产出载荷时派生的目标命令操作令牌。</summary>
    internal OperationToken TargetCommand { get; }

    /// <summary>获取目标命令正常拒绝时的默认处置策略。</summary>
    internal CommandRejectionDisposition DefaultRejectionDisposition { get; }

    /// <summary>获取目标命令在运行实例阻塞期间是否允许人工显式执行。</summary>
    internal bool AllowManualExecutionWhenBlocked { get; }

    /// <summary>获取纯只读规则求值委托；返回 <c>ShouldEmit = true</c> 时附带已冻结的命令载荷。</summary>
    internal Func<TransactionValidationView, (bool ShouldEmit, object? FrozenPayload)> Evaluator { get; }

    /// <summary>
    /// 从强类型 <see cref="CommandKey{TPayload}"/> 与 <see cref="StateChangePayloadFactory{TPayload}"/> 构造规则项，
    /// 自动绑定目标命令的值隔离器以在规则产出时立即冻结派生载荷。
    /// </summary>
    /// <typeparam name="TPayload">目标命令的准确载荷类型。</typeparam>
    /// <param name="id">有效的规则标识。</param>
    /// <param name="watchedStateSlots">非空的已订阅状态槽位索引集合。</param>
    /// <param name="targetCommand">有效的目标命令句柄。</param>
    /// <param name="payloadFactory">纯只读载荷工厂委托。</param>
    /// <returns>冻结的 <see cref="StateChangeRuleEntry"/> 实例。</returns>
    internal static StateChangeRuleEntry Create<TPayload>(
        StateChangeRuleId id,
        ImmutableSortedSet<int> watchedStateSlots,
        CommandKey<TPayload> targetCommand,
        StateChangePayloadFactory<TPayload> payloadFactory)
    {
        if (!targetCommand.IsValid)
        {
            throw new ArgumentException("StateChangeRuleEntry requires a valid CommandKey.", nameof(targetCommand));
        }

        ArgumentNullException.ThrowIfNull(payloadFactory);

        var isolation = targetCommand.PayloadIsolation!;
        return new StateChangeRuleEntry(
            id,
            watchedStateSlots,
            targetCommand.Token,
            targetCommand.DefaultRejectionDisposition,
            targetCommand.AllowManualExecutionWhenBlocked,
            view =>
            {
                // 1. 运行纯只读载荷工厂；返回 false 表示本次变更无需派生后续命令。
                if (!payloadFactory(view, out var payload))
                {
                    return (false, null);
                }

                // 2. 立即按目标命令的值隔离策略冻结载荷，防止工厂内部保留可变引用污染待处理队列。
                return (true, isolation.Freeze(payload));
            });
    }

    /// <summary>
    /// 判断本次提交显式写入的状态槽位集合是否与本规则订阅集合存在交集。
    /// </summary>
    /// <param name="writtenSlots">本次顶层提交显式写入过的状态槽位有序集合。</param>
    /// <returns>只要命中至少一个订阅槽位即返回 <see langword="true"/>（在同一次提交内自动合并为单次触发）；否则返回 <see langword="false"/>。</returns>
    internal bool MatchesAny(ImmutableSortedSet<int> writtenSlots)
    {
        if (writtenSlots.IsEmpty)
        {
            return false;
        }

        // 选择较小集合顺序遍历并在较大不可变平衡树中执行 O(log N) 查找，避免产生临时交集分配。
        if (WatchedStateSlots.Count <= writtenSlots.Count)
        {
            foreach (var slot in WatchedStateSlots)
            {
                if (writtenSlots.Contains(slot))
                {
                    return true;
                }
            }
        }
        else
        {
            foreach (var slot in writtenSlots)
            {
                if (WatchedStateSlots.Contains(slot))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
