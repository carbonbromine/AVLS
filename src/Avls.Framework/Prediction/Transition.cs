// ============================================================================
// 模块分层：Framework - Prediction（Avls.Framework）
// 文件职责：投影区间起点、局部输出及最终约束视图，隔离插件与完整事务能力。
// ============================================================================

using Avls.Kernel.Foundation.Transactions;

namespace Avls.Framework;

/// <summary>只读起点和本地输出。专供计算已经过去的区间所产生的变化。</summary>
/// <remarks>只在当前回调线程有效。输出经过原有写权和契约检查，不能改变其他积分器看到的起点。</remarks>
public sealed class IntervalContext
{
    // 分开构造读写对象，读侧不能通过向下转换得到可写视图。
    private readonly TransactionStates _output;
    private readonly TimeSpan _duration;

    internal IntervalContext(Bindings table, string owner, TransactionContext ctx, TimeSpan duration)
    {
        Before = new(table, owner, ctx.ReadBefore, ctx.CanRead, () => ctx.BeforeNow, ctx.FailProtocol);
        _output = new(table, owner, ctx);
        _duration = duration;
    }

    /// <summary>获取区间左端点。</summary>
    /// <value>本根发布之前的模拟时间。</value>
    public TimeSpan Start => TimeSpan.FromTicks(Before.Instant.Ticks);

    /// <summary>获取本次正时间推进的长度。</summary>
    /// <value>起点与边界之间的精确 tick 差。</value>
    public TimeSpan Duration { get { _ = Start; return _duration; } }

    /// <summary>获取同一已提交根上经过读权过滤的起点视图。</summary>
    /// <value>读取不会看到本次演化或端点的写入。</value>
    public ReadStates Before { get; }

    /// <summary>将本地积分结果暂存到当前根，后续约束失败时一并回滚。</summary>
    /// <typeparam name="T">声明的精确状态类型。</typeparam>
    /// <param name="state">当前插件的状态符号。</param>
    /// <param name="value">满足声明契约的终点值。</param>
    public void Set<T>(StateRef<T> state, T value) => _output.Set(state, value);
}

/// <summary>提交前的双快照约束，初始验证时两端相同且写入集为空。</summary>
/// <remarks>两个视图复用内核读权、线程检查与失效机制。业务约束抛出异常会阻止整个根发布。</remarks>
public sealed class TransitionContext
{
    private readonly TransactionValidationView _view;
    private readonly Bindings _table;
    private readonly string _owner;

    internal TransitionContext(Bindings table, string owner, TransactionValidationView view)
    {
        _view = view;
        _table = table;
        _owner = owner;
        Before = new PluginReadContext(table, owner, view.Before).States;
        Current = new PluginReadContext(table, owner, view.Current).States;
    }

    /// <summary>获取上一个已发布根。</summary>
    /// <value>仅当前约束回调内可读。</value>
    public ReadStates Before { get; }

    /// <summary>获取待校验的最终草稿。</summary>
    /// <value>仅含本约束获准访问的状态。</value>
    public ReadStates Current { get; }

    /// <summary>获取待校验草稿的绝对逻辑时刻，用于核对业务凭据的发生时间。</summary>
    /// <value>与当前只读视图相同的时间。访问受该校验帧生命周期约束。</value>
    public TimeSpan Now => TimeSpan.FromTicks(Current.Instant.Ticks);

    /// <summary>获取两端时刻差。</summary>
    /// <value>离散动作与初始验证为零。</value>
    public TimeSpan Duration => TimeSpan.FromTicks(checked(Current.Instant.Ticks - Before.Instant.Ticks));

    /// <summary>获取内核已按读权过滤的写入键名。</summary>
    /// <value>返回独立全名快照，写回相同的值也计入写入。</value>
    public IReadOnlyList<string> WrittenKeys
    {
        get
        {
            var keys = _view.WrittenKeys;
            return _table.States.Where(slot => keys.Contains(slot.Handle))
                .Select(slot => _table.Relative(_owner, slot.Contract.Name)).Order(StringComparer.Ordinal).ToArray();
        }
    }
}

public sealed partial class PluginBuilder
{
    /// <summary>按区间起点积分，不观察同一边界其他插件的写入。</summary>
    /// <param name="handler">只读起点并提交本地输出的同步函数，每个连续量应由唯一积分器负责。</param>
    public void EvolveFromBefore(Action<IntervalContext> handler)
    {
        Open();
        ArgumentNullException.ThrowIfNull(handler);
        _bind.Add((kernel, table, owner) => kernel.RegisterEvolution(owner, (ctx, interval) =>
            handler(new(table, Id, ctx, interval.Duration))));
    }

    /// <summary>在初始根及最终提交前校验跨状态守恒、产出上限等不变量。</summary>
    /// <param name="check">受限同步验证器，发现违规时抛出异常。</param>
    public void ValidateTransition(Action<TransitionContext> check)
    {
        Open();
        ArgumentNullException.ThrowIfNull(check);
        _bind.Add((kernel, table, owner) => kernel.RegisterConstraint(Id, view => check(new(table, Id, view)), owner));
    }
}
